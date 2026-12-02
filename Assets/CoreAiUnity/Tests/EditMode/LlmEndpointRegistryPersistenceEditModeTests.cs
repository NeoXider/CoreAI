using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    internal sealed class MemoryDeviceKeyStore : ICoreAiDeviceKeyStore
    {
        private readonly Dictionary<string, string> _keys = new();
        private readonly Dictionary<string, bool> _remember = new();

        public string Read(string id)
        {
            return _keys.TryGetValue(key: id, value: out string key) ? key : "";
        }

        public bool Remember(string id)
        {
            return !_remember.TryGetValue(key: id, value: out bool remember) || remember;
        }

        public void Write(string id, string key, bool remember)
        {
            _remember[key: id] = remember;
            if (remember && !string.IsNullOrEmpty(value: key)) _keys[key: id] = key;
            else _keys.Remove(key: id);
        }
    }

    public sealed class LlmEndpointRegistryPersistenceEditModeTests
    {
        private ICoreAiDeviceKeyStore _previousKeys;
        private ILlmUsageTotalsStore _previousUsage;

        private sealed class MemoryUsageStore : ILlmUsageTotalsStore
        {
            private string _json = "{}";

            public LlmUsageState Load()
            {
                return JsonConvert.DeserializeObject<LlmUsageState>(value: _json);
            }

            public void Save(LlmUsageState state)
            {
                _json = JsonConvert.SerializeObject(value: state);
            }
        }

        private sealed class MemoryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState State { get; set; } = new();
            public int Saves { get; private set; }

            public LlmEndpointRegistryState Load()
            {
                return State;
            }

            public void Save(LlmEndpointRegistryState state)
            {
                State = state;
                Saves++;
            }
        }

        private sealed class FakeFactory : ILlmEndpointClientFactory
        {
            public string LastSessionApiKey { get; private set; }
            public int Calls { get; private set; }
            public TaskCompletionSource<LlmEndpointClientActivation> Pending { get; set; }
            public TaskCompletionSource<bool> Activated { get; } = new();
            public Exception Failure { get; set; }
            public ILlmClient Client { get; set; } = new StubLlmClient();
            public LlmExecutionMode? ActivationMode { get; set; }
            public CancellationToken LastCancellationToken { get; private set; }
            public Func<Task> ReleaseOwnedHostAsync { get; set; }

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                Calls++;
                Activated.TrySetResult(result: true);
                LastSessionApiKey = sessionApiKey;
                LastCancellationToken = cancellationToken;
                if (Failure != null) return Task.FromException<LlmEndpointClientActivation>(exception: Failure);

                if (Pending != null) return Pending.Task;

                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = Client,
                    Mode = ActivationMode ?? (descriptor.Kind == LlmEndpointKind.Offline
                        ? LlmExecutionMode.Offline
                        : LlmExecutionMode.ClientOwnedApi),
                    ReleaseOwnedHostAsync = ReleaseOwnedHostAsync
                });
            }
        }

        private sealed class FakeSecretProvider : ILlmEndpointSecretProvider
        {
            public string Secret { get; set; }

            public bool TryResolve(string secretReference, out string secret)
            {
                secret = Secret ?? "";
                return !string.IsNullOrEmpty(value: secret);
            }
        }

        private sealed class SupersedeFactory : ILlmEndpointClientFactory
        {
            public TaskCompletionSource<LlmEndpointClientActivation> First { get; } = new();
            public TaskCompletionSource<LlmEndpointClientActivation> Second { get; } = new();
            public CancellationToken FirstToken { get; private set; }
            private int _calls;

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(location: ref _calls) == 1)
                {
                    FirstToken = cancellationToken;
                    return First.Task;
                }

                return Second.Task;
            }
        }

        private sealed class OutOfOrderStore : ILlmEndpointRegistryStore, IDisposable
        {
            private int _calls;

            public ManualResetEventSlim FirstEntered { get; } = new(initialState: false);
            public ManualResetEventSlim ReleaseFirst { get; } = new(initialState: false);
            public LlmEndpointRegistryState State { get; private set; } = new();
            public int Calls => Volatile.Read(location: ref _calls);

            public LlmEndpointRegistryState Load()
            {
                return new LlmEndpointRegistryState();
            }

            public void Save(LlmEndpointRegistryState state)
            {
                if (Interlocked.Increment(location: ref _calls) == 1)
                {
                    FirstEntered.Set();
                    ReleaseFirst.Wait(timeout: TimeSpan.FromSeconds(value: 5));
                }

                State = state;
            }

            public void Dispose()
            {
                FirstEntered.Dispose();
                ReleaseFirst.Dispose();
            }
        }

        private sealed class NamedClient : ILlmClient, ILlmThinkingController, ILlmApiKeyController
        {
            public bool SetApiKey(string key)
            {
                return true;
            }

            public LlmReasoningEffort Thinking { get; private set; }

            public bool SetThinking(LlmReasoningEffort effort)
            {
                Thinking = effort;
                return true;
            }

            private readonly string _content;

            public NamedClient(string content)
            {
                _content = content;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _content });
            }
        }

        private sealed class BlockingClient : ILlmClient
        {
            public TaskCompletionSource<LlmCompletionResult> Completion { get; } = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Completion.Task;
            }
        }

        private CoreAISettingsAsset _settings;

        [SetUp]
        public void SetUp()
        {
            _previousKeys = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new MemoryDeviceKeyStore();
            _previousUsage = CoreAiApiUsage.Store;
            CoreAiApiUsage.Store = new MemoryUsageStore();
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiDeviceKeys.Store = _previousKeys;
            CoreAiApiUsage.Store = _previousUsage;
            UnityEngine.Object.DestroyImmediate(obj: _settings);
        }

        [Test]
        public async Task Thinking_PendingReplacementRejectsMutationWithoutChangingPublishedState()
        {
            NamedClient originalClient = new(content: "original");
            FakeFactory factory = new() { Client = originalClient };
            MemoryStore store = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmEndpointDescriptor original = Descriptor(id: "cloud", url: "https://example.test/v1");
            original.ReasoningEffort = LlmReasoningEffort.None;
            await registry.AddOrUpdateEndpointAsync(descriptor: original);
            registry.SetEndpointThinking(endpointId: "cloud", effort: LlmReasoningEffort.None);
            LlmEndpointDescriptor replacement = FileLlmEndpointRegistryStore.CloneDescriptor(source: original);
            replacement.Model = "replacement";
            replacement.ReasoningEffort = LlmReasoningEffort.Low;
            factory.Pending = new TaskCompletionSource<LlmEndpointClientActivation>();
            Task<LlmEndpointSnapshot> update = registry.AddOrUpdateEndpointAsync(descriptor: replacement);
            int saves = store.Saves;
            int notifications = 0;
            registry.Changed += () => notifications++;
            NamedClient replacementClient = new(content: "replacement");
            replacementClient.SetThinking(effort: LlmReasoningEffort.Low);
            try
            {
                Assert.IsFalse(condition: update.IsCompleted);
                Assert.Throws<InvalidOperationException>(() =>
                    registry.SetEndpointThinking(endpointId: "cloud", effort: LlmReasoningEffort.High));
                Assert.Throws<InvalidOperationException>(() => registry.ForgetEndpointKey(endpointId: "cloud"));
                Assert.AreEqual(expected: LlmReasoningEffort.None, actual: originalClient.Thinking);
                Assert.AreEqual(expected: LlmReasoningEffort.None,
                    actual: store.State.Endpoints.Single().ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningEffort.None,
                    actual: registry.GetEndpoints().Single().Descriptor.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningEffort.Low,
                    actual: registry.GetPendingEndpoint(endpointId: "cloud").Descriptor.ReasoningEffort);
                Assert.AreEqual(expected: saves, actual: store.Saves);
                Assert.AreEqual(expected: 0, actual: notifications);
            }
            finally
            {
                factory.Pending.TrySetResult(result: new LlmEndpointClientActivation
                    { Client = replacementClient, Mode = LlmExecutionMode.ClientOwnedApi });
            }

            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: (await update).State);
            Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: store.State.Endpoints.Single().ReasoningEffort);
            registry.SetEndpointThinking(endpointId: "cloud", effort: LlmReasoningEffort.High);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: replacementClient.Thinking);
            registry.SetEndpointThinking(endpointId: "cloud", effort: LlmReasoningEffort.None);
            Assert.AreEqual(expected: LlmReasoningEffort.None, actual: replacementClient.Thinking);
            Assert.AreEqual(expected: 2, actual: factory.Calls,
                message: "Live Thinking changes must not reactivate the replacement.");
        }

        [Test]
        public async Task DescriptorPrices_DirectAddUpdateAndRestoreFeedUsageWithoutUi()
        {
            MemoryStore store = new();
            FakeFactory factory = new();
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.Active = false;
            LlmUsageCounters counts = new() { Input = 1000000, Output = 3000000 };
            CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 99, output: 99);
            using (LlmClientRegistry registry = BuildRegistry(store: store, factory: factory))
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
                Assert.IsNull(anObject: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts),
                    message: "Blank descriptor prices clear stale accounting prices.");
                descriptor.InputPricePerMillion = 2;
                descriptor.OutputPricePerMillion = 3;
                await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
                Assert.AreEqual(expected: 11d,
                    actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            }

            CoreAiApiUsage.Store = new MemoryUsageStore();
            using LlmClientRegistry restored = BuildRegistry(store: store, factory: factory);
            Assert.AreEqual(expected: 11d,
                actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            descriptor.InputPricePerMillion = null;
            descriptor.OutputPricePerMillion = null;
            await restored.AddOrUpdateEndpointAsync(descriptor: descriptor);
            Assert.IsNull(anObject: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            Assert.AreEqual(expected: 0, actual: factory.Calls,
                message: "Restoring prices on inactive endpoints must not activate them.");
        }

        [Test]
        public async Task EndpointPrices_RuntimeOffOnOffChangesCostWithoutReactivation()
        {
            FakeFactory factory = new();
            MemoryStore store = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmEndpointSnapshot initial =
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                    url: "https://example.test/v1"));
            CoreAiApiUsage.Record(endpoint: "cloud", model: "test", trace: "turn", input: 1000000, output: 3000000,
                reasoning: 100, cacheRead: 500, cacheWrite: 200);
            LlmUsageCounters counts = CoreAiApiUsage.Snapshot().Single().Total;
            Assert.IsNull(anObject: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            registry.SetEndpointPrices(endpointId: "cloud", inputPricePerMillion: 2, outputPricePerMillion: 3);
            Assert.AreEqual(expected: 11d,
                actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            Assert.AreEqual(expected: 2d, actual: store.State.Endpoints.Single().InputPricePerMillion);
            Assert.AreEqual(expected: 3d, actual: store.State.Endpoints.Single().OutputPricePerMillion);
            Assert.Throws<ArgumentException>(() =>
                registry.SetEndpointPrices(endpointId: "cloud", inputPricePerMillion: double.NaN,
                    outputPricePerMillion: 4));
            Assert.AreEqual(expected: 11d,
                actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            registry.SetEndpointPrices(endpointId: "cloud", inputPricePerMillion: null, outputPricePerMillion: null);
            Assert.IsNull(anObject: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            Assert.IsNull(anObject: store.State.Endpoints.Single().InputPricePerMillion);
            Assert.IsNull(anObject: store.State.Endpoints.Single().OutputPricePerMillion);
            Assert.AreEqual(expected: initial.Generation, actual: registry.GetEndpoints().Single().Generation);
            Assert.AreEqual(expected: 1, actual: factory.Calls,
                message: "Changing only prices must preserve the live client.");
            Assert.AreEqual(expected: 1000000, actual: CoreAiApiUsage.Snapshot().Single().Total.Input,
                message: "Price edits must not reset measured usage.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task DescriptorPrices_StagedReplacementPublishesOnlyAfterSuccessfulActivation(bool success)
        {
            FakeFactory factory = new();
            MemoryStore store = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmEndpointDescriptor original = Descriptor(id: "cloud", url: "https://example.test/v1");
            original.InputPricePerMillion = 1;
            original.OutputPricePerMillion = 2;
            await registry.AddOrUpdateEndpointAsync(descriptor: original);
            LlmEndpointDescriptor replacement = FileLlmEndpointRegistryStore.CloneDescriptor(source: original);
            replacement.Model = "replacement";
            replacement.InputPricePerMillion = 5;
            replacement.OutputPricePerMillion = 7;
            factory.Pending = new TaskCompletionSource<LlmEndpointClientActivation>();
            Task<LlmEndpointSnapshot> update = registry.AddOrUpdateEndpointAsync(descriptor: replacement);
            LlmUsageCounters counts = new() { Input = 1000000, Output = 3000000 };
            try
            {
                Assert.IsFalse(condition: update.IsCompleted);
                Assert.AreEqual(expected: 7d,
                    actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
                Assert.AreEqual(expected: 1d, actual: store.State.Endpoints.Single().InputPricePerMillion);
                Assert.Throws<InvalidOperationException>(() =>
                    registry.SetEndpointPrices(endpointId: "cloud", inputPricePerMillion: 20,
                        outputPricePerMillion: 30));
                Assert.AreEqual(expected: 7d,
                    actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            }
            finally
            {
                if (success)
                    factory.Pending.TrySetResult(result: new LlmEndpointClientActivation
                        { Client = new NamedClient(content: "replacement"), Mode = LlmExecutionMode.ClientOwnedApi });
                else
                    factory.Pending.TrySetException(
                        exception: new InvalidOperationException(message: "Rejected replacement"));
            }

            LlmEndpointSnapshot result = await update;
            Assert.AreEqual(expected: success ? LlmEndpointLifecycleState.Ready : LlmEndpointLifecycleState.Failed,
                actual: result.State);
            Assert.AreEqual(expected: success ? 26d : 7d,
                actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: counts));
            Assert.AreEqual(expected: success ? 5d : 1d, actual: store.State.Endpoints.Single().InputPricePerMillion);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task DeviceKey_ReloadRespectsRemember_AndEndpointJsonExcludesKey(bool remember)
        {
            MemoryStore store = new();
            LlmEndpointDescriptor descriptor = Descriptor(id: "remembered-cloud", url: "https://api.openai.com/v1");
            descriptor.Model = "gpt-6.1-terra";
            descriptor.ReasoningEffort = LlmReasoningEffort.High;
            descriptor.InputPricePerMillion = 1.25;
            descriptor.OutputPricePerMillion = 3.5;
            _settings.ConfigureClientOwnedApi(baseUrl: "https://global.test/v1", key: "", model: "global");
            using (LlmClientRegistry registry = BuildRegistry(store: store, factory: new FakeFactory()))
            {
                await registry.SavePlayerEndpointAsync(descriptor: descriptor, sessionApiKey: "synthetic-device-secret",
                    rememberKey: remember, useForChat: false);
            }

            StringAssert.DoesNotContain(expected: "synthetic-device-secret",
                actual: JsonConvert.SerializeObject(value: store.State));
            CoreAiDeviceKeys.ResetSession();
            FakeFactory restored = new() { Client = new NamedClient(content: "ok") };
            using LlmClientRegistry reloaded = BuildRegistry(store: store, factory: restored);
            string slot = CoreAiDeviceKeys.EndpointSlot(descriptor: store.State.Endpoints.Single());
            Assert.AreEqual(expected: remember ? "synthetic-device-secret" : "", actual: CoreAiDeviceKeys.Get(id: slot));
            Assert.AreEqual(expected: remember ? 1 : 0, actual: restored.Calls);
            if (remember) Assert.AreEqual(expected: "synthetic-device-secret", actual: restored.LastSessionApiKey);
            Assert.AreEqual(expected: LlmReasoningEffort.High,
                actual: reloaded.GetEndpoints()[index: 0].Descriptor.ReasoningEffort);
            Assert.AreEqual(expected: 1.25, actual: reloaded.GetEndpoints()[index: 0].Descriptor.InputPricePerMillion);
            await reloaded.SetEndpointActiveAsync(endpointId: descriptor.EndpointId, active: true);
            LlmEndpointRegistryUiController ui = new(registry: reloaded);
            CoreAiRoutingUiResult forgotten = ui.ForgetKey(endpointId: descriptor.EndpointId);
            Assert.IsTrue(condition: forgotten.Ok, message: forgotten.Message);
            Assert.IsEmpty(aString: reloaded.GetEndpointKey(endpointId: descriptor.EndpointId));
            CoreAiDeviceKeys.ResetSession();
            Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: descriptor.EndpointId));
        }

        [Test]
        public void RememberPreference_RuntimeOffOnOffControlsTheNextReload()
        {
            const string id = "runtime-remember-toggle";
            CoreAiDeviceKeys.Set(id: id, key: "synthetic-runtime-key", remember: false);
            Assert.AreEqual(expected: "synthetic-runtime-key", actual: CoreAiDeviceKeys.Get(id: id));
            CoreAiDeviceKeys.ResetSession();
            Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: id));
            CoreAiDeviceKeys.Set(id: id, key: "synthetic-runtime-key", remember: true);
            CoreAiDeviceKeys.ResetSession();
            Assert.AreEqual(expected: "synthetic-runtime-key", actual: CoreAiDeviceKeys.Get(id: id));
            CoreAiDeviceKeys.Set(id: id, key: CoreAiDeviceKeys.Get(id: id), remember: false);
            Assert.AreEqual(expected: "synthetic-runtime-key", actual: CoreAiDeviceKeys.Get(id: id));
            CoreAiDeviceKeys.ResetSession();
            Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: id));
            Assert.IsFalse(condition: CoreAiDeviceKeys.Remember(id: id));
        }

        [Test]
        public void RememberedEndpoint_ActivatesWhenUnrelatedLegacyBackendWaitsForKey()
        {
            _settings.ConfigureOffline();
            _settings.SetSessionPendingKeyBackend(backend: new LlmRememberedBackend
            {
                Mode = LlmExecutionMode.ClientOwnedApi, BaseUrl = "https://legacy.test/v1", Model = "old",
                NeedsKey = true
            });
            LlmEndpointDescriptor endpoint = Descriptor(id: "remembered", url: "https://api.openai.com/v1");
            endpoint.CredentialRevision = "fixture-revision";
            endpoint.PlayerKeyExpected = true;
            CoreAiDeviceKeys.SaveEndpoint(descriptor: endpoint, key: "synthetic-key", remember: true);
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState
                {
                    Endpoints = new[] { endpoint },
                    Profiles = new[]
                        { new LlmRuntimeProfile { ProfileId = "saved-chat", EndpointId = endpoint.EndpointId } },
                    RoleProfiles = new[] { new LlmPersistedRoleProfile { RolePattern = "*", ProfileId = "saved-chat" } }
                }
            };
            FakeFactory factory = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: "synthetic-key", actual: factory.LastSessionApiKey);
            Assert.AreEqual(expected: "saved-chat", actual: registry.GetRoleProfile(roleId: "*"));
        }

        [Test]
        public void DeviceKey_PlayerPrefsRoundTripAndForget()
        {
            ICoreAiDeviceKeyStore platformStore = _previousKeys;
            string id = "credential-regression-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                platformStore.Write(id: id, key: "synthetic-key", remember: true);
                Assert.AreEqual(expected: "synthetic-key", actual: platformStore.Read(id: id));
                platformStore.Write(id: id, key: "", remember: false);
                Assert.IsEmpty(aString: platformStore.Read(id: id));
                Assert.IsFalse(condition: platformStore.Remember(id: id));
            }
            finally
            {
                platformStore.Write(id: id, key: "", remember: true);
            }
        }

        [Test]
        public async Task FileRoundTrip_RestoresSelectedOpenAiEndpointAndModel_WithoutSessionKey()
        {
            string path = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-endpoints-" + Guid.NewGuid().ToString(format: "N") + ".json");
            try
            {
                FileLlmEndpointRegistryStore store = new(path: path);
                FakeFactory factory = new();
                NamedClient thinkingClient = new(content: "ok");
                factory.Client = thinkingClient;
                _settings.ConfigureClientOwnedApi(baseUrl: "https://example.test/v1", key: "", model: "global");
                using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
                LlmEndpointDescriptor endpoint = Descriptor(id: "cloud", url: "https://api.openai.com/v1");
                endpoint.DisplayName = "OpenAI";
                endpoint.Model = "gpt-6.1-terra";
                endpoint.ReasoningEffort = LlmReasoningEffort.High;
                endpoint.ReasoningDialect = LlmReasoningDialect.Auto;
                await registry.AddOrUpdateEndpointAsync(descriptor: endpoint, sessionApiKey: "test-session-secret");
                registry.AssignRoleProfile(rolePattern: "*", profileId: "cloud");
                registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.SmartChat, profileId: "cloud");
                registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.Agent, profileId: "cloud");
                int activations = factory.Calls;
                registry.SetEndpointThinking(endpointId: "cloud", effort: LlmReasoningEffort.Low);
                endpoint.ReasoningEffort = LlmReasoningEffort.Low;
                Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: thinkingClient.Thinking);
                Assert.AreEqual(expected: activations, actual: factory.Calls,
                    message: "Changing Thinking must not reactivate the endpoint.");

                string persisted = File.ReadAllText(path: path);
                StringAssert.DoesNotContain(expected: "test-session-secret", actual: persisted);
                StringAssert.DoesNotContain(expected: "ApiKey", actual: persisted);
                FakeFactory restoredFactory = new();
                using LlmClientRegistry restored =
                    BuildRegistry(store: new FileLlmEndpointRegistryStore(path: path), factory: restoredFactory);
                LlmEndpointDescriptor actual = restored.GetEndpoints().Single().Descriptor;
                Assert.AreEqual(expected: "OpenAI", actual: actual.DisplayName);
                Assert.AreEqual(expected: endpoint.Kind, actual: actual.Kind);
                Assert.AreEqual(expected: endpoint.BaseUrl, actual: actual.BaseUrl);
                Assert.AreEqual(expected: endpoint.Model, actual: actual.Model);
                Assert.AreEqual(expected: endpoint.ReasoningEffort, actual: actual.ReasoningEffort);
                Assert.AreEqual(expected: endpoint.ReasoningDialect, actual: actual.ReasoningDialect);
                Assert.IsTrue(condition: actual.Active);
                Assert.AreEqual(expected: "cloud",
                    actual: restored.GetRoleProfile(roleId: BuiltInAgentRoleIds.SmartChat));
                Assert.AreEqual(expected: "cloud",
                    actual: restored.GetRoleProfile(roleId: BuiltInAgentRoleIds.Agent));
                Assert.AreEqual(expected: 1, actual: restoredFactory.Calls,
                    message: "Reload must try the endpoint even without a saved key.");
                LlmCompletionResult failure = await restored.ResolveClientForRole(roleId: BuiltInAgentRoleIds.SmartChat)
                    .CompleteAsync(request: new LlmCompletionRequest());
                Assert.IsTrue(condition: failure.Ok);
                Assert.IsEmpty(aString: restoredFactory.LastSessionApiKey);
                await restored.AddOrUpdateEndpointAsync(descriptor: actual,
                    sessionApiKey: "replacement-session-secret");
                Assert.AreEqual(expected: "replacement-session-secret", actual: restoredFactory.LastSessionApiKey);
                StringAssert.DoesNotContain(expected: "replacement-session-secret",
                    actual: File.ReadAllText(path: path));
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        [Test]
        public async Task UiSave_FailedReplacementPreservesPreviousModelAndDoesNotClaimSaved()
        {
            FakeFactory factory = new();
            MemoryStore store = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmEndpointDescriptor original = Descriptor(id: "cloud", url: "https://example.test/v1");
            await registry.AddOrUpdateEndpointAsync(descriptor: original, sessionApiKey: "");
            factory.Failure = new InvalidOperationException(message: "Rejected model");
            LlmEndpointDescriptor edited = FileLlmEndpointRegistryStore.CloneDescriptor(source: original);
            edited.Model = "replacement";
            CoreAiRoutingUiResult result =
                await new LlmEndpointRegistryUiController(registry: registry).SaveEndpointAsync(endpoint: edited,
                    sessionApiKey: null);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.NotSaved, actual: result.SaveStatus);
            StringAssert.Contains(expected: "previous endpoint is still used", actual: result.Message);
            Assert.AreEqual(expected: original.Model, actual: store.State.Endpoints.Single().Model);
        }

        [Test]
        public async Task UiSave_WhenDurabilityFails_ReturnsAnExplicitUnsavedResult()
        {
            string path = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-endpoints-" + Guid.NewGuid().ToString(format: "N") + ".json");
            try
            {
                using LlmClientRegistry registry = BuildRegistry(
                    store: new FileLlmEndpointRegistryStore(path: path, () => false),
                    factory: new FakeFactory());
                LlmEndpointRegistryUiController controller = new(registry: registry);
                CoreAiRoutingUiResult result =
                    await controller.SaveEndpointAsync(
                        endpoint: Descriptor(id: "cloud", url: "https://example.test/v1"), sessionApiKey: "");
                Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.NotSaved, actual: result.SaveStatus);
                Assert.IsFalse(condition: result.Ok);
                StringAssert.Contains(expected: "could not be persisted", actual: result.Message);
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        [Test]
        public async Task Mutation_PersistsDescriptorsProfilesAndRoleAssignmentsWithoutSessionSecret()
        {
            MemoryStore store = new();
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.SecretReference = "player/openai";

            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: "sk-session-only");
            registry.AddOrUpdateProfile(profile: new LlmRuntimeProfile
            {
                ProfileId = "chat-fast",
                EndpointId = "cloud"
            });
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "chat-fast");

            string persisted = JsonConvert.SerializeObject(value: store.State);
            Assert.AreEqual(expected: "sk-session-only", actual: factory.LastSessionApiKey);
            Assert.That(actual: persisted, expression: Does.Contain(expected: "player/openai"));
            Assert.That(actual: persisted, expression: Does.Not.Contain(expected: "sk-session-only"));
            Assert.AreEqual(expected: "chat-fast", actual: store.State.RoleProfiles.Single().ProfileId);
            Assert.GreaterOrEqual(arg1: store.Saves, arg2: 3);
        }

        [Test]
        public void Constructor_RestoresDisabledConfigurationWithoutStartingEndpoint()
        {
            LlmEndpointDescriptor disabled = Descriptor(id: "local", url: "http://127.0.0.1:13333/v1");
            disabled.Active = false;
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState
                {
                    Endpoints = new[] { disabled },
                    Profiles = new[]
                    {
                        new LlmRuntimeProfile { ProfileId = "magic", EndpointId = "local" }
                    },
                    RoleProfiles = new[]
                    {
                        new LlmPersistedRoleProfile { RolePattern = "Magic", ProfileId = "magic" }
                    }
                }
            };
            FakeFactory factory = new();

            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);

            Assert.AreEqual(expected: "magic", actual: registry.GetRoleProfile(roleId: "Magic"));
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Inactive,
                actual: registry.GetEndpoints().Single().State);
            Assert.IsNull(anObject: factory.LastSessionApiKey);
        }

        [Test]
        public void Constructor_InOfflineMode_RestoresConfigurationWithoutAutoActivation()
        {
            // Regression: with LLMUnity + autostart persisted as Active, every scene load used to boot
            // a native llama.cpp host even when the settings said Offline — rapid Single-mode scene
            // cycling (the published-demo smoke) then crashed the editor mid-construction.
            _settings.ConfigureOffline();
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState
                {
                    Endpoints = new[] { Descriptor(id: "cloud", url: "https://example.test/v1") },
                    Profiles = new[]
                    {
                        new LlmRuntimeProfile { ProfileId = "chat", EndpointId = "cloud" }
                    },
                    RoleProfiles = new[]
                    {
                        new LlmPersistedRoleProfile { RolePattern = "SmartChat", ProfileId = "chat" }
                    }
                }
            };
            FakeFactory factory = new();

            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);

            Assert.AreEqual(expected: 0, actual: factory.Calls,
                message: "Offline mode must not auto-activate persisted endpoints.");
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Inactive,
                actual: registry.GetEndpoints().Single().State);
            Assert.AreEqual(expected: "chat", actual: registry.GetRoleProfile(roleId: "SmartChat"),
                message: "Configuration is still restored for display/explicit activation.");
        }

        [Test]
        public async Task Constructor_RestoresActiveEndpointAndAgentAssignmentReady()
        {
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState
                {
                    Endpoints = new[] { Descriptor(id: "cloud", url: "https://example.test/v1") },
                    Profiles = new[]
                    {
                        new LlmRuntimeProfile { ProfileId = "chat", EndpointId = "cloud" }
                    },
                    RoleProfiles = new[]
                    {
                        new LlmPersistedRoleProfile { RolePattern = "SmartChat", ProfileId = "chat" }
                    }
                }
            };
            FakeFactory factory = new() { Client = new NamedClient(content: "restored") };

            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            LlmCompletionResult result = await registry.ResolveClientForRole(roleId: "SmartChat")
                .CompleteAsync(request: new LlmCompletionRequest());

            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: "chat", actual: registry.GetRoleProfile(roleId: "SmartChat"));
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: registry.GetEndpoints().Single().State);
            Assert.AreEqual(expected: "restored", actual: result.Content);
        }

        [Test]
        public async Task RestoredActiveEndpoint_FirstRequestWaitsForSharedReadiness()
        {
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState
                {
                    Endpoints = new[] { Descriptor(id: "cloud", url: "https://example.test/v1") },
                    Profiles = new[]
                    {
                        new LlmRuntimeProfile { ProfileId = "chat", EndpointId = "cloud" }
                    },
                    RoleProfiles = new[]
                    {
                        new LlmPersistedRoleProfile { RolePattern = "SmartChat", ProfileId = "chat" }
                    }
                }
            };
            FakeFactory factory = new()
            {
                Pending = new TaskCompletionSource<LlmEndpointClientActivation>()
            };
            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);

            Task<LlmCompletionResult> first = registry.ResolveClientForRole(roleId: "SmartChat")
                .CompleteAsync(request: new LlmCompletionRequest());
            Task<LlmCompletionResult> second = registry.ResolveClientForRole(roleId: "SmartChat")
                .CompleteAsync(request: new LlmCompletionRequest());
            Assert.IsFalse(condition: first.IsCompleted);
            Assert.IsFalse(condition: second.IsCompleted);
            Assert.AreEqual(expected: 1, actual: factory.Calls);

            factory.Pending.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new NamedClient(content: "ready"),
                Mode = LlmExecutionMode.ClientOwnedApi
            });

            Assert.AreEqual(expected: "ready", actual: (await first).Content);
            Assert.AreEqual(expected: "ready", actual: (await second).Content);
        }

        [Test]
        public async Task InactiveAdd_DoesNotCallFactory()
        {
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cold", url: "https://example.test/v1");
            descriptor.Active = false;

            LlmEndpointSnapshot snapshot =
                await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: "session");

            Assert.AreEqual(expected: 0, actual: factory.Calls);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Inactive, actual: snapshot.State);
        }

        [Test]
        public async Task EditWithoutNewSessionKey_PreservesCurrentCredential()
        {
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.Active = false;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: "keep-me");

            descriptor.Active = true;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: null);

            Assert.AreEqual(expected: "keep-me", actual: factory.LastSessionApiKey);
        }

        [Test]
        public async Task ExplicitEmptySessionKey_ClearsCurrentCredential()
        {
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.Active = false;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: "clear-me");

            descriptor.Active = true;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor, sessionApiKey: "");

            Assert.AreEqual(expected: "", actual: factory.LastSessionApiKey);
        }

        [Test]
        public async Task ChangedSecretReference_ResolvesReplacementInsteadOfPreservingOldSecret()
        {
            FakeFactory factory = new();
            FakeSecretProvider secrets = new() { Secret = "first-secret" };
            LlmClientRegistry registry =
                BuildRegistry(store: new MemoryStore(), factory: factory, secretProvider: secrets);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.SecretReference = "FIRST_KEY";
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            secrets.Secret = "second-secret";
            descriptor.SecretReference = "SECOND_KEY";
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            Assert.AreEqual(expected: 2, actual: factory.Calls);
            Assert.AreEqual(expected: "second-secret", actual: factory.LastSessionApiKey);
        }

        [Test]
        public async Task Restore_ResolvesPersistedSecretReferenceBeforeActivation()
        {
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.SecretReference = "COREAI_TEST_KEY";
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState { Endpoints = new[] { descriptor } }
            };
            FakeFactory factory = new();

            LlmClientRegistry registry = BuildRegistry(
                store: store, factory: factory, secretProvider: new FakeSecretProvider { Secret = "resolved-secret" });
            await factory.Activated.Task;

            Assert.AreEqual(expected: "resolved-secret", actual: factory.LastSessionApiKey);
        }

        [Test]
        public async Task RemoveAssignedEndpoint_ClearsRoleAssignment()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");

            Assert.IsTrue(condition: await registry.RemoveEndpointAsync(endpointId: "cloud"));

            Assert.AreEqual(expected: "", actual: registry.GetRoleProfile(roleId: "Chat"));
            Assert.IsEmpty(collection: registry.GetProfiles());
        }

        [Test]
        public async Task RemoveEndpoint_RejectsUnknownReplacementWithoutMutation()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));

            KeyNotFoundException caught = null;
            try
            {
                await registry.RemoveEndpointAsync(endpointId: "cloud", replacementEndpointId: "missing");
            }
            catch (KeyNotFoundException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught, message: "An unknown replacement endpoint must be rejected.");
            Assert.AreEqual(expected: "cloud", actual: registry.GetEndpoints().Single().Descriptor.EndpointId);
        }

        [Test]
        public async Task ReadyFallback_ReportsEffectiveProfileContextAndMode()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "fallback") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor primary = Descriptor(id: "primary", url: "https://example.test/v1");
            primary.Active = false;
            primary.ContextWindowTokens = 1000;
            await registry.AddOrUpdateEndpointAsync(descriptor: primary);
            LlmEndpointDescriptor fallback = Descriptor(id: "fallback", url: "https://example.test/v1");
            fallback.Kind = LlmEndpointKind.Offline;
            fallback.ContextWindowTokens = 2048;
            await registry.AddOrUpdateEndpointAsync(descriptor: fallback);
            registry.AddOrUpdateProfile(profile: new LlmRuntimeProfile
            {
                ProfileId = "primary-profile",
                EndpointId = "primary",
                FallbackProfileIds = new[] { "fallback" }
            });
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "primary-profile");

            Assert.AreEqual(expected: "fallback", actual: registry.ResolveProfileIdForRole(roleId: "Chat"));
            Assert.AreEqual(expected: 2048, actual: registry.ResolveContextWindowForRole(roleId: "Chat"));
            Assert.AreEqual(expected: LlmExecutionMode.Offline,
                actual: registry.ResolveExecutionModeForRole(roleId: "Chat"));
            Assert.AreEqual(expected: "fallback", actual: (await registry.ResolveClientForRole(roleId: "Chat")
                .CompleteAsync(request: new LlmCompletionRequest())).Content);
        }

        [Test]
        public async Task Dispose_CancelsOwnedActivation()
        {
            FakeFactory factory = new()
            {
                Pending = new TaskCompletionSource<LlmEndpointClientActivation>()
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            _ = registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud", url: "https://example.test/v1"));

            registry.Dispose();

            Assert.IsTrue(condition: factory.LastCancellationToken.IsCancellationRequested);
        }

        [Test]
        public async Task Deactivate_ReleasesOnlyFactoryOwnedHostLease()
        {
            int releases = 0;
            FakeFactory factory = new()
            {
                ReleaseOwnedHostAsync = () =>
                {
                    releases++;
                    return Task.CompletedTask;
                }
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "owned",
                url: "https://example.test/v1"));

            await registry.SetEndpointActiveAsync(endpointId: "owned", active: false);

            Assert.AreEqual(expected: 1, actual: releases);
        }

        [Test]
        public async Task Dispose_ReleasesReadyOwnedHostLeaseOnce()
        {
            int releases = 0;
            FakeFactory factory = new()
            {
                ReleaseOwnedHostAsync = () =>
                {
                    releases++;
                    return Task.CompletedTask;
                }
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "owned",
                url: "https://example.test/v1"));

            registry.Dispose();
            registry.Dispose();

            Assert.AreEqual(expected: 1, actual: releases);
        }

        /// <summary>
        /// A drained removal must keep the owned host alive until the last tracked request finishes.
        /// <para>
        /// WHY <see cref="UnityTestAttribute"/>: the production drain loop paces itself with
        /// <c>UniTask.Delay</c>, whose continuations only run when the editor loop ticks. A plain
        /// <c>async Task</c> test awaits without ever giving the editor a frame, so the loop could not
        /// observe the request finishing and the test stalled until the runner killed it — the same trap
        /// <see cref="CoreAiChatServiceEditModeTests"/> documents for <c>CancelAfterSlim</c>.
        /// </para>
        /// </summary>
        [UnityTest]
        [Timeout(timeout: 30000)]
        public IEnumerator DrainRemoval_DefersOwnedHostReleaseUntilTrackedRequestCompletes()
        {
            int releases = 0;
            TaskCompletionSource<bool> released = new();
            BlockingClient client = new();
            FakeFactory factory = new()
            {
                Client = client,
                ReleaseOwnedHostAsync = () =>
                {
                    releases++;
                    released.TrySetResult(result: true);
                    return Task.CompletedTask;
                }
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            yield return WaitForTask(
                task: registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "owned",
                    url: "https://example.test/v1")),
                what: "endpoint registration");

            Task<LlmCompletionResult> request = registry
                .ResolveClientForRole(roleId: "Chat", explicitProfileId: "owned")
                .CompleteAsync(request: new LlmCompletionRequest());

            Task<bool> removal = registry.RemoveEndpointAsync(endpointId: "owned");
            yield return WaitForTask(task: removal, what: "drained endpoint removal");
            Assert.IsTrue(condition: removal.Result);
            Assert.AreEqual(expected: 0, actual: releases,
                message: "the owned host must survive while a request is still tracked");

            client.Completion.SetResult(result: new LlmCompletionResult { Ok = true });
            yield return WaitForTask(task: request, what: "the tracked request");
            yield return WaitForTask(task: released.Task, what: "the deferred owned-host release");

            Assert.AreEqual(expected: 1, actual: releases);
        }

        [Test]
        public async Task RestoredEndpoint_ActivationAwaitsFactoryAndBecomesReady()
        {
            LlmEndpointDescriptor descriptor = Descriptor(id: "restored", url: "https://example.test/v1");
            descriptor.Active = false;
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState { Endpoints = new[] { descriptor } }
            };
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);

            LlmEndpointSnapshot snapshot = await registry.SetEndpointActiveAsync(endpointId: "restored", active: true);

            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: snapshot.State);
        }

        [Test]
        public async Task ConcurrentActivation_IsCoalescedPerEndpoint()
        {
            FakeFactory factory = new()
            {
                Pending = new TaskCompletionSource<LlmEndpointClientActivation>()
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cold", url: "https://example.test/v1");
            descriptor.Active = false;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            Task<LlmEndpointSnapshot> first = registry.SetEndpointActiveAsync(endpointId: "cold", active: true);
            Task<LlmEndpointSnapshot> second = registry.SetEndpointActiveAsync(endpointId: "cold", active: true);
            Assert.AreNotSame(expected: first, actual: second);
            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.WaitingForHttp,
                actual: registry.GetEndpoints().Single().State);

            factory.Pending.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new StubLlmClient(),
                Mode = LlmExecutionMode.ClientOwnedApi
            });
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: (await first).State);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: (await second).State);
        }

        [Test]
        public async Task SharedActivation_CallerCancellationOnlyCancelsThatCallerWait()
        {
            FakeFactory factory = new()
            {
                Pending = new TaskCompletionSource<LlmEndpointClientActivation>()
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            using CancellationTokenSource cancelledCaller = new();

            Task<LlmEndpointSnapshot> first = registry.AddOrUpdateEndpointAsync(
                descriptor: Descriptor(id: "cloud", url: "https://example.test/v1"),
                cancellationToken: cancelledCaller.Token);
            Task<LlmEndpointSnapshot> second = registry.AddOrUpdateEndpointAsync(
                descriptor: Descriptor(id: "cloud", url: "https://example.test/v1"));
            cancelledCaller.Cancel();

            OperationCanceledException caught = null;
            try
            {
                await first;
            }
            catch (OperationCanceledException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught, message: "The canceled caller must observe cancellation.");
            Assert.IsFalse(condition: factory.LastCancellationToken.IsCancellationRequested);
            factory.Pending.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new StubLlmClient(),
                Mode = LlmExecutionMode.ClientOwnedApi
            });

            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: (await second).State);
            Assert.AreEqual(expected: 1, actual: factory.Calls);
        }

        [Test]
        public async Task ActivationMode_IsRetainedForRuntimeRoutingDiagnostics()
        {
            FakeFactory factory = new() { ActivationMode = LlmExecutionMode.ServerManagedApi };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "gateway",
                url: "https://example.test/v1"));

            Assert.AreEqual(
                expected: LlmExecutionMode.ServerManagedApi,
                actual: registry.ResolveExecutionModeForRole(roleId: "Chat", explicitProfileId: "gateway"));
        }

        [Test]
        public async Task ConcurrentPersistenceWrites_CannotFinishWithOlderSnapshot()
        {
            using OutOfOrderStore store = new();
            LlmClientRegistry registry = BuildRegistry(store: store, factory: new FakeFactory());
            LlmEndpointDescriptor first = Descriptor(id: "cloud", url: "https://example.test/v1");
            first.Active = false;
            first.DisplayName = "first";

            Task firstSave = Task.Run(async () => await registry.AddOrUpdateEndpointAsync(descriptor: first));
            Assert.IsTrue(condition: store.FirstEntered.Wait(timeout: TimeSpan.FromSeconds(value: 2)));
            LlmEndpointDescriptor second = Descriptor(id: "cloud", url: "https://example.test/v1");
            second.Active = false;
            second.DisplayName = "second";
            using ManualResetEventSlim secondStarted = new(initialState: false);
            Task secondSave = Task.Run(async () =>
            {
                secondStarted.Set();
                await registry.AddOrUpdateEndpointAsync(descriptor: second);
            });
            // WHY: prove the second worker is actually scheduled and running before the negative
            // check — otherwise a saturated worker pool lets the assertion pass vacuously even with
            // the persistence gate removed.
            Assert.IsTrue(condition: secondStarted.Wait(timeout: TimeSpan.FromSeconds(value: 2)),
                message: "The second save task must start.");
            bool concurrentSaveEntered = await WaitForConditionAsync(
                () => store.Calls > 1,
                timeout: TimeSpan.FromMilliseconds(value: 250));
            Assert.IsFalse(condition: concurrentSaveEntered,
                message: "The second save must wait for the first save to finish.");
            Assert.AreEqual(expected: 1, actual: store.Calls);

            store.ReleaseFirst.Set();
            await Task.WhenAll(firstSave, secondSave);

            Assert.AreEqual(expected: "second", actual: store.State.Endpoints.Single().DisplayName);
        }

        [Test]
        public async Task SupersedingStartup_CancelsOldGenerationAndPublishesOnlyLatest()
        {
            SupersedeFactory factory = new();
            LlmClientRegistry registry = new(
                logger: GameLoggerUnscopedFallback.Instance, settings: _settings, memoryStore: null,
                persistenceStore: new MemoryStore(), endpointClientFactory: factory);
            LlmEndpointDescriptor firstDescriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            firstDescriptor.Model = "first";
            Task<LlmEndpointSnapshot> first = registry.AddOrUpdateEndpointAsync(descriptor: firstDescriptor);
            LlmEndpointDescriptor secondDescriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            secondDescriptor.Model = "second";
            Task<LlmEndpointSnapshot> second = registry.AddOrUpdateEndpointAsync(descriptor: secondDescriptor);

            Assert.IsTrue(condition: factory.FirstToken.IsCancellationRequested);
            factory.Second.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new NamedClient(content: "second"),
                Mode = LlmExecutionMode.ClientOwnedApi
            });
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: (await second).State);
            factory.First.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new NamedClient(content: "first"),
                Mode = LlmExecutionMode.ClientOwnedApi
            });
            await first;

            Assert.AreEqual(expected: "second", actual: registry.GetEndpoints().Single().Descriptor.Model);
            Assert.AreEqual(expected: "second", actual: (await registry
                .ResolveClientForRole(roleId: "Any", explicitProfileId: "cloud")
                .CompleteAsync(request: new LlmCompletionRequest())).Content);
        }

        [Test]
        public async Task ReadinessFailure_TransitionsToFailed()
        {
            FakeFactory factory = new() { Failure = new InvalidOperationException(message: "not ready") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);

            LlmEndpointSnapshot snapshot = await registry.AddOrUpdateEndpointAsync(
                descriptor: Descriptor(id: "broken", url: "https://example.test/v1"));

            Assert.AreEqual(expected: LlmEndpointLifecycleState.Failed, actual: snapshot.State);
            Assert.That(actual: snapshot.Error, expression: Does.Contain(expected: "not ready"));
        }

        [Test]
        public async Task Snapshots_AreDefensiveCopies()
        {
            MemoryStore store = new();
            LlmClientRegistry registry = BuildRegistry(store: store, factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));

            LlmEndpointSnapshot snapshot = registry.GetEndpoints().Single();
            snapshot.Descriptor.Active = false;

            Assert.IsTrue(condition: registry.GetEndpoints().Single().Descriptor.Active);
        }

        [Test]
        public void FileStore_RoundTripsSchemaAndSecretReference()
        {
            string path = Path.Combine(path1: Path.GetTempPath(), path2: "coreai-routing-" + Guid.NewGuid() + ".json");
            try
            {
                FileLlmEndpointRegistryStore store = new(path: path);
                LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
                descriptor.SecretReference = "vault/openai";
                store.Save(state: new LlmEndpointRegistryState { Endpoints = new[] { descriptor } });

                string json = File.ReadAllText(path: path);
                LlmEndpointRegistryState loaded = store.Load();

                Assert.That(actual: json, expression: Does.Contain(expected: "\"SchemaVersion\": 1"));
                Assert.That(actual: json, expression: Does.Contain(expected: "vault/openai"));
                Assert.AreEqual(expected: "cloud", actual: loaded.Endpoints.Single().EndpointId);
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        private LlmClientRegistry BuildRegistry(
            ILlmEndpointRegistryStore store,
            FakeFactory factory,
            ILlmEndpointSecretProvider secretProvider = null)
        {
            return new LlmClientRegistry(
                logger: GameLoggerUnscopedFallback.Instance,
                settings: _settings,
                memoryStore: null,
                persistenceStore: store,
                endpointClientFactory: factory,
                secretProvider: secretProvider);
        }

        private static LlmEndpointDescriptor Descriptor(string id, string url)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = id,
                DisplayName = id,
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = url,
                Model = "test",
                Active = true,
                ContextWindowTokens = 4096
            };
        }

        /// <summary>
        /// Awaits <paramref name="task"/> by yielding editor frames, so UniTask timers keep running, and
        /// turns a stuck task into a named failure within <paramref name="timeoutSeconds"/> instead of a
        /// silent multi-minute stall. Faults are rethrown exactly as <c>await</c> would.
        /// </summary>
        private static IEnumerator WaitForTask(Task task, string what, float timeoutSeconds = 10f)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

            Assert.IsTrue(condition: task.IsCompleted, message: $"{what} did not complete within {timeoutSeconds}s.");
            task.GetAwaiter().GetResult();
        }

        private static async Task<bool> WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (!condition() && stopwatch.Elapsed < timeout) await Task.Yield();

            return condition();
        }
    }
}
