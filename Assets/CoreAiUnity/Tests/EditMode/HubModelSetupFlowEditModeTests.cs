#if COREAI_LLM && COREAI_HAS_HUB
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.ChatOverlay;
using CoreAI.Composition;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class HubModelSetupFlowEditModeTests
    {
        private const string Address = "https://new-model.example.test/v1";
        private const string DummyKey = "synthetic-current-test-key";
        private const string RejectedKey = "synthetic-rejected-test-key";
        private const string Model = "scripted-model";
        private const string OtherAddress = "https://other-model.example.test/v1";
        private string _root;
        private IDisposable _storage;
        private CoreAISettingsAsset _settings;
        private ScriptedServer _server;
        private HttpClient _http;
        private ICoreAiRoutingUiController _previousController;
        private ILlmRememberedBackendStore _previousBackendStore;
        private CoreAISettingsAsset _previousSettings;
        private Func<HttpClient> _previousHttpFactory;
        private readonly List<string> _deviceRows = new();
        private ICoreAiDeviceKeyStore _previousDeviceStore;
        private ILlmConnectionHttp _previousConnectionHttp;
        private ConnectionScript _connection;
        private ToolProbe _tools;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Path.GetTempPath(), path2: "coreai-model-setup-" + Guid.NewGuid().ToString(format: "N"));
            _storage = CoreAiStorageRoot.Override(rootDirectory: _root);
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
            _previousSettings = CoreAISettingsAsset.Instance;
            CoreAISettingsAsset.SetInstance(settings: _settings);
            _previousBackendStore = CoreAiBackend.RememberedBackendStore;
            CoreAiBackend.RememberedBackendStore = new FileLlmRememberedBackendStore();
            _server = new ScriptedServer();
            _http = new HttpClient(handler: _server);
            _previousController = CoreAiRoutingUi.Controller;
            _previousHttpFactory = MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => _http;
            _previousDeviceStore = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new RecordingDeviceStore(inner: _previousDeviceStore, rows: _deviceRows);
            _previousConnectionHttp = CoreAiBackend.ConnectionHttp;
            _connection = new ConnectionScript();
            CoreAiBackend.ConnectionHttp = _connection;
            _tools = new ToolProbe();
            CoreAiDeviceKeys.ResetSession();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiRoutingUi.Controller = _previousController;
            CoreAiBackend.RememberedBackendStore = _previousBackendStore;
            CoreAISettingsAsset.SetInstance(settings: _previousSettings);
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = _previousHttpFactory;
            CoreAiBackend.ConnectionHttp = _previousConnectionHttp;
            CoreAiDeviceKeys.Store = _previousDeviceStore;
            CoreAiDeviceKeys.ResetSession();
            foreach (string id in _deviceRows)
            {
                string prefix = "CoreAI.DeviceKey." + Convert.ToBase64String(inArray: Encoding.UTF8.GetBytes(
                    s: CoreAiStorageRoot.CoreAiDirectory + "\n" + id));
                PlayerPrefs.DeleteKey(key: prefix + ".key");
                PlayerPrefs.DeleteKey(key: prefix + ".remember");
            }
            _deviceRows.Clear();
            PlayerPrefs.Save();
            _http.Dispose();
            _storage.Dispose();
            UnityEngine.Object.DestroyImmediate(obj: _settings);
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
        }

        [Test]
        public async Task CompletedSave_RestoresEveryDescriptorFieldAndTheFirstWireRequest()
        {
            JObject values = new()
            {
                [nameof(LlmEndpointDescriptor.EndpointId)] = "all-options",
                [nameof(LlmEndpointDescriptor.DisplayName)] = "All options",
                [nameof(LlmEndpointDescriptor.Kind)] = (int)LlmEndpointKind.HttpOpenAi,
                [nameof(LlmEndpointDescriptor.BaseUrl)] = Address,
                [nameof(LlmEndpointDescriptor.Model)] = Model,
                [nameof(LlmEndpointDescriptor.InputPricePerMillion)] = 1.25,
                [nameof(LlmEndpointDescriptor.OutputPricePerMillion)] = 3.5,
                [nameof(LlmEndpointDescriptor.SecretReference)] = "",
                [nameof(LlmEndpointDescriptor.CredentialRevision)] = "",
                [nameof(LlmEndpointDescriptor.PlayerKeyExpected)] = true,
                [nameof(LlmEndpointDescriptor.DeclaredApiSurface)] = (int)LlmApiSurface.ChatCompletions,
                [nameof(LlmEndpointDescriptor.AnthropicPromptCache)] = (int)AnthropicPromptCache.Disabled,
                [nameof(LlmEndpointDescriptor.CacheReadPricePerMillion)] = 0.25,
                [nameof(LlmEndpointDescriptor.CacheWritePricePerMillion)] = 0.75,
                [nameof(LlmEndpointDescriptor.Active)] = true,
                [nameof(LlmEndpointDescriptor.KeepWarm)] = true,
                [nameof(LlmEndpointDescriptor.ContextWindowTokens)] = 4321,
                [nameof(LlmEndpointDescriptor.LocalModelPath)] = "unused-model.gguf",
                [nameof(LlmEndpointDescriptor.UnityAgentName)] = "Unused native host",
                [nameof(LlmEndpointDescriptor.Port)] = 23456,
                [nameof(LlmEndpointDescriptor.GpuLayers)] = 9,
                [nameof(LlmEndpointDescriptor.Remote)] = true,
                [nameof(LlmEndpointDescriptor.FlashAttention)] = true,
                [nameof(LlmEndpointDescriptor.ParallelSlots)] = 3,
                [nameof(LlmEndpointDescriptor.MaxTokens)] = 321,
                [nameof(LlmEndpointDescriptor.OverrideMaxTokens)] = true,
                [nameof(LlmEndpointDescriptor.Temperature)] = 0.375,
                [nameof(LlmEndpointDescriptor.RequestTimeoutSeconds)] = 29,
                [nameof(LlmEndpointDescriptor.ResponseWaitTimeoutSeconds)] = 17,
                [nameof(LlmEndpointDescriptor.ReasoningEffort)] = (int)LlmReasoningEffort.Low,
                [nameof(LlmEndpointDescriptor.ReasoningDialect)] = (int)LlmReasoningDialect.PassthroughEffort,
                [nameof(LlmEndpointDescriptor.ReasoningMode)] = (int)LlmReasoningMode.Enabled,
                [nameof(LlmEndpointDescriptor.ThinkingBudgetTokens)] = 1024,
                [nameof(LlmEndpointDescriptor.ExtraBodyJson)] = "{\"synthetic_option\":true}",
                [nameof(LlmEndpointDescriptor.ToolChannel)] = (int)LlmToolChannel.Native,
                [nameof(LlmEndpointDescriptor.ApiSurface)] = (int)LlmApiSurface.Responses,
                [nameof(LlmEndpointDescriptor.RequestCompatibility)] = new JObject { ["Adjustments"] = new JObject() },
                [nameof(LlmEndpointDescriptor.DecisionProtocol)] = (int)LlmDecisionProtocol.SystemOne,
                // WHY: VisionOverride is set last so the Kind/BaseUrl/Model/LocalModelPath setters cannot clear it
                // while this fixture is deserialized. The value must be non-null: the registry writes with
                // NullValueHandling.Ignore, so a null override would be absent from the persisted file and the
                // round-trip check below could not prove that it survived. false keeps this fixture on the same
                // text-only wire contract as the other endpoints in this suite instead of advertising image input.
                [nameof(LlmEndpointDescriptor.VisionOverride)] = false,
                [nameof(LlmEndpointDescriptor.VisionEvidenceIdentity)] = "vision-evidence-fixture",
                [nameof(LlmEndpointDescriptor.VisionMetadata)] = true,
                [nameof(LlmEndpointDescriptor.VisionProbeResult)] = true,
                [nameof(LlmEndpointDescriptor.VisionLocalModelFingerprint)] = "vision-fingerprint-fixture"
            };
            // WHY JsonIgnore excluded: such a field (the unsaved Test result) is never stored, so it cannot round-trip.
            string[] properties = typeof(LlmEndpointDescriptor).GetProperties()
                .Where(predicate: property => property.CanWrite &&
                                              !property.IsDefined(attributeType: typeof(Newtonsoft.Json.JsonIgnoreAttribute),
                                                  inherit: true))
                .Select(selector: property => property.Name).ToArray();
            CollectionAssert.AreEquivalent(expected: properties, actual: values.Properties().Select(selector: item => item.Name),
                message: "Add a round-trip value for every writable descriptor field.");
            LlmEndpointDescriptor descriptor = values.ToObject<LlmEndpointDescriptor>();
            _deviceRows.Add(item: descriptor.EndpointId);
            _server.ModelsMissing = true;
            JObject before;
            RecordedRequest initialTurn;
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                CoreAiRoutingUiResult save = await controller.SavePlayerEndpointAsync(endpoint: descriptor,
                    sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
                Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedUnverified, actual: save.SaveStatus);
                registry.AddOrUpdateProfile(profile: new LlmRuntimeProfile
                {
                    ProfileId = "custom", DisplayName = "Custom route", EndpointId = descriptor.EndpointId,
                    FallbackProfileIds = new[] { descriptor.EndpointId }
                });
                registry.AssignRoleProfile(rolePattern: "custom.*", profileId: "custom");
                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    initialTurn = await SendRecordedTurnAsync(registry: registry, controller: controller);
                    before = CaptureCompletedSetup(registry: registry, controller: controller, page: page);
                    Assert.IsTrue(condition: _server.Requests[0].HasAuthorization);
                    Assert.AreEqual(expected: Hash(text: DummyKey), actual: _server.Requests[0].AuthorizationHash);
                    JObject saved = (JObject)before["descriptor"];
                    values[nameof(LlmEndpointDescriptor.CredentialRevision)] =
                        saved[nameof(LlmEndpointDescriptor.CredentialRevision)].DeepClone();
                    Assert.IsNotEmpty(aString: (string)values[nameof(LlmEndpointDescriptor.CredentialRevision)]);
                    // WHY copied after the check: the verification records what verified the model and when.
                    string verified = (string)saved[nameof(LlmEndpointDescriptor.RequestCompatibility)]?["Adjustments"]?[
                        "model.verified.Responses"];
                    StringAssert.StartsWith(expected: "chat|", actual: verified,
                        message: "the first chat turn verified the model and says when");
                    values[nameof(LlmEndpointDescriptor.RequestCompatibility)]["Adjustments"]["model.verified.Responses"] =
                        verified;
                    foreach (string property in properties)
                        Assert.IsTrue(condition: JToken.DeepEquals(t1: values[property], t2: saved[property]),
                            message: "Live descriptor field " + property + ": expected " +
                                     values[property]?.ToString(formatting: Newtonsoft.Json.Formatting.None) + ", saved " +
                                     saved[property]?.ToString(formatting: Newtonsoft.Json.Formatting.None));
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            BeginFreshBackend();
            _server.Requests.Clear();
            using LlmClientRegistry restored = NewRegistry();
            LlmEndpointRegistryUiController restoredController = Attach(registry: restored);
            HubSettingsPage newPage = NewSettingsPage(controller: restoredController);
            try
            {
                RecordedRequest restoredTurn = await SendRecordedTurnAsync(registry: restored, controller: restoredController);
                Assert.AreEqual(expected: 1, actual: _server.Requests.Count);
                AssertSameRequest(expected: initialTurn, actual: restoredTurn);
                JObject after = CaptureCompletedSetup(registry: restored, controller: restoredController, page: newPage);
                foreach (JProperty property in before.Properties())
                    Assert.IsTrue(condition: JToken.DeepEquals(t1: property.Value, t2: after[property.Name]),
                        message: "Restored state field " + property.Name);
                JObject file = JObject.Parse(json: File.ReadAllText(path: CoreAiStorageRoot.Combine("llm-endpoints.json")));
                foreach (string property in properties)
                    Assert.IsNotNull(anObject: file["Endpoints"][0][property], message: "Persisted descriptor field " + property);
            }
            finally
            {
                newPage.OnDestroyed();
            }
        }

        [Test]
        public async Task CompletedSave_AutoRestoresLearnedResponsesAndReasoningBeforeFirstRequest()
        {
            _server.RequireResponses = true;
            _server.RejectReasoningSummary = true;
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    FillNewEndpoint(page: page, entry: "Automatic");
                    Field<HubReasoningEffortField>(owner: page, name: "_endpointReasoningEffort").SetValueWithoutNotify(
                        newValue: LlmReasoningEffort.Low.ToString());
                    await page.SaveAndUseAsync();
                    RecordedRequest last = await SendRecordedTurnAsync(registry: registry, controller: controller,
                        expectedRequests: 3);
                    StringAssert.EndsWith(expected: "/responses", actual: last.Path);
                    Assert.IsNull(anObject: last.Options["reasoning"]?["summary"]);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            BeginFreshBackend();
            _server.ModelsMissing = true;
            _server.RejectChatRoute = true;
            _server.Requests.Clear();
            using LlmClientRegistry restored = NewRegistry();
            LlmEndpointRegistryUiController restoredController = Attach(registry: restored);
            RecordedRequest first = await SendRecordedTurnAsync(registry: restored, controller: restoredController);
            Assert.IsFalse(condition: _server.Requests.Any(predicate: request => request.IsProbe));
            Assert.IsTrue(condition: first.HasAuthorization);
            Assert.AreEqual(expected: Hash(text: DummyKey), actual: first.AuthorizationHash);
            Assert.AreEqual(expected: "/v1/responses", actual: first.Path);
            Assert.IsNull(anObject: first.Options["reasoning"]?["summary"]);
            Assert.AreEqual(expected: LlmApiSurface.Auto, actual: restoredController.GetEndpoints().Single().Descriptor.ApiSurface);
        }

        [Test]
        public async Task Reload_DoesNotSpendACompletionOrWaitForAStartupProbe()
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                Assert.IsTrue(condition: (await SaveOtherAsync(controller: controller, useForChat: true)).Ok);
            }

            BeginFreshBackend();
            _server.Requests.Clear();
            _server.FailNextModels = true;
            using LlmClientRegistry restored = NewRegistry();
            LlmEndpointRegistryUiController restoredController = Attach(registry: restored);
            RecordedRequest turn = await SendRecordedTurnAsync(registry: restored, controller: restoredController,
                expectedRequests: 1);
            Assert.AreEqual(expected: OtherAddress, actual: turn.Address);
            Assert.IsFalse(condition: _server.Requests.Any(predicate: request => request.IsProbe));
            Assert.IsTrue(condition: _server.FailNextModels);
            Assert.AreEqual(expected: Hash(text: DummyKey), actual: turn.AuthorizationHash);
            Assert.AreEqual(expected: 1, actual: _tools.Calls.Count);
        }

        [Test]
        public void LegacyHostBackend_RestoresItsOwnModeCredentialAndRequestSettings()
        {
            string hostId = CoreAiDeviceKeys.LegacySlot(baseUrl: Address);
            _deviceRows.Add(item: hostId);
            CoreAiBackend.ApplyHttpApi(mode: LlmExecutionMode.ClientLimited, baseUrl: Address, apiKey: DummyKey,
                model: Model, temperature: 0.375f, timeoutSeconds: 29, maxTokens: 321, overrideTemperature: true);
            CoreAiDeviceKeys.Set(id: hostId, key: DummyKey, remember: true);
            Assert.IsTrue(condition: CoreAiBackend.SetThinking(effort: LlmReasoningEffort.Low, problem: out string problem),
                message: problem);

            BeginFreshBackend(expectedLegacyRestore: CoreAiRememberedBackendRestore.Applied);
            CoreAiBackendStatus host = CoreAiBackend.Status;
            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: host.Mode);
            Assert.AreEqual(expected: Address, actual: host.BaseUrl);
            Assert.AreEqual(expected: Model, actual: host.Model);
            Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: _settings.ApiKey));
            Assert.IsTrue(condition: CoreAiDeviceKeys.Remember(id: hostId));
            Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: _settings.ReasoningEffort);
            Assert.AreEqual(expected: 0.375f, actual: _settings.Temperature);
            Assert.IsTrue(condition: _settings.OverrideTemperature);
            Assert.AreEqual(expected: 321, actual: _settings.MaxTokens);
            Assert.IsTrue(condition: _settings.OverrideMaxTokens);
            Assert.AreEqual(expected: 29, actual: _settings.RequestTimeoutSeconds);
        }

        private void BeginFreshBackend(CoreAiRememberedBackendRestore expectedLegacyRestore = CoreAiRememberedBackendRestore.NothingRemembered)
        {
            CoreAiDeviceKeys.ResetSession();
            MeaiOpenAiChatClient.ResetSessionCapabilities();
            CoreAiRoutingUi.Controller = null;
            UnityEngine.Object.DestroyImmediate(obj: _settings);
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
            CoreAISettingsAsset.SetInstance(settings: _settings);
            Assert.AreEqual(expected: expectedLegacyRestore,
                actual: CoreAiBackend.RestoreRememberedBackend());
            _settings.SetSessionApiBaseUrl(baseUrl: _settings.ApiBaseUrl);
        }

        [TestCase(arg: Address)]
        [TestCase(arg: "https://other-model.example.test:8443/v1")]
        [TestCase(arg: "http://other-model.example.test/v1")]
        public async Task OriginChange_ClearsTheKeyBeforeTestFetchSaveAndImplicitRegistryReuse(string newAddress)
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                // WHY: saving "other" legitimately discovers image input on the OLD origin with that
                // endpoint's key. Those diagnostic requests are not this draft's Test/Fetch traffic.
                _connection.Requests.Clear();
                Assert.AreEqual(expected: DummyKey, actual: Field<TextField>(owner: page, name: "_endpointSessionKey").value);
                Field<TextField>(owner: page, name: "_endpointBaseUrl").SetValueWithoutNotify(newValue: newAddress);
                await page.TestEndpointConnectionAsync();
                Assert.IsEmpty(aString: Field<TextField>(owner: page, name: "_endpointSessionKey").value);
                StringAssert.Contains(expected: "server origin changed", actual: Field<Label>(owner: page, name: "_keyWarning").text);
                await page.FetchEndpointModelsAsync();
                Assert.IsNotEmpty(collection: _connection.Requests);
                Assert.IsTrue(condition: _connection.Requests.All(predicate: row => !row.HasAuthorization));
                await page.SaveAndUseAsync();
                Assert.AreEqual(expected: newAddress, actual: controller.GetEndpoints().Single().Descriptor.BaseUrl);
                Assert.IsFalse(condition: _server.Requests.Last().HasAuthorization);

                await SaveOtherAsync(controller: controller, useForChat: true);
                LlmEndpointDescriptor edited = controller.GetEndpoints().Single().Descriptor;
                edited.BaseUrl = newAddress;
                await registry.AddOrUpdateEndpointAsync(descriptor: edited);
                Assert.IsFalse(condition: _server.Requests.Last().HasAuthorization);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task SameOriginPathEdit_BlankKeyKeepsTheCommittedCredentialForTestFetchAndSave()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                const string newPath = "https://other-model.example.test/other-api";
                Field<TextField>(owner: page, name: "_endpointBaseUrl").SetValueWithoutNotify(newValue: newPath);
                Field<TextField>(owner: page, name: "_endpointSessionKey").SetValueWithoutNotify(newValue: "");
                await page.TestEndpointConnectionAsync();
                await page.FetchEndpointModelsAsync();
                await page.SaveAndUseAsync();

                Assert.IsNotEmpty(collection: _connection.Requests);
                Assert.IsTrue(condition: _connection.Requests.All(predicate: row => row.AuthorizationHash == Hash(text: DummyKey)));
                Assert.AreEqual(expected: newPath, actual: controller.GetEndpoints().Single().Descriptor.BaseUrl);
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: _server.Requests.Last().AuthorizationHash);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task RememberToggle_CommitsOnlyTheSavedCredential_AndFailedReplacementCannotOverwriteIt()
        {
            FailingFileStore store = new();
            using LlmClientRegistry registry = NewRegistry(store: store);
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                Field<TextField>(owner: page, name: "_endpointBaseUrl").value = Address;
                Field<TextField>(owner: page, name: "_endpointSessionKey").value = RejectedKey;
                Toggle remember = Field<Toggle>(owner: page, name: "_endpointRememberKey");
                remember.value = false;
                remember.value = true;
                CoreAiDeviceKeys.ResetSession();
                using (LlmClientRegistry restored = NewRegistry(store: store))
                {
                    LlmEndpointRegistryUiController restoredUi = new(registry: restored);
                    Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: restoredUi.GetKey(endpointId: "other")));
                }

                store.FailWrites = true;
                LlmEndpointDescriptor edited = controller.GetEndpoints().Single().Descriptor;
                edited.BaseUrl = Address;
                CoreAiRoutingUiResult result = await controller.SavePlayerEndpointAsync(endpoint: edited,
                    sessionApiKey: RejectedKey, rememberKey: true, useForChat: true);
                Assert.IsFalse(condition: result.Ok);
                CoreAiDeviceKeys.ResetSession();
                using LlmClientRegistry afterFailure = NewRegistry(store: store);
                LlmEndpointRegistryUiController restarted = new(registry: afterFailure);
                Assert.AreEqual(expected: OtherAddress, actual: restarted.GetEndpoints().Single().Descriptor.BaseUrl);
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: restarted.GetKey(endpointId: "other")));
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task HostSecret_ServesChatButNeverReachesTheEditorOrDeviceKeyStore()
        {
            using LlmClientRegistry registry = NewRegistry(secrets: new HostSecretProvider());
            LlmEndpointDescriptor endpoint = new()
            {
                EndpointId = "managed", DisplayName = "Managed", BaseUrl = Address, Model = Model,
                Kind = LlmEndpointKind.HttpOpenAi, SecretReference = "FIXTURE_MANAGED"
            };
            await registry.AddOrUpdateEndpointAsync(descriptor: endpoint);
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            controller.SelectPlayerEndpoint(endpointId: endpoint.EndpointId);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                Assert.IsEmpty(aString: Field<TextField>(owner: page, name: "_endpointSessionKey").value);
                Toggle remember = Field<Toggle>(owner: page, name: "_endpointRememberKey");
                remember.value = false;
                remember.value = true;
                await page.SaveAndUseAsync();
                Assert.IsTrue(condition: controller.HasKey(endpointId: endpoint.EndpointId));
                Assert.IsEmpty(aString: controller.GetKey(endpointId: endpoint.EndpointId));
                foreach (string row in _deviceRows)
                    Assert.IsFalse(condition: Hash(text: CoreAiDeviceKeys.Store.Read(id: row)) == Hash(text: DummyKey),
                        message: "The host credential reached PlayerPrefs.");
                await AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: Address);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task DeleteWithFailedFileWrite_ReportsSessionOnlyAndRetainsRestoredCredential()
        {
            FailingFileStore store = new();
            using LlmClientRegistry registry = NewRegistry(store: store);
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            store.FailWrites = true;
            CoreAiRoutingUiResult result = await controller.RemoveEndpointAsync(endpointId: "other");
            Assert.IsFalse(condition: result.Ok);
            StringAssert.Contains(expected: "for this session only", actual: result.Message);
            Assert.IsEmpty(collection: registry.GetEndpoints());
            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restored = NewRegistry(store: store);
            LlmEndpointRegistryUiController restarted = new(registry: restored);
            Assert.AreEqual(expected: "other", actual: restarted.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: restarted.GetKey(endpointId: "other")));
        }

        [Test]
        public async Task StaleTest_DoesNotAccuseTheNewAddressOrKey()
        {
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                FillNewEndpoint(page: page, entry: "New");
                TaskCompletionSource<int> held = new();
                _connection.NextStatus = held;
                Task test = page.TestEndpointConnectionAsync();
                Field<TextField>(owner: page, name: "_endpointBaseUrl").value = OtherAddress;
                Field<TextField>(owner: page, name: "_endpointSessionKey").value = RejectedKey;
                held.TrySetResult(result: 401);
                await test;
                Assert.IsEmpty(aString: Field<string>(owner: page, name: "_keyRefusedAt"));
                StringAssert.DoesNotContain(expected: "refused", actual: Field<Label>(owner: page, name: "_endpointOperationStatus").text);
                Assert.AreEqual(expected: DisplayStyle.None, actual: page.TestBadge.style.display.value);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task SaveDoesNotClaimAnUnlistedModelWorks_AndTestUsesTheDraftResponsesShape()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            LlmEndpointDescriptor descriptor = new()
            {
                EndpointId = "different", BaseUrl = Address, Model = "not-advertised", Kind = LlmEndpointKind.HttpOpenAi,
                DeclaredApiSurface = LlmApiSurface.Responses, ExtraBodyJson = "{\"fixture_switch\":true}"
            };
            CoreAiRoutingUiResult save = await controller.SavePlayerEndpointAsync(endpoint: descriptor,
                sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedUnverified, actual: save.SaveStatus);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                StringAssert.Contains(expected: "Model unverified", actual: page.DescribeChatsUse());
                await page.TestEndpointConnectionAsync();
                RecordedRequest completion = _connection.Requests.Last();
                Assert.AreEqual(expected: "/v1/responses", actual: completion.Path);
                Assert.AreEqual(expected: descriptor.Model, actual: completion.Model);
                Assert.AreEqual(expected: true, actual: (bool?)completion.Options["fixture_switch"]);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task PassingTestThenSaveShowsItsSourceAndTimeAfterReload()
        {
            string verified;
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    FillNewEndpoint(page: page, entry: "New");
                    await page.TestEndpointConnectionAsync();
                    await page.SaveAndUseAsync();

                    LlmEndpointSnapshot saved = registry.GetEndpoints().Single();
                    Assert.IsTrue(condition: saved.ModelVerified);
                    verified = saved.ModelVerification;
                    StringAssert.StartsWith(expected: "Model verified by Test connection at ", actual: verified);
                    StringAssert.EndsWith(expected: " UTC", actual: verified);
                    StringAssert.Contains(expected: verified, actual: Field<Label>(owner: page, name: "_savedEndpointSummary").text);
                    StringAssert.DoesNotContain(expected: verified, actual: Field<Label>(owner: page, name: "_chatsUseLine").text);
                    string status = Field<Label>(owner: page, name: "_endpointOperationStatus").text;
                    StringAssert.DoesNotContain(expected: verified, actual: status);
                    StringAssert.DoesNotContain(expected: "unverified", actual: status);
                    StringAssert.DoesNotContain(expected: "will be verified", actual: status);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry reloaded = NewRegistry();
            Assert.AreEqual(expected: verified, actual: reloaded.GetEndpoints().Single().ModelVerification);
            LlmEndpointDescriptor changed = reloaded.GetEndpoints().Single().Descriptor;
            changed.ExtraBodyJson = "{\"fixture_option\":true}";
            LlmEndpointSnapshot afterEdit = await reloaded.AddOrUpdateEndpointAsync(descriptor: changed);
            Assert.IsFalse(condition: afterEdit.ModelVerified);
        }

        [TestCase(arg: "_endpointBaseUrl")]
        [TestCase(arg: "_endpointModel")]
        [TestCase(arg: "_endpointSessionKey")]
        [TestCase(arg: "api-surface")]
        [TestCase(arg: "_endpointName")]
        public async Task ChangingTheDraftAfterTestLeavesItsSaveUnverified(string field)
        {
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                FillNewEndpoint(page: page, entry: "New");
                await page.TestEndpointConnectionAsync();
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: page.TestBadge.style.display.value);

                if (field == "api-surface")
                    Field<VisualElement>(owner: page, name: "_endpointEditor").Q<DropdownField>(
                        name: "coreai-endpoint-option-api-surface").SetValueWithoutNotify(newValue: LlmApiSurface.Responses.ToString());
                else Field<TextField>(owner: page, name: field).SetValueWithoutNotify(
                    newValue: field == "_endpointBaseUrl" ? Address + "/alternate" : "changed-fixture-value");
                await page.SaveAndUseAsync();

                Assert.IsFalse(condition: registry.GetEndpoints().Single().ModelVerified);
                StringAssert.Contains(expected: "Model unverified", actual: page.DescribeChatsUse());
                Assert.AreEqual(expected: DisplayStyle.None, actual: page.TestBadge.style.display.value);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task ForgetKeyRequiresACommittedKeyAndDisappearsAfterForgettingIt()
        {
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                Invoke(owner: page, name: "BeginNewEndpoint");
                Button forget = Field<Button>(owner: page, name: "_endpointClearSessionKeyButton");
                Assert.AreEqual(expected: DisplayStyle.None, actual: forget.style.display.value);
                FillNewEndpoint(page: page, entry: "New");
                Invoke(owner: page, name: "UpdateSaveState");
                Assert.AreEqual(expected: DisplayStyle.None, actual: forget.style.display.value);

                await page.SaveAndUseAsync();
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: forget.style.display.value);
                Invoke(owner: page, name: "ClearSessionKey");
                Assert.AreEqual(expected: DisplayStyle.None, actual: forget.style.display.value);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task PendingReplacement_KeepsTheServingModelInSettingsAndRequests()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            TaskCompletionSource<bool> held = new();
            Task<CoreAiRoutingUiResult> update = null;
            try
            {
                LlmEndpointDescriptor edited = controller.GetEndpoints().Single().Descriptor;
                edited.Model = "replacement-model";
                _server.AdditionalModel = edited.Model;
                _server.HoldNextProbe = held;
                update = controller.SavePlayerEndpointAsync(endpoint: edited, sessionApiKey: DummyKey,
                    rememberKey: true, useForChat: true);
                Assert.IsFalse(condition: update.IsCompleted);
                Assert.AreEqual(expected: edited.Model, actual: registry.GetPendingEndpoint(endpointId: "other").Descriptor.Model);
                StringAssert.DoesNotContain(expected: edited.Model, actual: page.DescribeChatsUse());
                RecordedRequest turn = await SendRecordedTurnAsync(registry: registry, controller: controller);
                Assert.AreEqual(expected: Model, actual: turn.Model);
            }
            finally
            {
                held.TrySetResult(result: true);
                if (update != null) await update;
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task KeylessEndpointWithRememberOff_RemainsUsableAfterReload()
        {
            using (LlmClientRegistry initial = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: initial);
                await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
                {
                    EndpointId = "keyless", BaseUrl = Address, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
                }, sessionApiKey: "", rememberKey: false, useForChat: true);
            }
            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restored = NewRegistry();
            LlmEndpointRegistryUiController restarted = Attach(registry: restored);
            RecordedRequest first = await SendRecordedTurnAsync(registry: restored, controller: restarted);
            Assert.IsFalse(condition: first.HasAuthorization);
        }

        [TestCase("http://127.0.0.1:19111/v1", false)]
        [TestCase("http://192.168.1.44:19111/v1", true)]
        public async Task LocalEndpointRestoresWithoutItsSessionKey(string localAddress, bool legacyFlag)
        {
            const string endpointId = "local-session-key";
            FileLlmEndpointRegistryStore store = new();
            using (LlmClientRegistry initial = NewRegistry(store: store))
            {
                LlmEndpointRegistryUiController controller = Attach(registry: initial);
                CoreAiRoutingUiResult saved = await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
                {
                    EndpointId = endpointId, BaseUrl = localAddress, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
                }, sessionApiKey: DummyKey, rememberKey: false, useForChat: true);
                Assert.IsTrue(condition: saved.Ok, message: saved.Message);
                Assert.IsTrue(condition: (await SendRecordedTurnAsync(registry: initial, controller: controller)).HasAuthorization);
            }

            LlmEndpointRegistryState state = store.Load();
            LlmEndpointDescriptor persisted = state.Endpoints.Single(endpoint => endpoint.EndpointId == endpointId);
            Assert.IsFalse(condition: persisted.PlayerKeyExpected);
            if (legacyFlag)
            {
                persisted.PlayerKeyExpected = true;
                store.Save(state: state);
            }

            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restored = NewRegistry(store: store);
            // WHY: the keyless reload now activates even the legacy PlayerKeyExpected route; the scripted server
            // answers the restored turn, so there is no "request did not complete" stream error to expect. The
            // successful turn and its keyless wire request are asserted strictly by SendRecordedTurnAsync below.
            RecordedRequest first = await SendRecordedTurnAsync(registry: restored, controller: Attach(registry: restored));
            Assert.AreEqual(expected: localAddress, actual: first.Address);
            Assert.IsFalse(condition: first.HasAuthorization);
        }

        [Test]
        public async Task UseEndpointThinkingReversesTheProfileOverride()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            Assert.IsTrue(condition: controller.SetThinking(endpointId: "other", effort: LlmReasoningEffort.Low).Ok);
            string profile = controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent);
            Assert.IsTrue(condition: controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.AiNpc, profileId: profile).Ok);
            Assert.IsTrue(condition: controller.SetProfileThinking(profileId: profile, effort: LlmReasoningEffort.High).Ok);
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                DropdownField roles = Field<DropdownField>(owner: page, name: "_routingRole");
                CollectionAssert.Contains(collection: roles.choices, actual: BuiltInAgentRoleIds.AiNpc);
                roles.SetValueWithoutNotify(newValue: BuiltInAgentRoleIds.AiNpc);
                Invoke(owner: page, name: "RefreshRoutingSelection");
                RoutingLlmClient router = new(registry: registry);
                LlmCompletionRequest before = new() { AgentRoleId = BuiltInAgentRoleIds.AiNpc };
                router.ResolveRequestSettings(request: before);
                Assert.AreEqual(expected: LlmReasoningEffort.High, actual: before.EffectiveReasoningEffort);
                Button inherit = Field<Button>(owner: page, name: "_inheritProfileThinking");
                Assert.IsTrue(condition: inherit.enabledSelf);
                using ClickEvent click = ClickEvent.GetPooled();
                Invoke(owner: inherit.clickable, name: "Invoke", click);
                Assert.IsFalse(condition: inherit.enabledSelf);
                Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: controller.GetProfiles()
                    .Single(candidate => candidate.ProfileId == profile).ReasoningEffort);
                LlmCompletionRequest after = new() { AgentRoleId = BuiltInAgentRoleIds.AiNpc };
                router.ResolveRequestSettings(request: after);
                Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: after.EffectiveReasoningEffort);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [TestCase(HttpStatusCode.Unauthorized, "http://127.0.0.1:19111/v1")]
        [TestCase(HttpStatusCode.Forbidden, "http://127.0.0.1:19111/v1")]
        [TestCase(HttpStatusCode.Unauthorized, "http://192.168.1.44:19111/v1")]
        [TestCase(HttpStatusCode.Forbidden, "http://192.168.1.44:19111/v1")]
        public async Task KeylessLocalEndpointSavesSelectsAndShowsTheServersRefusal(HttpStatusCode status,
            string localAddress)
        {
            const string endpointId = "keyless-local";
            const string reason = "Local inference is disabled by the server.";
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            CoreAiRoutingUiResult saved = await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = endpointId, BaseUrl = localAddress, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: "", rememberKey: false, useForChat: false);
            Assert.IsTrue(condition: saved.Ok, message: saved.Message);
            Assert.IsTrue(condition: controller.SelectPlayerEndpoint(endpointId: endpointId).Ok);
            RecordedRequest first = await SendRecordedTurnAsync(registry: registry, controller: controller);
            Assert.AreEqual(expected: localAddress, actual: first.Address);
            Assert.AreEqual(expected: Model, actual: first.Model);
            Assert.IsFalse(condition: first.HasAuthorization);

            _server.RejectChatStatus = status;
            _server.RejectChatMessage = reason;
            using ChatHarness chat = new(owner: this, registry: registry, controller: controller);
            ChatAgentTurnResult overlay = await ExpectBothChatsToFailAsync(chat: chat);
            StringAssert.Contains(expected: "HTTP " + (int)status, actual: overlay.Message);
            StringAssert.Contains(expected: reason, actual: overlay.Message);
            StringAssert.Contains(expected: reason, actual: chat.Text);
            StringAssert.DoesNotContain(expected: "paste the key", actual: overlay.Message);
            StringAssert.DoesNotContain(expected: "No key is set", actual: overlay.Message);
            StringAssert.DoesNotContain(expected: "paste the key", actual: chat.Text);
            StringAssert.DoesNotContain(expected: "No key is set", actual: chat.Text);
            Assert.IsTrue(condition: _server.Requests.Where(request => request.Address == localAddress)
                .All(request => !request.HasAuthorization));
        }

        [Test]
        public async Task ProfileIdCollision_SaveAndDropdownStillSelectTheRequestedEndpoint()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            registry.AddOrUpdateProfile(profile: new LlmRuntimeProfile { ProfileId = "collision", EndpointId = "other" });
            await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "collision", BaseUrl = Address, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
            Assert.AreEqual(expected: "collision", actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreNotEqual(expected: "collision", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            controller.SelectPlayerEndpoint(endpointId: "other");
            controller.SelectPlayerEndpoint(endpointId: "collision");
            await AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: Address);
        }

        [Test]
        public async Task EditingTheDefaultKeepsThePinnedAgentUntilSaveAndUseOfAnUnusedEndpoint()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "specialist", DisplayName = "Specialist", BaseUrl = Address, Model = Model,
                Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: false);
            registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.Agent, profileId: "specialist");
            registry.AssignRoleProfile(rolePattern: "custom.role", profileId: "specialist");
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                Invoke(owner: page, name: "LoadEndpointById", "other");
                Button save = Field<Button>(owner: page, name: "_applyButton");
                Assert.AreEqual(expected: "Saved", actual: save.text);
                Field<TextField>(owner: page, name: "_endpointName").value = "Updated default";
                Invoke(owner: page, name: "UpdateSaveState");
                Assert.AreEqual(expected: "Save", actual: save.text);
                await page.SaveAndUseAsync();
                Assert.AreEqual(expected: "specialist", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: "other", actual: controller.GetProfileForRole(roleId: "*"));

                FillNewEndpoint(page: page, entry: "New");
                // WHY: the fields were set without a ChangeEvent (detached panel); this is what their callbacks run.
                Invoke(owner: page, name: "UpdateSaveState");
                Assert.AreEqual(expected: "Save and use", actual: save.text);
                await page.SaveAndUseAsync();
                Assert.AreNotEqual(expected: "specialist", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: "specialist", actual: controller.GetProfileForRole(roleId: "custom.role"));
                StringAssert.Contains(expected: "Agent uses:", actual: page.DescribeChatsUse());
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task AgentStatusAndOverlayRouteReportTheirEffectiveRoleAndEndpoint()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "custom-chat", DisplayName = "Custom chat", BaseUrl = Address, Model = Model,
                Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: false);
            registry.AssignRoleProfile(rolePattern: "*", profileId: "custom-chat");
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                StringAssert.StartsWith(expected: "Agent uses:", actual: page.DescribeChatsUse());
                CoreAiRoutingChatModelSelector selector = new(controller: () => controller);
                Assert.AreEqual(expected: "Other model", actual: selector.GetEndpointLabel(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: "Custom chat", actual: selector.GetEndpointLabel(roleId: "CustomRole"));
                using ChatHarness chat = new(owner: this, registry: registry, controller: controller, hubRole: "CustomRole");
                Assert.AreEqual(expected: "Scripted answer", actual: await chat.Panel.SubmitMessageFromExternalAsync(
                    messageText: "Hub custom role"));
                Assert.AreEqual(expected: Address, actual: _server.Requests.Last().Address);
                Assert.AreEqual(expected: ChatAgentTurnOutcome.Completed,
                    actual: (await chat.SendOverlayAsync(text: "World Agent role")).Outcome);
                Assert.AreEqual(expected: OtherAddress, actual: _server.Requests.Last().Address);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task FailedStartupActivation_DoesNotHoldTheFirstTurnBehindAHealthyDefault()
        {
            using (LlmClientRegistry initial = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: initial);
                await SaveOtherAsync(controller: controller, useForChat: false);
                await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
                {
                    EndpointId = "pending", BaseUrl = Address, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
                }, sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
                initial.AssignRoleProfile(rolePattern: "*", profileId: "other");
            }

            BeginFreshBackend();
            HeldRestoreFactory factory = new(inner: NewFactory());
            using LlmClientRegistry restored = NewRegistry(factory: factory);
            try
            {
                await factory.DefaultBuilt.Task;
                await restored.SetEndpointActiveAsync(endpointId: "other", active: true);
                Assert.AreEqual(expected: LlmEndpointLifecycleState.WaitingForHttp,
                    actual: restored.GetEndpoints().Single(predicate: row => row.Descriptor.EndpointId == "pending").State);
                Task<RecordedRequest> sent = SendRecordedTurnAsync(registry: restored, controller: Attach(registry: restored));
                factory.FailPending.TrySetResult(result: true);
                Assert.AreEqual(expected: OtherAddress, actual: (await sent).Address);
            }
            finally
            {
                factory.FailPending.TrySetResult(result: true);
            }
        }

        [TestCase(arg1: false, arg2: false, arg3: 0)]
        [TestCase(arg1: true, arg2: false, arg3: 500)]
        [TestCase(arg1: false, arg2: true, arg3: 500)]
        public void WebGlSynthetic500_IsDifferentFromAReadableHttp500(bool headers, bool body, int expected)
        {
            Assert.AreEqual(expected: expected, actual: UnityWebRequestLlmConnectionHttp.ReadableStatus(
                responseCode: 500, connectionError: false, hasHeaders: headers, hasBody: body));
        }

        [Test]
        public async Task LocalDiscoverySharesOneScanAndWithdrawsRenderedSuggestions()
        {
            IReadOnlyList<string> addresses = CoreAiBackend.LocalModelAddresses;
            bool enabled = CoreAiBackend.LocalModelDiscoveryEnabled;
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                CoreAiBackend.LocalModelAddresses = new[] { "http://127.0.0.1:1234/v1" };
                CoreAiBackend.LocalModelDiscoveryEnabled = true;
                TaskCompletionSource<int> held = new();
                _connection.NextStatus = held;
                Task<LlmEndpointDescriptor[]> first = CoreAiBackend.FindLocalModelServersAsync();
                Task<LlmEndpointDescriptor[]> second = CoreAiBackend.FindLocalModelServersAsync();
                Task render = page.FindLocalModelSuggestionsAsync();
                TextField name = Field<TextField>(owner: page, name: "_endpointName");
                name.value = "lan";
                Assert.AreEqual(expected: 1, actual: _connection.Requests.Count);
                held.TrySetResult(result: 200);
                await Task.WhenAll(first, second);
                await render;
                VisualElement suggestions = Field<VisualElement>(owner: page, name: "_localModelSuggestions");
                Assert.AreEqual(expected: 1, actual: suggestions.childCount);
                TextField address = Field<TextField>(owner: page, name: "_endpointBaseUrl");
                Assert.AreEqual(expected: "http://127.0.0.1:1234/v1", actual: address.value);
                Assert.AreEqual(expected: "lan", actual: name.value);
                Invoke(owner: page, name: "BeginNewEndpoint");
                Assert.AreEqual(expected: "http://127.0.0.1:1234/v1", actual: address.value);
                CoreAiBackend.LocalModelDiscoveryEnabled = false;
                Assert.AreEqual(expected: 0, actual: suggestions.childCount);
            }
            finally
            {
                page.OnDestroyed();
                CoreAiBackend.LocalModelAddresses = addresses;
                CoreAiBackend.LocalModelDiscoveryEnabled = enabled;
            }
        }

        [Test]
        public void NewDraftUsesALiveHttpDefaultOrShowsAnExplicitExample()
        {
            CoreAiBackendStatus host = new(mode: LlmExecutionMode.ClientOwnedApi, baseUrl: Address, model: Model,
                ggufModelPath: "", isLive: true);
            Assert.AreEqual(expected: Address, actual: HubSettingsPage.SuggestedDraftAddress(host: host, discoveredAddress: ""));
            Assert.AreEqual(expected: OtherAddress, actual: HubSettingsPage.SuggestedDraftAddress(host: host,
                discoveredAddress: OtherAddress));
            Assert.IsEmpty(aString: HubSettingsPage.SuggestedDraftAddress(host: default, discoveredAddress: ""));

            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                TextField address = Field<TextField>(owner: page, name: "_endpointBaseUrl");
                Assert.IsEmpty(aString: address.value);
                Assert.AreEqual(expected: "e.g. http://127.0.0.1:1234/v1",
                    actual: address.Q<Label>(className: "coreai-hub-placeholder").text);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public async Task FetchOnlyModelFillsTheDraftAndLeavesAnExplicitModelEditable()
        {
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            try
            {
                Invoke(owner: page, name: "BeginNewEndpoint");
                Field<TextField>(owner: page, name: "_endpointBaseUrl").value = Address;
                TextField model = Field<TextField>(owner: page, name: "_endpointModel");
                DropdownField picker = Field<DropdownField>(owner: page, name: "_endpointModelPicker");
                Assert.IsEmpty(aString: model.value);
                await page.FetchEndpointModelsAsync();
                Assert.AreEqual(expected: Model, actual: model.value);
                Assert.AreEqual(expected: DisplayStyle.None, actual: picker.style.display.value);
                await page.FetchEndpointModelsAsync();
                Assert.AreEqual(expected: "Found the selected model.",
                    actual: Field<Label>(owner: page, name: "_endpointOperationStatus").text);

                model.value = "explicit-model-alias";
                await page.FetchEndpointModelsAsync();
                Assert.AreEqual(expected: "explicit-model-alias", actual: model.value);
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: picker.style.display.value);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [TestCase("lan")]
        [TestCase("")]
        public async Task NameEnteredBeforeAddressSurvivesFetchChoiceSaveAndReload(string name)
        {
            const string otherModel = "another-scripted-model";
            _connection.AdditionalModel = otherModel;
            _server.AdditionalModel = otherModel;
            string expectedName = name.Length == 0
                ? LlmEndpointDescriptor.DeriveDisplayName(baseUrl: Address, model: otherModel) : name;
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    Invoke(owner: page, name: "BeginNewEndpoint");
                    Field<TextField>(owner: page, name: "_endpointName").value = name;
                    Field<TextField>(owner: page, name: "_endpointBaseUrl").value = Address;
                    Field<TextField>(owner: page, name: "_endpointModel").value = Model;
                    await page.FetchEndpointModelsAsync();
                    DropdownField picker = Field<DropdownField>(owner: page, name: "_endpointModelPicker");
                    Assert.AreEqual(expected: DisplayStyle.Flex, actual: picker.style.display.value);
                    Assert.AreEqual(expected: Model, actual: picker.value);
                    Assert.That(actual: picker.choices, expression: Does.Contain(expected: otherModel));
                    Invoke(owner: page, name: "PickEndpointModel", otherModel);
                    await page.SaveAndUseAsync();
                    LlmEndpointDescriptor saved = controller.GetEndpoints().Single().Descriptor;
                    Assert.AreEqual(expected: expectedName, actual: saved.DisplayName);
                    Assert.AreEqual(expected: otherModel, actual: saved.Model);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            using LlmClientRegistry restored = NewRegistry();
            Assert.AreEqual(expected: expectedName, actual: Attach(registry: restored).GetEndpoints().Single().Descriptor.DisplayName);
        }

        [Test]
        public async Task ReadinessAndToolsUseTheDeclaredSurfaceForAuto()
        {
            _server.ModelsMissing = true;
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "declared", BaseUrl = Address, Model = Model, Kind = LlmEndpointKind.HttpOpenAi,
                DeclaredApiSurface = LlmApiSurface.Responses
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
            CollectionAssert.AreEqual(expected: new[] { LlmApiSurface.Responses }, actual: _tools.Calls);
            RecordedRequest turn = await SendRecordedTurnAsync(registry: registry, controller: controller);
            Assert.AreEqual(expected: "/v1/responses", actual: turn.Path);
        }

        [Test]
        public async Task NativeMessages_TestSaveAndFirstChatShareTheSameWireContract()
        {
            LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                memoryStore: null, readinessProbe: new UnityWebRequestOpenAiReadinessProbe(http: _connection, inBrowser: true),
                toolChannelProbe: _tools);
            using LlmClientRegistry registry = NewRegistry(factory: factory);
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            LlmEndpointDescriptor endpoint = new()
            {
                EndpointId = "native-messages", DisplayName = "Messages fixture", BaseUrl = Address, Model = Model,
                Kind = LlmEndpointKind.HttpOpenAi, DeclaredApiSurface = LlmApiSurface.AnthropicMessages,
                ToolChannel = LlmToolChannel.Native,
                // WHY: this test counts every ConnectionScript request. With Auto vision, activation runs
                // DiscoverVisionAsync, which spends two extra /models and /model/info requests on the same
                // transport. An explicit text-only answer keeps the two-request Test+Save wire contract intact.
                VisionOverride = false
            };

            LlmConnectionCheckResult test = await controller.TestEndpointAsync(endpoint: endpoint, playerKey: DummyKey,
                timeoutSeconds: 5, cancellationToken: default);
            Assert.IsTrue(condition: test.ModelAnswered, message: test.Message);
            CoreAiRoutingUiResult save = await controller.SavePlayerEndpointAsync(endpoint: endpoint, sessionApiKey: DummyKey,
                rememberKey: true, useForChat: true);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedAndReady, actual: save.SaveStatus, message: save.Message);
            Assert.AreEqual(expected: 2, actual: _connection.Requests.Count);
            foreach (RecordedRequest request in _connection.Requests)
            {
                Assert.AreEqual(expected: "/v1/messages", actual: request.Path);
                Assert.AreEqual(expected: Model, actual: request.Model);
                Assert.IsTrue(condition: request.HasNativeHeaders);
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: request.AuthorizationHash);
            }
            RecordedRequest chat = await SendRecordedTurnAsync(registry: registry, controller: controller);
            Assert.AreEqual(expected: "/v1/messages", actual: chat.Path);
            Assert.AreEqual(expected: Model, actual: chat.Model);
            Assert.IsTrue(condition: chat.HasNativeHeaders);
            Assert.AreEqual(expected: Hash(text: DummyKey), actual: chat.AuthorizationHash);
        }

        [Test]
        public async Task ReplaceableRegistry_ReceivesTheWholePlayerSaveAndCommitsBeforeItsProbe()
        {
            using LlmClientRegistry registry = NewRegistry();
            PlayerRegistryAdapter adapter = new(inner: registry);
            LlmEndpointRegistryUiController controller = new(registry: adapter);
            TaskCompletionSource<bool> held = new();
            _server.HoldNextProbe = held;
            Task<CoreAiRoutingUiResult> saving = controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "wrapped", BaseUrl = Address, Model = Model, Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
            try
            {
                Assert.AreEqual(expected: 1, actual: adapter.PlayerSaves);
                Assert.IsFalse(condition: saving.IsCompleted);
                CoreAiDeviceKeys.ResetSession();
                using LlmClientRegistry restored = NewRegistry();
                Assert.AreEqual(expected: "wrapped", actual: restored.GetRoleProfile(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: restored.GetEndpointKey(endpointId: "wrapped")));
            }
            finally
            {
                held.TrySetResult(result: true);
                await saving;
            }
        }

        private static JObject CaptureCompletedSetup(LlmClientRegistry registry, LlmEndpointRegistryUiController controller,
            HubSettingsPage page)
        {
            LlmEndpointSnapshot endpoint = controller.GetEndpoints().Single();
            LlmRoleRouteSnapshot route = registry.ResolveRouteForRole(roleId: BuiltInAgentRoleIds.Agent, explicitProfileId: "");
            CoreAiBackendStatus host = CoreAiBackend.Status;
            return JObject.FromObject(o: new
            {
                descriptor = endpoint.Descriptor, lifecycle = endpoint.State,
                route.EndpointId, route.ProfileId, route.Model, route.Mode, route.ContextWindowTokens, route.MaxOutputTokens,
                route.IsRouted, defaultProfile = controller.GetProfileForRole(roleId: "*"),
                agentProfile = controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent),
                compatibilityRole = controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat),
                customProfile = controller.GetProfileForRole(roleId: "custom.worker"), profiles = controller.GetProfiles(),
                selection = page.ChatsUseEndpointId(), dropdown = Field<DropdownField>(owner: page, name: "_savedEndpointPicker").value,
                remember = CoreAiDeviceKeys.RememberEndpoint(descriptor: endpoint.Descriptor),
                key = Hash(text: controller.GetKey(endpointId: endpoint.Descriptor.EndpointId)),
                hostMode = host.Mode, host.BaseUrl, hostModel = host.Model, host.GgufModelPath, host.IsLive
            });
        }

        private async Task<RecordedRequest> SendRecordedTurnAsync(LlmClientRegistry registry,
            LlmEndpointRegistryUiController controller, int expectedRequests = 1)
        {
            int start = _server.Requests.Count;
            using ChatHarness chat = new(owner: this, registry: registry, controller: controller);
            Assert.AreEqual(expected: "Scripted answer", actual: await chat.Panel.SubmitMessageFromExternalAsync(
                messageText: "Round trip"));
            RecordedRequest[] sent = _server.Requests.Skip(count: start).Where(predicate: request => !request.IsProbe).ToArray();
            Assert.AreEqual(expected: expectedRequests, actual: sent.Length);
            return sent.Last();
        }

        private static void AssertSameRequest(RecordedRequest expected, RecordedRequest actual)
        {
            Assert.AreEqual(expected: expected.Address, actual: actual.Address);
            Assert.AreEqual(expected: expected.Path, actual: actual.Path);
            Assert.AreEqual(expected: expected.Model, actual: actual.Model);
            Assert.IsTrue(condition: actual.HasAuthorization);
            Assert.AreEqual(expected: expected.AuthorizationHash, actual: actual.AuthorizationHash);
            Assert.IsTrue(condition: JToken.DeepEquals(t1: expected.Options, t2: actual.Options));
        }

        [TestCase(arg1: "Automatic", arg2: false)]
        [TestCase(arg1: "New", arg2: true)]
        [TestCase(arg1: "Template", arg2: false)]
        public async Task Setup_BothChatsAndTheNextRegistryUseTheSavedCredentials(string entry, bool olderDefault)
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                if (olderDefault)
                {
                    _server.RejectModelsFor = "other-model.example.test";
                    CoreAiRoutingUiResult old = await SaveOtherAsync(controller: controller, useForChat: true,
                        key: RejectedKey);
                    Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedActivationFailed, actual: old.SaveStatus);
                }

                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    FillNewEndpoint(page: page, entry: entry);
                    await page.SaveAndUseAsync();
                    await AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: Address);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            CoreAiDeviceKeys.ResetSession();
            _server.Requests.Clear();
            using LlmClientRegistry reloaded = NewRegistry();
            LlmEndpointRegistryUiController restored = Attach(registry: reloaded);
            HubSettingsPage newPage = NewSettingsPage(controller: restored);
            try
            {
                Assert.AreEqual(expected: Address, actual: Field<TextField>(owner: newPage, name: "_endpointBaseUrl").value);
                Assert.AreEqual(expected: Model, actual: Field<TextField>(owner: newPage, name: "_endpointModel").value);
                string selected = restored.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent);
                Assert.IsNotEmpty(aString: selected);
                Assert.AreEqual(expected: selected, actual: restored.GetProfileForRole(roleId: "*"));
                Assert.IsTrue(condition: CoreAiDeviceKeys.RememberEndpoint(descriptor:
                    restored.GetEndpoints().Single(predicate: row => row.Descriptor.EndpointId == selected).Descriptor));
                // WHY: restoring the saved endpoint legitimately re-runs image-input discovery. That
                // synthetic diagnostic request is not a chat turn; do not disable vision to hide it.
                _server.Requests.Clear();
                Assert.IsEmpty(collection: _server.Requests);
                await AssertBothChatsAsync(registry: reloaded, controller: restored, expectedAddress: Address);
            }
            finally
            {
                newPage.OnDestroyed();
            }
        }

        [Test]
        public async Task LocalDiscovery_RuntimeOffOnOffUsesOnlyConfiguredLoopbackAddresses()
        {
            ILlmConnectionHttp previousHttp = CoreAiBackend.ConnectionHttp;
            IReadOnlyList<string> previousAddresses = CoreAiBackend.LocalModelAddresses;
            bool previousEnabled = CoreAiBackend.LocalModelDiscoveryEnabled;
            LocalDiscoveryTransport transport = new();
            try
            {
                CoreAiBackend.ConnectionHttp = transport;
                CoreAiBackend.LocalModelAddresses = new[]
                {
                    "http://127.0.0.1:12000/v1", "http://localhost:12001/v1", Address
                };
                CoreAiBackend.LocalModelDiscoveryEnabled = false;
                Assert.IsEmpty(collection: await CoreAiBackend.FindLocalModelServersAsync());
                CoreAiBackend.LocalModelDiscoveryEnabled = true;
                LlmEndpointDescriptor[] found = await CoreAiBackend.FindLocalModelServersAsync();
                Assert.AreEqual(expected: 1, actual: found.Length);
                Assert.AreEqual(expected: "http://127.0.0.1:12000/v1", actual: found[0].BaseUrl);
                Assert.AreEqual(expected: Model, actual: found[0].Model);
                Assert.AreEqual(expected: 2, actual: transport.Count);
                CoreAiBackend.LocalModelDiscoveryEnabled = false;
                Assert.IsEmpty(collection: await CoreAiBackend.FindLocalModelServersAsync());
                Assert.AreEqual(expected: 2, actual: transport.Count);
            }
            finally
            {
                CoreAiBackend.ConnectionHttp = previousHttp;
                CoreAiBackend.LocalModelAddresses = previousAddresses;
                CoreAiBackend.LocalModelDiscoveryEnabled = previousEnabled;
            }
        }

        [Test]
        public async Task ReloadDuringFirstProbe_DoesNotLoseTheNewEndpointCredentialOrSelection()
        {
            TaskCompletionSource<bool> held = new();
            _server.HoldNextProbe = held;
            using LlmClientRegistry registry = NewRegistry();
            HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
            FillNewEndpoint(page: page, entry: "New");
            Task saving = SaveFormAsync(page: page);
            try
            {
                Assert.IsFalse(condition: saving.IsCompleted);
                Assert.IsTrue(condition: _server.Requests[0].HasAuthorization);
                CoreAiDeviceKeys.ResetSession();
                using LlmClientRegistry restarted = NewRegistry();
                LlmEndpointRegistryUiController restored = Attach(registry: restarted);
                string selection = restored.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent);
                Assert.IsNotEmpty(aString: selection);
                Assert.AreEqual(expected: selection, actual: restored.GetProfileForRole(roleId: "*"));
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: Hash(text: restored.GetKey(endpointId: selection)));
                Assert.IsFalse(condition: held.Task.IsCompleted);
                await AssertBothChatsAsync(registry: restarted, controller: restored, expectedAddress: Address);
            }
            finally
            {
                page.OnDestroyed();
                held.TrySetResult(result: true);
                await saving;
            }
        }

        [Test]
        public async Task RememberOff_RestoresTheEndpointAndLetsTheProviderDecideWhetherItNeedsAKey()
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                HubSettingsPage page = NewSettingsPage(controller: Attach(registry: registry));
                try
                {
                    FillNewEndpoint(page: page, entry: "New");
                    Field<Toggle>(owner: page, name: "_endpointRememberKey").value = false;
                    await SaveFormAsync(page: page);
                    Assert.IsTrue(condition: _server.Requests.First().HasAuthorization);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            CoreAiDeviceKeys.ResetSession();
            _server.Requests.Clear();
            using LlmClientRegistry reloaded = NewRegistry();
            HubSettingsPage restored = NewSettingsPage(controller: Attach(registry: reloaded));
            try
            {
                Assert.IsEmpty(aString: Field<TextField>(owner: restored, name: "_endpointSessionKey").value);
                Assert.IsFalse(condition: Field<Toggle>(owner: restored, name: "_endpointRememberKey").value);
                // WHY: Remember off stores no key but must not turn the remote route off - the provider decides
                // whether it needs a key. The restored endpoint is active and keyless, so SendRecordedTurnAsync
                // gets the scripted answer with no Authorization; there is no stream error to expect.
                RecordedRequest first = await SendRecordedTurnAsync(registry: reloaded, controller: Attach(registry: reloaded));
                Assert.AreEqual(expected: Address, actual: first.Address);
                Assert.IsFalse(condition: first.HasAuthorization);
            }
            finally
            {
                restored.OnDestroyed();
            }
        }

        [Test]
        public async Task DropdownRequiresConfirmationOnlyForDirtyEdits_ThenSwitchesBothChatsAndPersists()
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                await SaveOtherAsync(controller: controller, useForChat: false);
                HubSettingsPage page = NewSettingsPage(controller: controller);
                try
                {
                    FillNewEndpoint(page: page, entry: "New");
                    await SaveFormAsync(page: page);
                    DropdownField picker = Field<DropdownField>(owner: page, name: "_savedEndpointPicker");
                    string choice = picker.choices.Single(predicate: label => label.StartsWith(value: "Other model", comparisonType: StringComparison.Ordinal));
                    TextField model = Field<TextField>(owner: page, name: "_endpointModel");
                    string previous = picker.value;
                    model.value = "unsaved-model";
                    page.ChangeEndpointSelection(previousLabel: previous, selectedLabel: choice);
                    Assert.AreEqual(expected: "unsaved-model", actual: model.value);
                    Assert.AreEqual(expected: previous, actual: picker.value);
                    Assert.AreEqual(expected: DisplayStyle.Flex,
                        actual: Field<Button>(owner: page, name: "_confirmEndpointSwitch").style.display.value);
                    model.value = Model;
                    page.ChangeEndpointSelection(previousLabel: previous, selectedLabel: choice);
                    await AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: OtherAddress);
                }
                finally
                {
                    page.OnDestroyed();
                }
            }

            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restarted = NewRegistry();
            await AssertBothChatsAsync(registry: restarted, controller: Attach(registry: restarted),
                expectedAddress: OtherAddress);
        }

        [UnityTest]
        public IEnumerator HeaderAndSettingsMenusStayInTheHubAndSelectingAnEndpointPersistsForBothChats()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message: "Popup placement and text measurement need a graphics device; headless setup tests run separately.");
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                Task<CoreAiRoutingUiResult> first = SaveOtherAsync(controller: controller, useForChat: true);
                yield return new WaitUntil(() => first.IsCompleted);
                Assert.IsTrue(condition: first.GetAwaiter().GetResult().Ok);
                string longName = "Long endpoint with a model identifier that exceeds the available popup width at 420 pixels";
                Task<CoreAiRoutingUiResult> next = controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
                {
                    DisplayName = longName, EndpointId = "popup-choice", BaseUrl = Address, Model = Model,
                    Active = false, Kind = LlmEndpointKind.HttpOpenAi
                }, sessionApiKey: DummyKey, rememberKey: true, useForChat: false);
                yield return new WaitUntil(() => next.IsCompleted);
                Assert.IsTrue(condition: next.GetAwaiter().GetResult().Ok);

                const string chatAssets = "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat";
                HubPageRegistry pages = new();
                HubChatPage chat = new(chatTemplate: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: chatAssets + ".uxml"),
                    chatStyleSheet: AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: chatAssets + ".uss"))
                    { DefaultRoleId = BuiltInAgentRoleIds.Agent };
                HubSettingsPage settings = new(settings: _settings, routingController: controller);
                pages.Register(pageId: chat.PageId, factory: () => chat);
                pages.Register(pageId: settings.PageId, factory: () => settings);
                using HubContractRegressionTests.WindowHarness window = new(registry: pages);
                using FileAgentMemoryStore history = new();
                AgentMemoryPolicy memory = new();
                const string longRole = "RegisteredRoleWithAnUnusuallyLongNameForTheChatHeader";
                memory.ApplyRoleDefinition(definition: new RoleDefinition(id: longRole));
                VisualElement bounds = window.Window.PopupBounds;
                window.Window.SetCollapsed(collapsed: false);

                foreach (Vector2Int size in new[] { new Vector2Int(x: 1280, y: 720), new Vector2Int(x: 420, y: 800) })
                {
                    window.Host.position = new Rect(x: 0, y: 0, width: size.x, height: size.y);
                    bounds.style.width = size.x;
                    bounds.style.height = size.y;
                    CoreAiChatPanel panel = window.OpenEmbeddedChat(page: chat);
                    yield return null;
                    yield return null;
                    Assert.IsNull(anObject: bounds.Q<DropdownField>(className: "coreai-chat-agent-dropdown"));
                    Button toggle = bounds.Q<Button>(className: "coreai-chat-api-toggle");
                    HubContractRegressionTests.Submit(control: toggle);
                    yield return null;
                    yield return null;
                    VisualElement popup = HubContractRegressionTests.VerifyPopup(bounds: bounds, expectedRows: 7, minimumWidth: 260);
                    Assert.AreEqual(expected: toggle.worldBound.yMax, actual: popup.worldBound.yMin, delta: 2f);
                    Assert.GreaterOrEqual(arg1: popup.worldBound.width, arg2: toggle.worldBound.width - 1);
                    List<Button> checkedRows = popup.Query<Button>(className: "coreai-anchored-menu-row--selected").ToList();
                    Assert.AreEqual(expected: 1, actual: checkedRows.Count);
                    Assert.AreEqual(expected: "Use for chats: Other model", actual: checkedRows[0]
                        .Q<Label>(className: "coreai-anchored-menu-title").text);
                    Assert.IsTrue(condition: popup.Query<Label>(className: "coreai-anchored-menu-status").ToList()
                        .Exists(match: label => label.text == "Ready"));
                    Assert.IsTrue(condition: window.Window.RequestEscape());
                    Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));

                    if (panel.ChatService == null)
                        panel.ChatService = CreateChatService(registry: registry, controller: controller, history: history, memory: memory);
                    memory.SetPlayerChatRoleOffered(roleId: longRole, offered: true);
                    Invoke(owner: panel, name: "RefreshAgentDropdown");
                    DropdownField role = bounds.Q<DropdownField>(className: "coreai-chat-agent-dropdown");
                    role.value = longRole;
                    yield return null;
                    yield return null;
                    Assert.AreEqual(expected: longRole, actual: role.tooltip);
                    Assert.AreEqual(expected: longRole, actual: bounds.Q<Label>(name: "coreai-chat-full-role").text);
                    Assert.IsNotNull(anObject: bounds.Q(name: "coreai-chat-usage"));
                    Assert.LessOrEqual(arg1: bounds.Q<Label>(name: "coreai-chat-header-title").worldBound.xMax,
                        arg2: role.worldBound.xMin + 1);
                    Assert.LessOrEqual(arg1: role.worldBound.xMax, arg2: toggle.worldBound.xMin + 1);
                    Assert.LessOrEqual(arg1: toggle.worldBound.xMax,
                        arg2: bounds.Q<Button>(name: "coreai-chat-clear").worldBound.xMin + 1);
                    role.value = BuiltInAgentRoleIds.Agent;
                    memory.SetPlayerChatRoleOffered(roleId: longRole, offered: false);
                    Invoke(owner: panel, name: "RefreshAgentDropdown");

                    HubContractRegressionTests.Submit(control: toggle);
                    yield return null;
                    SendOutsidePointerDown(target: bounds.Q<Label>(name: "coreai-chat-header-title"));
                    Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
                    HubContractRegressionTests.Submit(control: toggle);
                    yield return null;
                    HubContractRegressionTests.Submit(control: MenuRow(bounds: bounds, title: "AI Settings > Model"));
                    yield return null;
                    yield return null;
                    Assert.IsNotNull(anObject: bounds.Q(name: "coreai-settings-current"));

                    Field<Foldout>(owner: settings, name: "_endpointAdvanced").value = true;
                    string[] ids = Enumerable.Range(start: 1, count: 50).Select(index => "model-" + index).Append(element: longName).ToArray();
                    Field<HubSettingsPage.ModelDiscovery>(owner: settings, name: "_endpointDiscovery").SetResult(
                        result: new CoreAiModelListResult(ok: true, models: ids, error: ""), currentModel: Model, arranger: null);
                    DropdownField[] fields = { Field<DropdownField>(owner: settings, name: "_savedEndpointPicker"),
                        Field<DropdownField>(owner: settings, name: "_providerTemplatePicker"),
                        Field<DropdownField>(owner: settings, name: "_endpointModelPicker"),
                        Field<DropdownField>(owner: settings, name: "_endpointReasoningDialect") };
                    ScrollView pageScroll = bounds.Q(name: "coreai-settings-root").Q<ScrollView>();
                    yield return null;
                    foreach (DropdownField field in fields)
                    {
                        pageScroll.ScrollTo(child: field);
                        yield return null;
                        HubContractRegressionTests.Submit(control: field);
                        yield return null;
                        yield return null;
                        bool longList = field == fields[2];
                        VisualElement menu = HubContractRegressionTests.VerifyPopup(bounds: bounds,
                            expectedRows: field.choices.Count - (field == fields[1] || longList ? 1 : 0),
                            expectVerticalScroll: longList);
                        CollectionAssert.AreEqual(expected: field.choices.Skip(count: field == fields[1] || longList ? 1 : 0),
                            actual: menu.Query<Label>(className: "coreai-anchored-menu-title").ToList().Select(label => label.text));
                        CoreAiPopupMenu.CloseWithin(bounds: bounds);
                    }
                }

                window.Window.ActivatePage(pageId: chat.PageId);
                yield return null;
                HubContractRegressionTests.Submit(control: bounds.Q<Button>(className: "coreai-chat-api-toggle"));
                yield return null;
                HubContractRegressionTests.Submit(control: MenuRow(bounds: bounds, title: "Use for Agent: " + longName));
                yield return null;
                Assert.AreEqual(expected: "other", actual: controller.ResolveChatEndpointId(roleId: "Specialist"));
                Button endpointTrigger = bounds.Q<Button>(className: "coreai-chat-api-toggle");
                HubContractRegressionTests.Submit(control: endpointTrigger);
                HubContractRegressionTests.Submit(control: MenuRow(bounds: bounds, title: "Automatic"));
                yield return null;
                Assert.AreEqual(expected: "", actual: controller.GetRoleProfileOverride(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: "other", actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
                HubContractRegressionTests.Submit(control: endpointTrigger);
                HubContractRegressionTests.Submit(control: MenuRow(bounds: bounds, title: "Use for chats: " + longName));
                yield return null;
                yield return null;
                Assert.AreEqual(expected: "popup-choice", actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
                Task chats = AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: Address);
                yield return new WaitUntil(() => chats.IsCompleted);
                chats.GetAwaiter().GetResult();
            }

            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restored = NewRegistry();
            Task reloaded = AssertBothChatsAsync(registry: restored, controller: Attach(registry: restored), expectedAddress: Address);
            yield return new WaitUntil(() => reloaded.IsCompleted);
            reloaded.GetAwaiter().GetResult();
        }

        [Test]
        public async Task PlayerRoleSelection_RestoresInBothChatsAndClearsWhenNoLongerOffered()
        {
            const string customRole = "CustomRole";
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                await SaveOtherAsync(controller: controller, useForChat: true);
                using ChatHarness chat = new(owner: this, registry: registry, controller: controller, offerCustomRole: true);
                using ChangeEvent<string> selected = ChangeEvent<string>.GetPooled(previousValue: BuiltInAgentRoleIds.Agent,
                    newValue: customRole);
                Invoke(owner: chat.Panel, name: "OnAgentDropdownChanged", selected);
                Assert.AreEqual(expected: customRole, actual: registry.ReadPlayerChatRole());
            }
            using (LlmClientRegistry restarted = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: restarted);
                using ChatHarness chat = new(owner: this, registry: restarted, controller: controller, offerCustomRole: true);
                Assert.AreEqual(expected: customRole, actual: Field<string>(owner: chat.Panel, name: "_activeRoleId"));
                Assert.AreEqual(expected: customRole, actual: chat.Turns.ActiveRoleId);
            }
            using LlmClientRegistry withdrawn = NewRegistry();
            using ChatHarness fallback = new(owner: this, registry: withdrawn, controller: Attach(registry: withdrawn));
            StringAssert.Contains(expected: "The selected chat role 'CustomRole' is no longer available. Using Agent.",
                actual: fallback.Text);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: fallback.Turns.ActiveRoleId);
            Assert.AreEqual(expected: "", actual: withdrawn.ReadPlayerChatRole());
        }

        [Test]
        public async Task EndpointMenuRoleOverrideAndAutomatic_RoundTripIndependentlyOfTheSharedRoute()
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                Assert.IsTrue(condition: (await SaveOtherAsync(controller: controller, useForChat: true)).Ok);
                Assert.IsTrue(condition: (await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
                {
                    EndpointId = "same-display-name", DisplayName = "Other model", BaseUrl = Address,
                    Model = Model, Kind = LlmEndpointKind.HttpOpenAi, Active = false
                }, sessionApiKey: DummyKey, rememberKey: true, useForChat: false)).Ok);
                const string chatAsset = "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml";
                HubPageRegistry pages = new();
                HubChatPage page = new(chatTemplate: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: chatAsset));
                pages.Register(pageId: page.PageId, factory: () => page);
                using HubContractRegressionTests.WindowHarness window = new(registry: pages);
                window.Window.SetCollapsed(collapsed: false);
                window.OpenEmbeddedChat(page: page);
                VisualElement bounds = window.Window.PopupBounds;
                HubContractRegressionTests.Submit(control: bounds.Q<Button>(className: "coreai-chat-api-toggle"));
                Assert.IsNotNull(anObject: MenuRow(bounds: bounds, title: "Use for chats: other · Other model"));
                Assert.IsNotNull(anObject: MenuRow(bounds: bounds, title: "Use for chats: same-display-name · Other model"));
                CoreAiPopupMenu.CloseWithin(bounds: bounds);
                CoreAiRoutingUiResult result = controller.SelectRoleEndpoint(roleId: "Specialist", endpointId: "same-display-name");
                Assert.IsTrue(condition: result.Ok);
                StringAssert.Contains(expected: "Starting", actual: result.Message);
                Assert.AreEqual(expected: "other", actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
            }
            using (LlmClientRegistry restored = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: restored);
                Assert.AreEqual(expected: "same-display-name", actual: controller.ResolveChatEndpointId(roleId: "Specialist"));
                Assert.IsTrue(condition: controller.AssignProfileToRole(roleId: "Specialist", profileId: "").Ok);
                Assert.IsTrue(condition: controller.SelectPlayerEndpoint(endpointId: "").Ok);
            }
            using LlmClientRegistry cleared = NewRegistry();
            LlmEndpointRegistryUiController final = Attach(registry: cleared);
            Assert.AreEqual(expected: "", actual: final.GetRoleProfileOverride(roleId: "Specialist"));
            Assert.AreEqual(expected: "", actual: final.GetRoleProfileOverride(roleId: "*"));
        }

        private static Button MenuRow(VisualElement bounds, string title) => bounds.Q(name: "coreai-anchored-menu")
            .Query<Button>(className: "coreai-anchored-menu-row").ToList()
            .Single(predicate: row => row.Q<Label>(className: "coreai-anchored-menu-title").text == title);

        [Test]
        public async Task EndpointMenuMarksTheReadyFallbackServingTheCustomRole()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            Assert.IsTrue(condition: (await SaveOtherAsync(controller: controller, useForChat: true)).Ok);
            Assert.IsTrue(condition: (await controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "inactive", DisplayName = "Inactive model", BaseUrl = Address,
                Model = Model, Kind = LlmEndpointKind.HttpOpenAi, Active = false
            }, sessionApiKey: DummyKey, rememberKey: false, useForChat: false)).Ok);
            const string roleId = "CustomRole";
            registry.AddOrUpdateProfile(profile: new LlmRuntimeProfile
            {
                ProfileId = "specialist-route", EndpointId = "inactive", FallbackProfileIds = new[] { "other" }
            });
            registry.AssignRoleProfile(rolePattern: roleId, profileId: "specialist-route");

            HubPageRegistry pages = new();
            HubChatPage page = new(chatTemplate: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml")) { DefaultRoleId = roleId };
            pages.Register(pageId: page.PageId, factory: () => page);
            using HubContractRegressionTests.WindowHarness window = new(registry: pages);
            window.Window.SetCollapsed(collapsed: false);
            window.OpenEmbeddedChat(page: page);
            VisualElement bounds = window.Window.PopupBounds;
            HubContractRegressionTests.Submit(control: bounds.Q<Button>(className: "coreai-chat-api-toggle"));

            Assert.AreEqual(expected: "other", actual: controller.ResolveChatEndpointId(roleId: roleId));
            Button selected = bounds.Query<Button>(className: "coreai-anchored-menu-row--selected").ToList().Single();
            Assert.AreSame(expected: MenuRow(bounds: bounds, title: "Use for CustomRole: Other model"), actual: selected);
        }

        [Test]
        public async Task RecoveryRepairsOnlyTheCustomRoleThatFailed()
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            Assert.IsTrue(condition: (await SaveOtherAsync(controller: controller, useForChat: false)).Ok);
            const string roleId = "CustomRole";
            using ChatHarness chat = new(owner: this, registry: registry, controller: controller, hubRole: roleId);
            Invoke(owner: chat.Panel, name: "OfferEndpointRecovery");
            Button recovery = chat.Scroll.Q<Button>(className: "coreai-chat-endpoint-recovery");
            Assert.IsNotNull(anObject: recovery);

            // WHY: ChatHarness puts the panel on a detached ScrollView, so VisualElement.SendEvent is a no-op
            // (no elementPanel) and NavigationSubmitEvent never reaches Button.OnNavigationSubmit. Invoke the
            // button's registered Clickable callback directly to exercise the production recovery handler.
            using NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled();
            submit.target = recovery;
            Invoke(owner: recovery.clickable, name: "Invoke", arguments: submit);

            Assert.AreEqual(expected: "other", actual: controller.ResolveChatEndpointId(roleId: roleId));
            Assert.AreEqual(expected: "", actual: controller.GetRoleProfileOverride(roleId: "*"));
            Assert.AreEqual(expected: "", actual: controller.GetRoleProfileOverride(roleId: BuiltInAgentRoleIds.Agent));
        }

        [UnityTest]
        public IEnumerator RoleSwitchAndHubReopen_PreserveDisplayRowsAndRecovery_WithoutSendingThemToTheModel()
        {
            const string guide = "FieldGuide";
            const string firstMessage = "Say hello.";
            const string secondMessage = "Continue after recovery.";
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            Task<CoreAiRoutingUiResult> ready = SaveOtherAsync(controller: controller, useForChat: true);
            yield return new WaitUntil(() => ready.IsCompleted);
            Assert.IsTrue(condition: ready.GetAwaiter().GetResult().Ok);
            _server.RejectModelsFor = new Uri(uriString: Address).Host;
            Task<CoreAiRoutingUiResult> failed = controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "transcript-failed-endpoint", BaseUrl = Address, Model = Model,
                DisplayName = "Dead " + string.Join(separator: " ", values: Enumerable.Repeat(element: "endpoint", count: 200)),
                Kind = LlmEndpointKind.HttpOpenAi
            }, sessionApiKey: DummyKey, rememberKey: true, useForChat: true);
            yield return new WaitUntil(() => failed.IsCompleted);
            failed.GetAwaiter().GetResult();
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Failed, actual: controller.GetEndpoints()
                .Single(predicate: endpoint => endpoint.Descriptor.EndpointId == "transcript-failed-endpoint").State);

            using FileAgentMemoryStore history = new();
            AgentMemoryPolicy memory = new();
            memory.ApplyRoleDefinition(definition: new RoleDefinition(id: guide));
            memory.SetPlayerChatRoleOffered(roleId: guide, offered: true);
            CoreAiChatService service = CreateChatService(registry: registry, controller: controller, history: history, memory: memory);
            const string chatAssets = "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat";
            HubChatPage chat = new(chatTemplate: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: chatAssets + ".uxml"),
                chatStyleSheet: AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: chatAssets + ".uss"))
                { DefaultRoleId = BuiltInAgentRoleIds.Agent };
            HubPageRegistry pages = new();
            pages.Register(pageId: chat.PageId, factory: () => chat);
            using HubContractRegressionTests.WindowHarness window = new(registry: pages);
            window.Host.position = new Rect(x: 0, y: 0, width: 420, height: 800);
            VisualElement bounds = window.Window.PopupBounds;
            bounds.style.width = 420;
            bounds.style.height = 800;
            window.Window.SetCollapsed(collapsed: false);
            CoreAiChatPanel panel = window.OpenEmbeddedChat(page: chat);
            yield return null;
            panel.ChatService = service;
            ScrollView scroll = bounds.Q<ScrollView>(name: "coreai-chat-scroll");
            // WHY: keep the recovery action below the fold even when the endpoint name is abbreviated in errors.
            scroll.style.maxHeight = 140;
            DropdownField role = bounds.Q<DropdownField>(className: "coreai-chat-agent-dropdown");
            Assert.AreEqual(expected: "transcript-failed-endpoint",
                actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
            int requestsBeforeFailure = _server.Requests.Count;
            GameLogFeature logFeatures = GameLogFilter.EnabledFeatures;
            GameLogFilter.EnabledFeatures = logFeatures & ~(GameLogFeature.Core | GameLogFeature.Llm);
            try
            {
                Task<string> rejected = panel.SubmitMessageFromExternalAsync(messageText: firstMessage);
                yield return new WaitUntil(() => rejected.IsCompleted);
                Assert.IsNull(anObject: rejected.GetAwaiter().GetResult());
            }
            finally
            {
                GameLogFilter.EnabledFeatures = logFeatures;
            }

            VisualElement[] original = scroll.contentContainer.Children().ToArray();
            string[] kinds = { "coreai-chat-line--session", "coreai-chat-line--greeting", "coreai-user-row", "coreai-chat-line--error" };
            Assert.AreEqual(expected: kinds.Length + 1, actual: original.Length);
            for (int index = 0; index < kinds.Length; index++)
                Assert.IsTrue(condition: original[index].ClassListContains(cls: kinds[index]), message: kinds[index]);
            StringAssert.Contains(expected: "New session", actual: original[0].Q<Label>(className: "coreai-chat-message").text);
            StringAssert.Contains(expected: "Hub chat (Agent)", actual: original[0].Q<Label>(className: "coreai-chat-message").text);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultWelcomeMessage, actual: original[1]
                .Q<Label>(className: "coreai-chat-message").text);
            Assert.AreEqual(expected: firstMessage, actual: original[2].Q<Label>(className: "coreai-chat-message").text);
            string failureText = original[3].Q<Label>(className: "coreai-chat-message").text;
            StringAssert.Contains(expected: "refused the request", actual: failureText);
            StringAssert.Contains(expected: Address, actual: failureText);
            StringAssert.Contains(expected: LlmErrorPresentation.ApiKeyRequiredMessage, actual: failureText);
            Assert.AreEqual(expected: requestsBeforeFailure, actual: _server.Requests.Count,
                message: "The rejected readiness route reports its failure without submitting a chat request.");
            Button recovery = (Button)original.Last();
            Assert.AreEqual(expected: "Use Other model", actual: recovery.text);

            double until = EditorApplication.timeSinceStartup + 2;
            while ((!AtLatest(scroll: scroll) || recovery.worldBound.yMax > scroll.contentViewport.worldBound.yMax + 2) &&
                   EditorApplication.timeSinceStartup < until)
                yield return null;
            Assert.Greater(arg1: scroll.verticalScroller.highValue, arg2: 0f);
            Assert.IsTrue(condition: AtLatest(scroll: scroll));
            Assert.LessOrEqual(arg1: recovery.worldBound.yMax, arg2: scroll.contentViewport.worldBound.yMax + 2);

            role.value = guide;
            Assert.IsFalse(condition: scroll.Contains(recovery));
            role.value = BuiltInAgentRoleIds.Agent;
            CollectionAssert.AreEqual(expected: original, actual: scroll.contentContainer.Children().ToArray());
            Assert.AreEqual(expected: "transcript-failed-endpoint",
                actual: controller.ResolveChatEndpointId(roleId: BuiltInAgentRoleIds.Agent));
            window.Window.SetCollapsed(collapsed: true);
            yield return null;
            window.Window.SetCollapsed(collapsed: false);
            yield return null;
            CollectionAssert.AreEqual(expected: original,
                actual: bounds.Q<ScrollView>(name: "coreai-chat-scroll").contentContainer.Children().ToArray());

            HubContractRegressionTests.Submit(control: recovery);
            _server.RecordMessages = true;
            Task<string> recovered = panel.SubmitMessageFromExternalAsync(messageText: secondMessage);
            yield return new WaitUntil(() => recovered.IsCompleted);
            Assert.AreEqual(expected: "Scripted answer", actual: recovered.GetAwaiter().GetResult());
            RecordedRequest sent = _server.Requests.Last(predicate: request => !request.IsProbe);
            Assert.AreEqual(expected: OtherAddress, actual: sent.Address);
            string[] userMessages = sent.Messages
                .Where(predicate: message => message["role"]?.Value<string>() == "user")
                .Select(selector: message => message["content"]?.ToString())
                // WHY: the request's tail context travels as a "System context update" user message by design.
                .Where(predicate: content => content?.StartsWith(value: "System context update",
                    comparisonType: StringComparison.Ordinal) != true).ToArray();
            Assert.AreEqual(expected: 2, actual: userMessages.Length, message: string.Join(separator: " || ",
                value: userMessages));
            Assert.AreEqual(expected: firstMessage, actual: userMessages[0]);
            StringAssert.Contains(expected: secondMessage, actual: userMessages[1]);
            string wire = sent.Messages.ToString(formatting: Newtonsoft.Json.Formatting.None);
            foreach (string displayOnly in new[] { "New session", CoreAiChatOptions.DefaultWelcomeMessage, failureText, recovery.text })
                StringAssert.DoesNotContain(expected: displayOnly, actual: wire);

            VisualElement[] withReply = scroll.contentContainer.Children().ToArray();
            Assert.IsTrue(condition: withReply.Last().ClassListContains(cls: "coreai-ai-row"));
            Assert.AreEqual(expected: "Scripted answer", actual: withReply.Last().Q<Label>(className: "coreai-chat-message").text);
            role.value = guide;
            role.value = BuiltInAgentRoleIds.Agent;
            CollectionAssert.AreEqual(expected: withReply, actual: scroll.contentContainer.Children().ToArray());

            Task<bool> flush = history.FlushAsync();
            yield return new WaitUntil(() => flush.IsCompleted);
            Assert.IsTrue(condition: flush.GetAwaiter().GetResult());
            using ChatHarness reloaded = new(owner: this, registry: registry, controller: controller);
            CollectionAssert.AreEqual(expected: new[] { firstMessage, secondMessage, "Scripted answer" }, actual: reloaded.Scroll
                .Query<Label>(className: "coreai-chat-message").ToList().Select(selector: label => label.text));
            Assert.IsNull(anObject: reloaded.Scroll.Q<Button>(className: "coreai-chat-endpoint-recovery"));
        }

        private static bool AtLatest(ScrollView scroll) =>
            scroll.verticalScroller.value >= scroll.verticalScroller.highValue - 2;

        private static void SendOutsidePointerDown(VisualElement target)
        {
            using PointerDownEvent evt = PointerDownEvent.GetPooled();
            evt.target = target;
            target.SendEvent(e: evt);
        }

        [TestCase(arg1: 401, arg2: true)]
        [TestCase(arg1: 403, arg2: false)]
        [TestCase(arg1: 403, arg2: true)]
        [TestCase(arg1: 0, arg2: false)]
        public async Task DeadAgentRoute_UsesAReadyDefault_OrBothChatsExplainTheFailureAndOfferRecovery(int status, bool keySent)
        {
            using LlmClientRegistry registry = NewRegistry();
            LlmEndpointRegistryUiController controller = Attach(registry: registry);
            await SaveOtherAsync(controller: controller, useForChat: true);
            _server.RejectModelsFor = status == 0 ? null : "new-model.example.test";
            _server.RejectModelsStatus = (HttpStatusCode)status;
            _server.FailNextModels = status == 0;
            HubSettingsPage page = NewSettingsPage(controller: controller);
            try
            {
                FillNewEndpoint(page: page, entry: "New");
                Field<TextField>(owner: page, name: "_endpointId").SetValueWithoutNotify(newValue: "dead-endpoint-fixture-id");
                Field<TextField>(owner: page, name: "_endpointName").SetValueWithoutNotify(newValue: status == 0 ? "Dead" : "Denied");
                if (!keySent) Field<TextField>(owner: page, name: "_endpointSessionKey").SetValueWithoutNotify(newValue: "");
                await SaveFormAsync(page: page);
            }
            finally
            {
                page.OnDestroyed();
            }

            LlmEndpointSnapshot dead = controller.GetEndpoints().Single(predicate: endpoint => endpoint.Descriptor.BaseUrl == Address);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Failed, actual: dead.State);
            using ChatHarness chat = new(owner: this, registry: registry, controller: controller);
            int requestsBeforeFailure = _server.Requests.Count;
            ChatAgentTurnResult overlay = await ExpectBothChatsToFailAsync(chat: chat);
            Assert.AreEqual(expected: requestsBeforeFailure, actual: _server.Requests.Count);
            StringAssert.Contains(expected: Address, actual: overlay.Message);
            Assert.AreEqual(expected: 2, actual: overlay.Message.Split(new[] { Address }, StringSplitOptions.None).Length);
            Assert.AreEqual(expected: 2, actual: overlay.Message.Split(new[] { "AI Settings" }, StringSplitOptions.None).Length);
            if (keySent || status is 401 or 403)
                StringAssert.Contains(expected: keySent ? "The key was sent." : "No key is set for this endpoint.",
                    actual: overlay.Message);
            else
                StringAssert.DoesNotContain(expected: "No key is set for this endpoint.", actual: overlay.Message);
            StringAssert.Contains(expected: status == 0 ? "'Dead'" : "'Denied'", actual: overlay.Message);
            StringAssert.Contains(expected: status == 0 ? "Nothing answered" : "refused the request", actual: overlay.Message);
            StringAssert.DoesNotContain(expected: DummyKey, actual: overlay.Message);
            StringAssert.DoesNotContain(expected: dead.Descriptor.EndpointId, actual: overlay.Message);
            if (status == 403 && keySent)
            {
                StringAssert.Contains(expected: "Check that this key may use this model, or pick another model or endpoint",
                    actual: overlay.Message);
                StringAssert.DoesNotContain(expected: "paste the key", actual: overlay.Message);
            }
            StringAssert.Contains(expected: overlay.Message, actual: chat.Text);
            Assert.IsNotNull(anObject: chat.Scroll.Query<Button>().ToList().Find(match: button => button.text == "Use Other model"));

            registry.AssignRoleProfile(rolePattern: "*", profileId: "other");
            await AssertBothChatsAsync(registry: registry, controller: controller, expectedAddress: OtherAddress);
        }

        [TestCase(arg: HttpStatusCode.Unauthorized)]
        [TestCase(arg: HttpStatusCode.Forbidden)]
        public async Task HttpFailureAndPersistedConversationArePresentedByBothChatPaths(HttpStatusCode status)
        {
            using (LlmClientRegistry registry = NewRegistry())
            {
                LlmEndpointRegistryUiController controller = Attach(registry: registry);
                await SaveOtherAsync(controller: controller, useForChat: true);
                using ChatHarness first = new(owner: this, registry: registry, controller: controller);
                Assert.AreEqual(expected: "Scripted answer", actual: await first.Panel.SubmitMessageFromExternalAsync(
                    messageText: "Remember this conversation"));
                Assert.IsTrue(condition: await first.History.FlushAsync());
            }

            CoreAiDeviceKeys.ResetSession();
            using LlmClientRegistry restarted = NewRegistry();
            using ChatHarness chat = new(owner: this, registry: restarted, controller: Attach(registry: restarted),
                hubRole: "Programmer", overlayRole: "RetiredRole");
            StringAssert.Contains(expected: "Remember this conversation", actual: chat.Text);
            StringAssert.Contains(expected: "Using Agent", actual: chat.Text);
            StringAssert.StartsWith(expected: "The configured chat role 'RetiredRole' is no longer available. Using Agent.\n",
                actual: chat.Turns.ReadSessionText());
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: chat.Turns.ActiveRoleId);
            Assert.AreEqual(expected: "In-world chat (Agent). Earlier conversation restored: 2 messages.",
                actual: chat.Turns.ReadSessionText());

            _server.RejectChatStatus = status;
            ChatAgentTurnResult overlay = await ExpectBothChatsToFailAsync(chat: chat);
            StringAssert.Contains(expected: status == HttpStatusCode.Forbidden ? "Access to this model was denied" :
                "Incorrect API key provided", actual: overlay.Message);
            StringAssert.Contains(expected: status == HttpStatusCode.Forbidden
                ? "Check that this key may use this model, or pick another model or endpoint"
                : "paste the key and press Save", actual: overlay.Message);
            StringAssert.Contains(expected: "The key was sent.", actual: overlay.Message);
            if (status == HttpStatusCode.Forbidden) StringAssert.DoesNotContain(expected: "paste the key", actual: overlay.Message);
            StringAssert.Contains(expected: overlay.Message, actual: chat.Text);
            StringAssert.DoesNotContain(expected: DummyKey, actual: chat.Text);
        }

        private static async Task<ChatAgentTurnResult> ExpectBothChatsToFailAsync(ChatHarness chat)
        {
            GameLogFeature previous = GameLogFilter.EnabledFeatures;
            GameLogFilter.EnabledFeatures = previous & ~(GameLogFeature.Core | GameLogFeature.Llm);
            try
            {
                Assert.IsNull(anObject: await chat.Panel.SubmitMessageFromExternalAsync(messageText: "Hub request"));
                ChatAgentTurnResult result = await chat.SendOverlayAsync(text: "World request");
                Assert.AreEqual(expected: ChatAgentTurnOutcome.Failed, actual: result.Outcome);
                return result;
            }
            finally
            {
                GameLogFilter.EnabledFeatures = previous;
            }
        }

        private async Task AssertBothChatsAsync(LlmClientRegistry registry, LlmEndpointRegistryUiController controller,
            string expectedAddress)
        {
            int start = _server.Requests.Count;
            using ChatHarness chat = new(owner: this, registry: registry, controller: controller);
            Assert.AreEqual(expected: "Scripted answer", actual: await chat.Panel.SubmitMessageFromExternalAsync(
                messageText: "Hub request"));
            ChatAgentTurnResult world = await chat.SendOverlayAsync(text: "World request");
            Assert.AreEqual(expected: ChatAgentTurnOutcome.Completed, actual: world.Outcome, message: world.Message);
            Assert.IsTrue(condition: world.AnyText);
            RecordedRequest[] turns = _server.Requests.Skip(count: start).Where(predicate: request => !request.IsProbe).ToArray();
            Assert.AreEqual(expected: 2, actual: turns.Length);
            foreach (RecordedRequest turn in turns)
            {
                Assert.AreEqual(expected: expectedAddress, actual: turn.Address);
                Assert.AreEqual(expected: Model, actual: turn.Model);
                Assert.IsTrue(condition: turn.HasAuthorization);
                Assert.AreEqual(expected: Hash(text: DummyKey), actual: turn.AuthorizationHash);
            }
        }

        private LlmClientRegistry NewRegistry(ILlmEndpointRegistryStore store = null,
            ILlmEndpointSecretProvider secrets = null, ILlmEndpointClientFactory factory = null)
        {
            return new LlmClientRegistry(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                persistenceStore: store ?? new FileLlmEndpointRegistryStore(), secretProvider: secrets,
                endpointClientFactory: factory ?? NewFactory());
        }

        private LlmEndpointClientFactory NewFactory() => new(settings: _settings,
            logger: GameLoggerUnscopedFallback.Instance, memoryStore: null,
            readinessProbe: new HttpClientOpenAiReadinessProbe(client: _http), toolChannelProbe: _tools);

        private static LlmEndpointRegistryUiController Attach(LlmClientRegistry registry)
        {
            LlmEndpointRegistryUiController controller = new(registry: registry);
            CoreAiRoutingUi.Controller = controller;
            return controller;
        }

        private HubSettingsPage NewSettingsPage(ICoreAiRoutingUiController controller)
        {
            HubSettingsPage page = new(settings: _settings, routingController: controller);
            page.CreatePageContent();
            return page;
        }

        private void FillNewEndpoint(HubSettingsPage page, string entry)
        {
            if (entry == "New") Invoke(owner: page, name: "BeginNewEndpoint");
            if (entry == "Template")
            {
                page.ProviderTemplates = new LlmProviderTemplateCatalog(templates: new[]
                {
                    new LlmProviderTemplate(id: "scripted", displayName: "Scripted template", baseUrl: Address)
                });
                Invoke(owner: page, name: "BeginProviderEndpoint", "Scripted template");
            }
            Field<TextField>(owner: page, name: "_endpointBaseUrl").value = Address;
            Field<TextField>(owner: page, name: "_endpointModel").value = Model;
            Field<TextField>(owner: page, name: "_endpointSessionKey").value = DummyKey;
            string name = entry == "Template" ? "Scripted template" :
                LlmEndpointDescriptor.DeriveDisplayName(baseUrl: Address, model: Model);
            _deviceRows.Add(item: LlmEndpointDescriptor.DeriveEndpointSlug(displayName: name));
        }

        private static Task SaveFormAsync(HubSettingsPage page)
        {
            return (Task)Invoke(owner: page, name: "SaveEndpointCoreAsync");
        }

        private Task<CoreAiRoutingUiResult> SaveOtherAsync(LlmEndpointRegistryUiController controller, bool useForChat,
            string key = DummyKey)
        {
            _deviceRows.Add(item: "other");
            return controller.SavePlayerEndpointAsync(endpoint: new LlmEndpointDescriptor
            {
                EndpointId = "other", DisplayName = "Other model", BaseUrl = OtherAddress, Model = Model, Active = true,
                Kind = LlmEndpointKind.HttpOpenAi,
                // WHY: the scripted model is text-only. Auto image-input discovery would spend a synthetic
                // chat request on every restore, including the failed older default in the credential tests.
                VisionOverride = false
            }, sessionApiKey: key, rememberKey: true, useForChat: useForChat);
        }

        private static T Field<T>(object owner, string name)
        {
            return (T)owner.GetType().GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: owner);
        }

        private static object Invoke(object owner, string name, params object[] arguments)
        {
            return owner.GetType().GetMethod(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: owner, parameters: arguments);
        }

        private static string Hash(string text)
        {
            using SHA256 hash = SHA256.Create();
            return Convert.ToBase64String(inArray: hash.ComputeHash(buffer: Encoding.UTF8.GetBytes(s: text ?? "")));
        }

        private sealed class ChatHarness : IDisposable
        {
            private readonly HubChatPage _page;
            private readonly VisualTreeAsset _template;
            public readonly FileAgentMemoryStore History;
            public readonly CoreAiChatPanel Panel;
            private readonly CoreAiChatServiceTurnSender _sender;
            public readonly ChatAgentTurns Turns;
            public readonly ScrollView Scroll = new();
            public string Text => string.Join(separator: "\n", values: Scroll.Query<Label>().ToList().Select(selector: label => label.text));

            public ChatHarness(HubModelSetupFlowEditModeTests owner, LlmClientRegistry registry,
                LlmEndpointRegistryUiController controller, string hubRole = BuiltInAgentRoleIds.Agent,
                string overlayRole = BuiltInAgentRoleIds.Agent, bool offerCustomRole = false)
            {
                History = new FileAgentMemoryStore();
                AgentMemoryPolicy memory = new();
                if (hubRole == "CustomRole" || offerCustomRole)
                {
                    memory.ConfigureChatHistory(roleId: "CustomRole", enabled: true, tokens: 1024, persist: true);
                    memory.SetPlayerChatRoleOffered(roleId: "CustomRole", offered: true);
                }
                IActorIdentityProvider identity = CoreServicesInstaller.DefaultLocalHostIdentityProvider;
                CoreAiChatService service = owner.CreateChatService(registry: registry, controller: controller, history: History,
                    memory: memory);

                _template = ScriptableObject.CreateInstance<VisualTreeAsset>();
                _page = new HubChatPage(chatTemplate: _template) { DefaultRoleId = hubRole };
                _page.CreatePageContent();
                Panel = Field<CoreAiChatPanel>(owner: _page, name: "_panel");
                Panel.SetRuntimeOptions(options: new CoreAiChatOptions { RoleId = hubRole, EnableStreaming = true });
                Panel.ChatService = service;
                typeof(CoreAiChatPanel).GetField(name: "_lifecycleActive", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(obj: Panel, value: true);
                typeof(CoreAiChatPanel).GetField(name: "MessageScroll", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(obj: Panel, value: Scroll);
                Invoke(owner: Panel, name: "HydrateStartupMessagesFromStore");
                _sender = new CoreAiChatServiceTurnSender(service: service, identity: identity, enableCameraTool: false);
                Turns = new ChatAgentTurns(sender: _sender, agents: new ChatAgentSelector(initialRoleId: overlayRole,
                        availableRoles: memory.GetPlayerChatRoles) { RoleStore = registry },
                    options: new ChatOverlayOptions { EnableStreaming = true });
            }

            public async Task<ChatAgentTurnResult> SendOverlayAsync(string text)
            {
                ChatAgentTurn turn = Turns.Start(text: text);
                if (turn.Result != null) return turn.Result;
                TaskCompletionSource<ChatAgentTurnResult> completion = new();
                turn.Ended += result => completion.TrySetResult(result: result);
                return await completion.Task;
            }

            public void Dispose()
            {
                Turns.Dispose();
                _sender.Dispose();
                _page.OnDestroyed();
                UnityEngine.Object.DestroyImmediate(obj: _template);
                History.Dispose();
            }
        }

        private CoreAiChatService CreateChatService(LlmClientRegistry registry, LlmEndpointRegistryUiController controller,
            FileAgentMemoryStore history, AgentMemoryPolicy memory)
        {
            RoutingLlmClient routing = new(registry: registry);
            IActorIdentityProvider identity = CoreServicesInstaller.DefaultLocalHostIdentityProvider;
            AiPromptComposer prompts = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null, memoryPolicy: memory,
                settings: _settings);
            AiOrchestrator orchestrator = new(authority: new SoloAuthorityHost(), llm: routing,
                commandSink: new NoOpCommandSink(), telemetry: new CoreAI.Session.SessionTelemetryCollector(),
                promptComposer: prompts, memoryStore: history, memoryPolicy: memory,
                structuredPolicy: null, metrics: null, settings: _settings, actorIdentityProvider: identity);
            return new CoreAiChatService(orchestrator: orchestrator, memoryPolicy: memory, settings: _settings,
                memoryStore: history, llmClient: routing, actorIdentityProvider: identity) { RoutingController = controller };
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class RecordingDeviceStore : ICoreAiDeviceKeyStore
        {
            private readonly ICoreAiDeviceKeyStore _inner;
            private readonly List<string> _rows;
            public RecordingDeviceStore(ICoreAiDeviceKeyStore inner, List<string> rows)
            {
                _inner = inner;
                _rows = rows;
            }
            public bool Remember(string id) => _inner.Remember(id: id);
            public string Read(string id) => _inner.Read(id: id);
            public void Write(string id, string key, bool remember)
            {
                _rows.Add(item: id);
                _inner.Write(id: id, key: key, remember: remember);
            }
        }

        private sealed class ConnectionScript : ILlmConnectionHttp
        {
            public readonly List<RecordedRequest> Requests = new();
            public TaskCompletionSource<int> NextStatus;
            public string AdditionalModel;
            public async Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request, CancellationToken cancellationToken)
            {
                string path = new Uri(uriString: request.Url).AbsolutePath;
                JObject options = request.JsonBody == null ? new JObject() : JObject.Parse(json: request.JsonBody);
                bool native = request.Headers.TryGetValue(key: "x-api-key", value: out string nativeKey);
                string key = native ? nativeKey : request.ApiKey;
                Requests.Add(item: new RecordedRequest
                {
                    Path = path, Model = (string)options["model"], Options = options,
                    HasAuthorization = !string.IsNullOrEmpty(value: key),
                    HasNativeHeaders = native && request.Headers.ContainsKey(key: "anthropic-version") &&
                                       string.IsNullOrEmpty(value: request.ApiKey),
                    AuthorizationHash = Hash(text: key)
                });
                TaskCompletionSource<int> pending = NextStatus;
                NextStatus = null;
                int status = pending == null ? 200 : await pending.Task;
                string body = path.EndsWith(value: "/models", comparisonType: StringComparison.Ordinal)
                    ? ModelList()
                    : path.EndsWith(value: "/messages", comparisonType: StringComparison.Ordinal)
                        ? "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}"
                        : path.EndsWith(value: "/responses", comparisonType: StringComparison.Ordinal)
                        ? "{\"output\":[{\"type\":\"message\"}]}" : "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}";
                return new LlmConnectionHttpResponse { StatusCode = status, Body = body };
            }

            private string ModelList()
            {
                JArray models = new(new JObject { ["id"] = Model });
                if (!string.IsNullOrEmpty(value: AdditionalModel)) models.Add(item: new JObject { ["id"] = AdditionalModel });
                return new JObject { ["data"] = models }.ToString(formatting: Newtonsoft.Json.Formatting.None);
            }
        }

        private sealed class FailingFileStore : ILlmEndpointRegistryStore
        {
            private readonly FileLlmEndpointRegistryStore _inner = new();
            public bool FailWrites;
            public LlmEndpointRegistryState Load() => _inner.Load();
            public void Save(LlmEndpointRegistryState state)
            {
                if (FailWrites) throw new IOException(message: "Scripted file write failure.");
                _inner.Save(state: state);
            }
        }

        private sealed class HostSecretProvider : ILlmEndpointSecretProvider
        {
            public bool TryResolve(string secretReference, out string secret)
            {
                secret = secretReference == "FIXTURE_MANAGED" ? DummyKey : "";
                return secret.Length > 0;
            }
        }

        private sealed class HeldRestoreFactory : ILlmEndpointClientFactory
        {
            private readonly LlmEndpointClientFactory _inner;
            public readonly TaskCompletionSource<bool> DefaultBuilt = new();
            public readonly TaskCompletionSource<bool> FailPending = new();

            public HeldRestoreFactory(LlmEndpointClientFactory inner) { _inner = inner; }

            public Task<LlmEndpointClientActivation> ActivateAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
                CancellationToken cancellationToken) => _inner.ActivateAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                    cancellationToken: cancellationToken);

            public async Task<LlmEndpointClientActivation> RestoreAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
                CancellationToken cancellationToken)
            {
                if (descriptor.EndpointId == "pending")
                {
                    await FailPending.Task;
                    throw new InvalidOperationException(message: "Scripted startup failure.");
                }
                LlmEndpointClientActivation activation = await _inner.RestoreAsync(descriptor: descriptor,
                    sessionApiKey: sessionApiKey, cancellationToken: cancellationToken);
                DefaultBuilt.TrySetResult(result: true);
                return activation;
            }
        }

        private sealed class PlayerRegistryAdapter : ILlmEndpointRegistry, ILlmPlayerEndpointRegistry
        {
            private readonly LlmClientRegistry _inner;
            public int PlayerSaves { get; private set; }
            public PlayerRegistryAdapter(LlmClientRegistry inner) { _inner = inner; }
            public event Action Changed { add => _inner.Changed += value; remove => _inner.Changed -= value; }
            public Task<LlmEndpointSnapshot> SavePlayerEndpointAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
                bool rememberKey, bool useForChat, CancellationToken cancellationToken = default)
            {
                PlayerSaves++;
                return _inner.SavePlayerEndpointAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                    rememberKey: rememberKey, useForChat: useForChat, cancellationToken: cancellationToken);
            }
            public void SelectPlayerEndpoint(string endpointId) => _inner.SelectPlayerEndpoint(endpointId: endpointId);
            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints() => _inner.GetEndpoints();
            public IReadOnlyList<LlmRuntimeProfile> GetProfiles() => _inner.GetProfiles();
            public Task<LlmEndpointSnapshot> AddOrUpdateEndpointAsync(LlmEndpointDescriptor descriptor, string sessionApiKey = null,
                CancellationToken cancellationToken = default) => _inner.AddOrUpdateEndpointAsync(descriptor: descriptor,
                    sessionApiKey: sessionApiKey, cancellationToken: cancellationToken);
            public Task<LlmEndpointSnapshot> SetEndpointActiveAsync(string endpointId, bool active, bool keepWarm = false,
                CancellationToken cancellationToken = default) => _inner.SetEndpointActiveAsync(endpointId: endpointId,
                    active: active, keepWarm: keepWarm, cancellationToken: cancellationToken);
            public Task<bool> RemoveEndpointAsync(string endpointId, LlmEndpointRemovalMode mode = LlmEndpointRemovalMode.Drain,
                string replacementEndpointId = null, CancellationToken cancellationToken = default) =>
                _inner.RemoveEndpointAsync(endpointId: endpointId, mode: mode, replacementEndpointId: replacementEndpointId,
                    cancellationToken: cancellationToken);
            public void AddOrUpdateProfile(LlmRuntimeProfile profile) => _inner.AddOrUpdateProfile(profile: profile);
            public bool RemoveProfile(string profileId, string replacementProfileId = null) =>
                _inner.RemoveProfile(profileId: profileId, replacementProfileId: replacementProfileId);
            public void AssignRoleProfile(string rolePattern, string profileId, int sortOrder = 0) =>
                _inner.AssignRoleProfile(rolePattern: rolePattern, profileId: profileId, sortOrder: sortOrder);
            public bool ClearRoleProfile(string rolePattern) => _inner.ClearRoleProfile(rolePattern: rolePattern);
            public string GetRoleProfile(string roleId) => _inner.GetRoleProfile(roleId: roleId);
        }

        private sealed class ToolProbe : ILlmToolChannelProbe
        {
            public readonly List<LlmApiSurface> Calls = new();

            public Task<LlmToolChannelProbeResult> ProbeAsync(LlmToolChannelProbeRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls.Add(item: request.ApiSurface);
                return Task.FromResult(result: new LlmToolChannelProbeResult { Outcome = LlmToolChannelProbeOutcome.Rejected });
            }
        }

        private sealed class LocalDiscoveryTransport : ILlmConnectionHttp
        {
            public int Count { get; private set; }

            public Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
                CancellationToken cancellationToken)
            {
                Count++;
                Assert.AreEqual(expected: "GET", actual: request.Method);
                Assert.AreEqual(expected: 2, actual: request.TimeoutSeconds);
                Assert.IsEmpty(aString: request.ApiKey);
                bool reachable = request.Url.Contains(value: ":12000/");
                return Task.FromResult(result: new LlmConnectionHttpResponse
                {
                    StatusCode = reachable ? 200 : 0,
                    Body = reachable ? "{\"data\":[{\"id\":\"scripted-model\"}]}" : ""
                });
            }
        }

        private sealed class RecordedRequest
        {
            public string Address;
            public string Model;
            public string Path;
            public JObject Options;
            public bool IsProbe;
            public bool HasAuthorization;
            public bool HasNativeHeaders;
            public string AuthorizationHash;
            public JArray Messages;
        }

        private sealed class ScriptedServer : HttpMessageHandler
        {
            public readonly List<RecordedRequest> Requests = new();
            public TaskCompletionSource<bool> HoldNextProbe;
            public string RejectModelsFor;
            public HttpStatusCode RejectModelsStatus = HttpStatusCode.Unauthorized;
            public HttpStatusCode? RejectChatStatus;
            public string RejectChatMessage;
            public bool ModelsMissing;
            public bool FailNextModels;
            public bool RequireResponses;
            public bool RejectChatRoute;
            public bool RejectReasoningSummary;
            public string AdditionalModel;
            public bool RecordMessages;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                bool models = request.Method == HttpMethod.Get;
                JObject options = models ? new JObject() : JObject.Parse(json: await request.Content.ReadAsStringAsync());
                bool responses = request.RequestUri.AbsolutePath.EndsWith(value: "/responses", comparisonType: StringComparison.Ordinal);
                bool probe = models || (responses && (options["input"] as JValue)?.Value<string>() == "ok");
                bool native = request.Headers.TryGetValues(name: "x-api-key", values: out IEnumerable<string> keys);
                string key = native ? keys.Single() : request.Headers.Authorization?.Parameter;
                RecordedRequest recorded = new()
                {
                    Address = request.RequestUri.GetLeftPart(part: UriPartial.Authority) + "/v1",
                    IsProbe = probe, HasAuthorization = native || request.Headers.Contains(name: "Authorization"),
                    AuthorizationHash = Hash(text: key),
                    HasNativeHeaders = native && request.Headers.Contains(name: "anthropic-version") &&
                                       request.Headers.Authorization == null,
                    Model = options["model"]?.Value<string>() ?? "", Path = request.RequestUri.AbsolutePath,
                    Options = options,
                    Messages = RecordMessages ? options["messages"] as JArray : null
                };
                Requests.Add(item: recorded);
                options.Remove(propertyName: "messages");
                options.Remove(propertyName: "input");
                if (probe && HoldNextProbe != null && !HoldNextProbe.Task.IsCompleted) await HoldNextProbe.Task;
                if (models && FailNextModels)
                {
                    FailNextModels = false;
                    throw new HttpRequestException(message: "Scripted unreadable startup response.");
                }
                HttpStatusCode? rejection = probe
                    ? request.RequestUri.Host == RejectModelsFor ? RejectModelsStatus : (HttpStatusCode?)null
                    : RejectChatStatus;
                if (rejection.HasValue)
                    return Reply(status: rejection.Value, json: new JObject
                    {
                        ["error"] = new JObject { ["message"] = (!probe ? RejectChatMessage : null) ??
                            (rejection == HttpStatusCode.Forbidden ? "Access to this model was denied for key: " + key :
                                "Incorrect API key provided: " + key) }
                    }.ToString());
                if (models)
                    return ModelsMissing ? Reply(status: HttpStatusCode.NotFound, json: "{}") :
                        Reply(status: HttpStatusCode.OK, json: new JObject { ["data"] =
                            AdditionalModel == null ? new JArray(new JObject { ["id"] = Model }) :
                                new JArray(new JObject { ["id"] = Model }, new JObject { ["id"] = AdditionalModel })
                        }.ToString());
                if (!responses && RejectChatRoute) return Reply(status: HttpStatusCode.NotFound, json: "{}");
                if (!responses && RequireResponses)
                    return Reply(status: HttpStatusCode.BadRequest,
                        json: "{\"error\":{\"message\":\"Use /v1/responses for this model.\"}}");
                if (responses && RejectReasoningSummary && options["reasoning"]?["summary"] != null)
                    return Reply(status: HttpStatusCode.BadRequest,
                        json: "{\"error\":{\"param\":\"reasoning.summary\",\"message\":\"Reasoning summary is unavailable.\"}}");
                bool messages = request.RequestUri.AbsolutePath.EndsWith(value: "/messages", comparisonType: StringComparison.Ordinal);
                if (options["stream"]?.Value<bool>() == true)
                    return new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                    {
                        Content = new StringContent(content: HubModelSetupSseEditModeTests.StreamingReply(
                                responses: responses, messages: messages),
                            encoding: Encoding.UTF8, mediaType: "text/event-stream")
                    };

                string json = messages
                    ? "{\"id\":\"msg_fixture\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"scripted-model\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Scripted answer\"}]}"
                    : responses
                    ? "{\"id\":\"resp_dummy\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Scripted answer\"}]}]}"
                    : "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Scripted answer\"},\"finish_reason\":\"stop\"}]}";
                return Reply(status: HttpStatusCode.OK, json: json);
            }

            private static HttpResponseMessage Reply(HttpStatusCode status, string json)
            {
                return new HttpResponseMessage(statusCode: status)
                {
                    Content = new StringContent(content: json, encoding: Encoding.UTF8, mediaType: "application/json")
                };
            }
        }
    }
}
#endif
