#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Llm.Gateway;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEditor;
using VContainer;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    public sealed class GatewayClientCompositionEditModeTests
    {
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            ServerManagedAuthorization.ClearProvider();
            ServerManagedAuthorization.ClearRequestHeaderProvider();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [Test]
        public void Installer_PreservesHostReplacement()
        {
            ProbeBinding binding = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<IUnityGatewayClientBinding>(instance: binding);
            builder.RegisterCoreAiGatewayClient(options: new GatewayClientOptions());
            using IObjectResolver container = builder.Build();
            Assert.That(actual: container.Resolve<IUnityGatewayClientBinding>(),
                expression: Is.SameAs(expected: binding));
        }

        [Test]
        public async Task PrimaryServerRoute_UsesScopedBinding_WithoutSecondLegacyRefresh()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://gateway.test/v1", model: "");
                ProbeBinding binding = new();
                LegacyRefresher legacy = new();
                ServerManagedAuthorization.SetRefresher(refresher: legacy);
                ILlmClient client = LlmPipelineInstaller.BuildHttpClient(settings: settings,
                    mode: LlmExecutionMode.ServerManagedApi, memoryStore: null, gatewayBinding: binding);
                LlmCompletionResult result = await client.CompleteAsync(
                    request: new LlmCompletionRequest { AgentRoleId = "role", UserPayload = "hello" });
                Assert.That(actual: binding.Creates, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: binding.Client.Calls, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: result.ErrorCode, expression: Is.EqualTo(expected: LlmErrorCode.AuthExpired));
                Assert.That(actual: legacy.Calls, expression: Is.Zero);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public async Task ManifestServerRoute_UsesSameBindingAndResolvedProfile()
        {
            OpenAiHttpLlmSettings http = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            try
            {
                http.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "https://gateway.test/v1",
                    apiKey: "", model: "",
                    executionMode: LlmExecutionMode.ServerManagedApi);
                ProbeBinding binding = new();
                using LlmClientRegistry registry = new(logger: new SilentLogger(),
                    settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: null,
                    endpointClientFactory: null, secretProvider: null, gatewayBinding: binding);
                registry.ApplyRouteTable(routeTable: new LlmRouteTable
                {
                    Profiles = new[]
                    {
                        new LlmRouteProfile { ProfileId = "gateway", Mode = LlmExecutionMode.ServerManagedApi }
                    },
                    Rules = new[] { new LlmRouteRule { ProfileId = "gateway", RolePattern = "*" } }
                }, profiles: new[]
                {
                    new LlmBackendProfileEntry
                    {
                        profileId = "gateway", executionMode = LlmExecutionMode.ServerManagedApi,
                        kind = LlmBackendKind.ServerManagedApi, httpSettings = http
                    }
                });
                await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: new LlmCompletionRequest
                    { AgentRoleId = "role", UserPayload = "hello" });
                Assert.That(actual: binding.Creates, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: binding.Profile, expression: Is.EqualTo(expected: "gateway"));
                Assert.That(actual: binding.Client.Calls, expression: Is.EqualTo(expected: 1));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: http);
            }
        }

        [Test]
        public async Task PrimaryRebuild_AfterSettingsChangeKeepsScopeBinding()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                ProbeBinding binding = new();
                SilentLogger logger = new();
                using LlmClientRegistry registry = new(logger: logger, settings: settings,
                    memoryStore: null, persistenceStore: null, endpointClientFactory: null, secretProvider: null,
                    gatewayBinding: binding);
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://first.test/v1", model: "");
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: logger, memoryStore: null, agentProvider: null, log: NullLog.Instance,
                    gatewayBinding: binding));
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://second.test/v1", model: "");
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: logger, memoryStore: null, agentProvider: null, log: NullLog.Instance,
                    gatewayBinding: binding));
                await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: new LlmCompletionRequest
                    { AgentRoleId = "role", UserPayload = "hello" });
                Assert.That(actual: binding.Endpoints,
                    expression: Is.EqualTo(expected: new[] { "https://first.test/v1", "https://second.test/v1" }));
                Assert.That(actual: binding.Creates, expression: Is.EqualTo(expected: 2));
                Assert.That(actual: binding.Client.Calls, expression: Is.EqualTo(expected: 1));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg: "rate_limited")]
        [TestCase(arg: "backend_unavailable")]
        [TestCase(arg: "unmapped_host_denial")]
        public async Task ValidGatewayDenial_CannotDispatchFallbackProvider(string reason)
        {
            using UnityGatewayClientBinding binding = new(
                options: new GatewayClientOptions { EnableClientPreflight = true },
                policy: new DenialPolicy(reason: reason));
            ILlmClient primary = new ServerManagedLlmClient(settings: new OpenAiHttpOptions
                    { ApiBaseUrl = "https://gateway.test/v1" }, coreSettings: new CoreAISettingsOptions(),
                logger: new SilentLogger(), memoryStore: null, gatewayBinding: binding);
            ProbeClient secondary = new();
            ILlmClient fallback =
                new FallbackLlmClientDecorator(primary: primary, secondary: secondary, logger: NullLog.Instance);
            LlmCompletionResult result = await fallback.CompleteAsync(request: new LlmCompletionRequest
                { AgentRoleId = "role", UserPayload = "hello" });
            Assert.That(actual: result.ErrorCode,
                expression: Is.EqualTo(expected: LlmErrorCode.PermanentProviderError));
            Assert.That(actual: (string)JObject.Parse(json: result.ProviderErrorBody)[propertyName: "reason_code"],
                expression: Is.EqualTo(expected: reason));
            Assert.That(actual: secondary.Calls, expression: Is.Zero);
        }

        [Test]
        public async Task ScopedBindingDisposal_CancelsPendingPreflightBeforeHttp()
        {
            PendingPolicy policy = new();
            ContainerBuilder builder = new();
            builder.RegisterCoreAiGatewayClient(options: new GatewayClientOptions
                { EnableClientPreflight = true }, policy: policy);
            IObjectResolver scope = builder.Build();
            IUnityGatewayClientBinding binding = scope.Resolve<IUnityGatewayClientBinding>();
            ILlmClient client = binding.CreateClient(settings: new OpenAiHttpOptions
                    { ApiBaseUrl = "https://gateway.test/v1" }, coreSettings: new CoreAISettingsOptions(),
                logger: new SilentLogger(), memoryStore: null);
            Task<LlmCompletionResult> operation = client.CompleteAsync(request: new LlmCompletionRequest
                { AgentRoleId = "role", UserPayload = "hello" });
            await policy.Entered.Task;
            scope.Dispose();
            Assert.CatchAsync<OperationCanceledException>(async () => await operation);
            Assert.That(actual: policy.Token.IsCancellationRequested, expression: Is.True);
            Assert.Throws<ObjectDisposedException>(() => binding.CreateClient(settings: new OpenAiHttpOptions(),
                coreSettings: new CoreAISettingsOptions(), logger: new SilentLogger(), memoryStore: null));
        }


        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task PrimaryReplacement_RetiresOwnedLeafAcrossOptionalFallback(bool enableFallback)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            using OwnedLeafBinding binding = new();
            try
            {
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://first.test/v1", model: "");
                settings.ConfigureFallbackBackend(enabled: enableFallback,
                    secondaryBaseUrl: "https://unused-secondary.test/v1", secondaryModel: "unused");
                using LlmClientRegistry registry = new(logger: new SilentLogger(), settings: settings,
                    memoryStore: null, persistenceStore: null, endpointClientFactory: null, secretProvider: null,
                    gatewayBinding: binding);
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: new SilentLogger(), memoryStore: null, agentProvider: null,
                    log: NullLog.Instance, gatewayBinding: binding));
                ILlmClient stale = registry.ResolveClientForRole(roleId: "role");
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://second.test/v1", model: "");
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: new SilentLogger(), memoryStore: null, agentProvider: null,
                    log: NullLog.Instance, gatewayBinding: binding));
                Assert.That(actual: binding.Leaves[index: 0].Disposals, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: binding.Leaves[index: 1].Disposals, expression: Is.Zero);
                Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    await binding.Leaves[index: 0].Gateway
                        .GetResponseAsync(messages: new[]
                            { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "old") }));
                Assert.ThrowsAsync<LlmClientException>(async () => await stale.CompleteAsync(request: Request()));
                LlmCompletionResult result =
                    await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: Request());
                Assert.That(actual: result.Ok, expression: Is.True);
                registry.Dispose();
                registry.Dispose();
                Assert.That(actual: binding.Leaves[index: 1].Disposals, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
                Assert.That(actual: binding.Auth.Disposals, expression: Is.Zero);
                Assert.That(actual: binding.Headers.Disposals, expression: Is.Zero);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task Retirement_CancelsAdmittedOwnedRequestWithoutSendingSecondary(bool streaming)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            using OwnedLeafBinding binding = new();
            PendingPolicy pendingPolicy = new();
            binding.Policy = pendingPolicy;
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));
            Task pending = null;
            try
            {
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://first.test/v1", model: "");
                settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "https://unused-secondary.test/v1",
                    secondaryModel: "unused");
                using LlmClientRegistry registry = new(logger: new SilentLogger(), settings: settings,
                    memoryStore: null, persistenceStore: null, endpointClientFactory: null, secretProvider: null,
                    gatewayBinding: binding);
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: new SilentLogger(), memoryStore: null, agentProvider: null,
                    log: NullLog.Instance, gatewayBinding: binding));
                ILlmClient stale = registry.ResolveClientForRole(roleId: "role");
                pending = InvokeSource(client: stale, streaming: streaming, token: guard.Token);
                await pendingPolicy.Entered.Task;
                binding.Policy = null;
                registry.SetLegacyFallback(legacy: LlmPipelineInstaller.BuildRoutedPrimaryClient(
                    settings: settings, logger: new SilentLogger(), memoryStore: null, agentProvider: null,
                    log: NullLog.Instance, gatewayBinding: binding));
                Assert.That(actual: pendingPolicy.Token.IsCancellationRequested, expression: Is.True);
                Assert.That(actual: binding.Leaves[index: 0].Disposals, expression: Is.EqualTo(expected: 1));
                Assert.CatchAsync<OperationCanceledException>(async () => await pending);
                Assert.That(actual: guard.IsCancellationRequested, expression: Is.False);
                Assert.That(actual: binding.Wire.Sends, expression: Is.Zero);
                Assert.ThrowsAsync<LlmClientException>(async () => await stale.CompleteAsync(request: Request()));
                Assert.That(
                    actual: (await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: Request())).Ok,
                    expression: Is.True);
            }
            finally
            {
                guard.Cancel();
                if (pending != null)
                    try
                    {
                        await pending;
                    }
                    catch (OperationCanceledException)
                    {
                    }

                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public async Task ManifestReplacementDisableAndScopeDisposal_RetireEachOwnedLeafOnce()
        {
            OpenAiHttpLlmSettings http = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            using OwnedLeafBinding binding = new();
            BorrowedClient borrowed = new();
            try
            {
                http.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "https://gateway.test/v1",
                    apiKey: "", model: "",
                    executionMode: LlmExecutionMode.ServerManagedApi);
                using LlmClientRegistry registry = new(logger: new SilentLogger(),
                    settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: null,
                    endpointClientFactory: null, secretProvider: null, gatewayBinding: binding);
                registry.SetLegacyFallback(legacy: borrowed);
                LlmRouteTable routes = Routes();
                LlmBackendProfileEntry[] profiles = Profiles(settings: http);
                registry.ApplyRouteTable(routeTable: routes, profiles: profiles);
                ILlmClient old = registry.ResolveClientForRole(roleId: "role");
                registry.ApplyRouteTable(routeTable: routes, profiles: profiles);
                Assert.That(actual: binding.Leaves[index: 0].Disposals, expression: Is.EqualTo(expected: 1));
                Assert.ThrowsAsync<LlmClientException>(async () => await old.CompleteAsync(request: Request()));
                registry.ApplyRouteTable(routeTable: null, profiles: null, enableRouting: false);
                Assert.That(actual: binding.Leaves[index: 1].Disposals, expression: Is.EqualTo(expected: 1));
                Assert.That(
                    actual: (await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: Request()))
                    .Content,
                    expression: Is.EqualTo(expected: "borrowed"));
                registry.ApplyRouteTable(routeTable: routes, profiles: profiles);
                registry.Dispose();
                Assert.That(actual: binding.Leaves.Select(leaf => leaf.Disposals),
                    expression: Is.EqualTo(expected: new[] { 1, 1, 1 }));
                Assert.That(actual: borrowed.Disposals, expression: Is.Zero);
                Assert.That(actual: (await borrowed.CompleteAsync(request: Request())).Ok, expression: Is.True);
                Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: http);
            }
        }

        [TestCase(arg: "deactivate")]
        [TestCase(arg: "remove")]
        [TestCase(arg: "replace")]
        public async Task RuntimeEndpointRetirement_DisposesOnlyExplicitGatewayOwnership(string action)
        {
            using OwnedLeafBinding binding = new();
            using LlmClientRegistry registry = new(logger: new SilentLogger(),
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: null,
                endpointClientFactory: new OwnedEndpointFactory(binding: binding), secretProvider: null,
                gatewayBinding: binding);
            LlmEndpointDescriptor descriptor = new()
            {
                EndpointId = "gateway", DisplayName = "gateway", Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://gateway.test/v1", Model = "configured", Active = true
            };
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            ILlmClient stale = registry.ResolveClientForRole(roleId: "role", explicitProfileId: "gateway");
            if (action == "deactivate")
            {
                await registry.SetEndpointActiveAsync(endpointId: "gateway", active: false);
            }
            else if (action == "remove")
            {
                await registry.RemoveEndpointAsync(endpointId: "gateway");
            }
            else
            {
                descriptor.BaseUrl = "https://replacement.test/v1";
                await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            }

            Assert.That(actual: binding.Leaves[index: 0].Disposals, expression: Is.EqualTo(expected: 1));
            Assert.ThrowsAsync<LlmClientException>(async () => await stale.CompleteAsync(request: Request()));
            if (action == "replace")
                Assert.That(
                    actual: (await registry.ResolveClientForRole(roleId: "role", explicitProfileId: "gateway")
                        .CompleteAsync(request: Request())).Ok,
                    expression: Is.True);
            registry.Dispose();
            Assert.That(actual: binding.Leaves.All(leaf => leaf.Disposals == 1), expression: Is.True);
            Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
        }

        [Test]
        public async Task LegacyMeaiConstructorAndBorrowedRegistryClient_DoNotTransferOwnership()
        {
            using OwnedLeafBinding binding = new();
            GatewayChatClient gateway = GatewayClientFactory.Create(settings: new OpenAiHttpOptions
                { ApiBaseUrl = "https://gateway.test/v1" }, completionTransport: binding.Wire);
            using CountingOwnedChat borrowedChat = new(gateway: gateway);
            MeaiLlmClient legacy = new(innerClient: borrowedChat, logger: new SilentLogger(),
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true, memoryStore: null);
            BorrowedClient borrowedClient = new();
            using (LlmClientRegistry registry = new(logger: new SilentLogger(), settings: new CoreAISettingsOptions()))
            {
                registry.SetLegacyFallback(legacy: legacy);
                registry.SetLegacyFallback(legacy: borrowedClient);
            }

            legacy.Dispose();
            Assert.That(actual: borrowedChat.Disposals, expression: Is.Zero);
            Assert.That(actual: borrowedClient.Disposals, expression: Is.Zero);
            Assert.That(actual: (await borrowedClient.CompleteAsync(request: Request())).Ok, expression: Is.True);
            Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
        }

        private static LlmCompletionRequest Request()
        {
            return new LlmCompletionRequest
                { AgentRoleId = "role", UserPayload = "hello" };
        }

        private static async Task InvokeSource(ILlmClient client, bool streaming, CancellationToken token)
        {
            if (!streaming)
            {
                await client.CompleteAsync(request: Request(), cancellationToken: token);
                return;
            }

            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: Request(),
                               cancellationToken: token))
            {
            }
        }

        private static LlmRouteTable Routes()
        {
            return new LlmRouteTable
            {
                Profiles = new[]
                    { new LlmRouteProfile { ProfileId = "gateway", Mode = LlmExecutionMode.ServerManagedApi } },
                Rules = new[] { new LlmRouteRule { RolePattern = "*", ProfileId = "gateway" } }
            };
        }

        private static LlmBackendProfileEntry[] Profiles(OpenAiHttpLlmSettings settings)
        {
            return new[]
            {
                new LlmBackendProfileEntry
                {
                    profileId = "gateway", executionMode = LlmExecutionMode.ServerManagedApi,
                    kind = LlmBackendKind.ServerManagedApi, httpSettings = settings
                }
            };
        }


        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DeactivationOwnedCallback_CanQueryRegistryBeforeReturning(bool pendingReplacement)
        {
            using OwnedLeafBinding binding = new();
            ControlledEndpointFactory factory = new(binding: binding)
                { HoldCall = pendingReplacement ? 2 : int.MaxValue };
            using LlmClientRegistry registry = new(logger: new SilentLogger(),
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            await registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://first.test/v1"));
            ILlmClient stale = registry.ResolveClientForRole(roleId: "role", explicitProfileId: "gateway");
            Task<LlmEndpointSnapshot> pending = pendingReplacement
                ? registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://pending.test/v1"))
                : null;
            if (pendingReplacement) await factory.Entered.Task;
            bool queryCompletedBeforeReturn = false;
            Task query = null;
            binding.Leaves[index: 0].OnDispose = () =>
            {
                query = Task.Run(() => registry.GetEndpoints());
                queryCompletedBeforeReturn = query.Wait(timeout: TimeSpan.FromSeconds(value: 2));
            };
            await registry.SetEndpointActiveAsync(endpointId: "gateway", active: false);
            if (query != null) await query;
            Assert.That(actual: queryCompletedBeforeReturn, expression: Is.True,
                message: "Owned cleanup must execute after the mutation lock exits.");
            Assert.That(actual: binding.Leaves[index: 0].Disposals, expression: Is.EqualTo(expected: 1));
            Assert.ThrowsAsync<LlmClientException>(async () => await stale.CompleteAsync(request: Request()));
            if (pending != null)
            {
                factory.CompletePending(owned: true);
                await AwaitBounded(operation: pending);
                Assert.That(actual: factory.ProducedOwnedLeaf.Disposals, expression: Is.EqualTo(expected: 1));
            }

            await AwaitBounded(operation: registry.SetEndpointActiveAsync(endpointId: "gateway", active: true));
            Assert.That(
                actual: (await registry.ResolveClientForRole(roleId: "role", explicitProfileId: "gateway")
                    .CompleteAsync(request: Request())).Ok, expression: Is.True);
            Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
        }

        [Test]
        public async Task FailedPipelineResolution_RetiresUnpublishedPrimaryAndProfilesThenCanRetry()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OpenAiHttpLlmSettings http = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            LlmRoutingManifest manifest = ScriptableObject.CreateInstance<LlmRoutingManifest>();
            ILlmAsyncMarshaler previousMarshaler = MeaiOpenAiChatClient.DefaultAsyncMarshaler;
            using OwnedLeafBinding binding = new();
            InvalidOperationException original = new(message: "Initialization sentinel.");
            try
            {
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://gateway.test/v1", model: "");
                http.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "https://gateway.test/v1",
                    apiKey: "", model: "",
                    executionMode: LlmExecutionMode.ServerManagedApi);
                ConfigureTwoGatewayProfiles(manifest: manifest, http: http);
                binding.FailAtCreate = 3;
                binding.CreationFailure = original;
                binding.DisposalCallback = () => throw new InvalidOperationException(message: "Cleanup sentinel.");
                Exception failure = Assert.Catch<Exception>(() =>
                {
                    using IObjectResolver unexpected =
                        BuildPipelineContainer(settings: settings, manifest: manifest, binding: binding);
                });
                Assert.That(actual: ContainsException(failure: failure, expected: original), expression: Is.True,
                    message: "Cleanup must preserve the initialization cause.");
                Assert.That(actual: binding.Leaves.Count, expression: Is.EqualTo(expected: 2));
                Assert.That(actual: binding.Leaves.Select(leaf => leaf.Disposals),
                    expression: Is.EqualTo(expected: new[] { 1, 1 }));
                Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
                Assert.That(actual: binding.Auth.Disposals, expression: Is.Zero);
                Assert.That(actual: binding.Headers.Disposals, expression: Is.Zero);
                binding.FailAtCreate = 0;
                binding.DisposalCallback = null;
                using (IObjectResolver repaired =
                       BuildPipelineContainer(settings: settings, manifest: manifest, binding: binding))
                {
                    LlmClientRegistry registry = repaired.Resolve<LlmClientRegistry>();
                    Assert.That(
                        actual: (await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: Request()))
                        .Ok, expression: Is.True);
                    Assert.That(actual: binding.Leaves.Count, expression: Is.EqualTo(expected: 5));
                    Assert.That(actual: binding.Leaves.Skip(count: 2).All(leaf => leaf.Disposals == 0),
                        expression: Is.True);
                }

                Assert.That(actual: binding.Leaves.All(leaf => leaf.Disposals == 1), expression: Is.True);
            }
            finally
            {
                MeaiOpenAiChatClient.DefaultAsyncMarshaler = previousMarshaler;
                UnityEngine.Object.DestroyImmediate(obj: manifest);
                UnityEngine.Object.DestroyImmediate(obj: http);
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg1: "deactivate", arg2: true)]
        [TestCase(arg1: "remove", arg2: true)]
        [TestCase(arg1: "replace", arg2: true)]
        [TestCase(arg1: "deactivate", arg2: false)]
        [TestCase(arg1: "remove", arg2: false)]
        [TestCase(arg1: "replace", arg2: false)]
        public async Task LateActivationResult_ClosesUnpublishedOwnedLeafButKeepsBorrowedResult(string action,
            bool owned)
        {
            using OwnedLeafBinding binding = new();
            ControlledEndpointFactory factory = new(binding: binding) { HoldCall = 1 };
            using LlmClientRegistry registry = new(logger: new SilentLogger(),
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            Task<LlmEndpointSnapshot> initial =
                registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://first.test/v1"));
            await factory.Entered.Task;
            Task retirement = Task.CompletedTask;
            if (action == "deactivate")
                retirement = registry.SetEndpointActiveAsync(endpointId: "gateway", active: false);
            else if (action == "remove") await registry.RemoveEndpointAsync(endpointId: "gateway");
            else await registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://replacement.test/v1"));
            factory.CompletePending(owned: owned);
            await AwaitBounded(operation: initial);
            await AwaitBounded(operation: retirement);
            if (owned) Assert.That(actual: factory.ProducedOwnedLeaf.Disposals, expression: Is.EqualTo(expected: 1));
            else Assert.That(actual: factory.BorrowedResult.Disposals, expression: Is.Zero);
            if (action == "deactivate")
                await AwaitBounded(operation: registry.SetEndpointActiveAsync(endpointId: "gateway", active: true));
            else if (action == "remove")
                await registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://fresh.test/v1"));
            Assert.That(
                actual: (await registry.ResolveClientForRole(roleId: "role", explicitProfileId: "gateway")
                    .CompleteAsync(request: Request())).Ok, expression: Is.True);
            registry.Dispose();
            if (owned) Assert.That(actual: factory.ProducedOwnedLeaf.Disposals, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: factory.BorrowedResult.Disposals, expression: Is.Zero);
            Assert.That(actual: binding.Wire.Disposals, expression: Is.Zero);
        }

        [Test]
        public async Task LateOwnedActivation_PreservesAsynchronousHostReleaseCallback()
        {
            using OwnedLeafBinding binding = new();
            ControlledEndpointFactory factory = new(binding: binding) { HoldCall = 1 };
            TaskCompletionSource<bool> releaseEntered = new();
            TaskCompletionSource<bool> releaseFinish = new();
            int releases = 0;
            factory.PendingRelease = () =>
            {
                releases++;
                releaseEntered.TrySetResult(result: true);
                return releaseFinish.Task;
            };
            using LlmClientRegistry registry = new(logger: new SilentLogger(),
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            Task<LlmEndpointSnapshot> activation =
                registry.AddOrUpdateEndpointAsync(descriptor: Endpoint(url: "https://first.test/v1"));
            await factory.Entered.Task;
            Task retirement = registry.SetEndpointActiveAsync(endpointId: "gateway", active: false);
            factory.CompletePending(owned: true);
            await AwaitBounded(operation: activation);
            await AwaitBounded(operation: retirement);
            await AwaitBounded(operation: releaseEntered.Task);
            Assert.That(actual: factory.ProducedOwnedLeaf.Disposals, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: releases, expression: Is.EqualTo(expected: 1));
            releaseFinish.SetResult(result: true);
            registry.Dispose();
            Assert.That(actual: factory.ProducedOwnedLeaf.Disposals, expression: Is.EqualTo(expected: 1));
        }

        [Test]
        public async Task RegistryDisposal_ThrowingActivationCallbackCannotSkipOtherCancellationsOrOwnedHostReleases()
        {
            using OwnedLeafBinding binding = new();
            DisposalWarningLogger logger = new();
            using DisposalCallbackEndpointFactory factory = new(binding: binding);
            using LlmClientRegistry registry = new(logger: logger,
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            factory.RegistryGate = typeof(LlmClientRegistry)
                .GetField(name: "_gate", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(obj: registry);
            LlmEndpointDescriptor ready = Endpoint(url: "https://ready.test/v1");
            ready.EndpointId = "ready";
            await registry.AddOrUpdateEndpointAsync(descriptor: ready);
            LlmEndpointDescriptor faulting = Endpoint(url: "https://pending-fault.test/v1");
            faulting.EndpointId = "pending-fault";
            Task<LlmEndpointSnapshot> pendingFault = registry.AddOrUpdateEndpointAsync(descriptor: faulting);
            LlmEndpointDescriptor healthy = Endpoint(url: "https://pending-healthy.test/v1");
            healthy.EndpointId = "pending-healthy";
            Task<LlmEndpointSnapshot> pendingHealthy = registry.AddOrUpdateEndpointAsync(descriptor: healthy);
            try
            {
                Assert.DoesNotThrow(() => registry.Dispose());
                Assert.IsFalse(condition: factory.CancelledUnderRegistryLock,
                    message: "Replaceable token callbacks must execute after the registry mutation lock exits.");
                Assert.AreEqual(expected: 1, actual: factory.CancellationCount(id: "ready"));
                Assert.AreEqual(expected: 1, actual: factory.CancellationCount(id: "pending-fault"));
                Assert.AreEqual(expected: 1, actual: factory.CancellationCount(id: "pending-healthy"),
                    message: "One callback failure must not skip cancellation of the next endpoint.");
                Assert.GreaterOrEqual(arg1: logger.WarningCount, arg2: 1,
                    message: "The isolated callback fault remains observable.");
                await AwaitBounded(operation: factory.Released(id: "ready"));
                factory.CompletePending(id: "pending-fault");
                factory.CompletePending(id: "pending-healthy");
                await AwaitBounded(operation: pendingFault);
                await AwaitBounded(operation: pendingHealthy);
                await AwaitBounded(operation: factory.Released(id: "pending-fault"));
                await AwaitBounded(operation: factory.Released(id: "pending-healthy"));
                registry.Dispose();
                foreach (string id in new[] { "ready", "pending-fault", "pending-healthy" })
                    Assert.AreEqual(expected: 1, actual: factory.ReleaseCount(id: id));
                Assert.AreEqual(expected: 3, actual: binding.Leaves.Count);
                Assert.IsTrue(condition: binding.Leaves.All(leaf => leaf.Disposals == 1));
                Assert.AreEqual(expected: 0, actual: binding.Wire.Disposals);
                Assert.AreEqual(expected: 0, actual: binding.Auth.Disposals);
                Assert.AreEqual(expected: 0, actual: binding.Headers.Disposals);
            }
            finally
            {
                factory.CompletePending(id: "pending-fault");
                factory.CompletePending(id: "pending-healthy");
            }
        }

        /// <summary>
        /// UNITY-REVIEW-002: removing an endpoint whose activation is still in flight cancels it after the
        /// registry mutation lock exits, and a throwing host cancellation callback can neither abort the
        /// removal nor skip the owned-host release.
        /// </summary>
        [Test]
        public async Task RemoveEndpoint_ThrowingActivationCallbackCannotAbortRemovalOrSkipOwnedHostRelease()
        {
            using OwnedLeafBinding binding = new();
            DisposalWarningLogger logger = new();
            using DisposalCallbackEndpointFactory factory = new(binding: binding);
            using LlmClientRegistry registry = new(logger: logger,
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            factory.RegistryGate = typeof(LlmClientRegistry)
                .GetField(name: "_gate", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(obj: registry);
            LlmEndpointDescriptor faulting = Endpoint(url: "https://pending-fault.test/v1");
            faulting.EndpointId = "pending-fault";
            Task<LlmEndpointSnapshot> pendingFault = registry.AddOrUpdateEndpointAsync(descriptor: faulting);
            try
            {
                Task<bool> removal = null;
                Assert.DoesNotThrow(() => removal = registry.RemoveEndpointAsync(endpointId: "pending-fault"),
                    message: "A throwing host cancellation callback must not abort the removal.");
                Assert.IsTrue(condition: await removal);
                Assert.IsFalse(condition: factory.CancelledUnderRegistryLock,
                    message: "The superseded activation's callbacks must run after the registry mutation lock exits.");
                Assert.AreEqual(expected: 1, actual: factory.CancellationCount(id: "pending-fault"));
                Assert.GreaterOrEqual(arg1: logger.WarningCount, arg2: 1,
                    message: "The isolated callback fault remains observable.");
                Assert.IsFalse(
                    condition: registry.GetEndpoints()
                        .Any(endpoint => endpoint.Descriptor.EndpointId == "pending-fault"),
                    message: "The removed endpoint must not stay registered.");

                factory.CompletePending(id: "pending-fault");
                await AwaitBounded(operation: pendingFault);
                await AwaitBounded(operation: factory.Released(id: "pending-fault"));
                Assert.AreEqual(expected: 1, actual: factory.ReleaseCount(id: "pending-fault"),
                    message: "The removed endpoint's owned host is released once.");
            }
            finally
            {
                factory.CompletePending(id: "pending-fault");
            }
        }

        /// <summary>
        /// UNITY-REVIEW-002: replacing an endpoint whose activation is still in flight cancels the superseded
        /// activation after the registry mutation lock exits, so a throwing host callback cannot abort the
        /// update half-way.
        /// </summary>
        [Test]
        public void UpdateEndpoint_ThrowingSupersededActivationCallbackCannotAbortTheUpdate()
        {
            using OwnedLeafBinding binding = new();
            DisposalWarningLogger logger = new();
            using DisposalCallbackEndpointFactory factory = new(binding: binding);
            using LlmClientRegistry registry = new(logger: logger,
                settings: new CoreAISettingsOptions(), memoryStore: null, persistenceStore: new EmptyRegistryStore(),
                endpointClientFactory: factory, secretProvider: null, gatewayBinding: binding);
            factory.RegistryGate = typeof(LlmClientRegistry)
                .GetField(name: "_gate", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(obj: registry);
            LlmEndpointDescriptor first = Endpoint(url: "https://pending-fault.test/v1");
            first.EndpointId = "pending-fault";
            registry.AddOrUpdateEndpointAsync(descriptor: first);
            LlmEndpointDescriptor replacement = Endpoint(url: "https://pending-fault-replacement.test/v1");
            replacement.EndpointId = "pending-fault";
            try
            {
                Assert.DoesNotThrow(() => registry.AddOrUpdateEndpointAsync(descriptor: replacement),
                    message: "A throwing callback on the superseded activation must not abort the update.");
                Assert.IsFalse(condition: factory.CancelledUnderRegistryLock,
                    message: "The superseded activation's callbacks must run after the registry mutation lock exits.");
                Assert.AreEqual(expected: 1, actual: factory.CancellationCount(id: "pending-fault"));
                Assert.GreaterOrEqual(arg1: logger.WarningCount, arg2: 1,
                    message: "The isolated callback fault remains observable.");
                Assert.AreEqual(expected: "https://pending-fault-replacement.test/v1",
                    actual: registry.GetEndpoints()
                        .Single(endpoint => endpoint.Descriptor.EndpointId == "pending-fault")
                        .Descriptor.BaseUrl);
            }
            finally
            {
                factory.CompletePending(id: "pending-fault");
            }
        }

        private sealed class DisposalCallbackEndpointFactory : ILlmEndpointClientFactory, IDisposable
        {
            private readonly OwnedLeafBinding _binding;
            private readonly object _gate = new();

            private readonly Dictionary<string, TaskCompletionSource<LlmEndpointClientActivation>> _pending =
                new(comparer: StringComparer.Ordinal);

            private readonly Dictionary<string, TaskCompletionSource<bool>> _released =
                new(comparer: StringComparer.Ordinal);

            private readonly Dictionary<string, int> _releaseCounts = new(comparer: StringComparer.Ordinal);
            private readonly Dictionary<string, int> _cancellationCounts = new(comparer: StringComparer.Ordinal);
            private readonly List<CancellationTokenRegistration> _registrations = new();
            public object RegistryGate;
            public bool CancelledUnderRegistryLock;

            public DisposalCallbackEndpointFactory(OwnedLeafBinding binding)
            {
                _binding = binding;
            }

            public Task<LlmEndpointClientActivation> ActivateAsync(LlmEndpointDescriptor descriptor,
                string sessionApiKey, CancellationToken cancellationToken)
            {
                string id = descriptor.EndpointId;
                _released[key: id] = new TaskCompletionSource<bool>();
                _registrations.Add(item: cancellationToken.Register(() =>
                {
                    lock (_gate)
                    {
                        CancelledUnderRegistryLock |= Monitor.IsEntered(obj: RegistryGate);
                        _cancellationCounts[key: id] = CancellationCount(id: id) + 1;
                    }

                    if (id == "pending-fault")
                        throw new InvalidOperationException(message: "The host cancellation callback failed.");
                }));
                if (id == "ready") return Task.FromResult(result: Create(id: id));
                TaskCompletionSource<LlmEndpointClientActivation> pending = new();
                _pending[key: id] = pending;
                return pending.Task;
            }

            public void CompletePending(string id)
            {
                if (_pending.TryGetValue(key: id,
                        value: out TaskCompletionSource<LlmEndpointClientActivation> pending) &&
                    !pending.Task.IsCompleted)
                    pending.TrySetResult(result: Create(id: id));
            }

            public int CancellationCount(string id)
            {
                lock (_gate)
                {
                    return _cancellationCounts.TryGetValue(key: id, value: out int count) ? count : 0;
                }
            }

            public int ReleaseCount(string id)
            {
                lock (_gate)
                {
                    return _releaseCounts.TryGetValue(key: id, value: out int count) ? count : 0;
                }
            }

            public Task Released(string id)
            {
                return _released[key: id].Task;
            }

            private LlmEndpointClientActivation Create(string id)
            {
                ServerManagedLlmClient server = new(settings: new OpenAiHttpOptions
                        { ApiBaseUrl = "https://owned.test/v1", Model = "model" },
                    coreSettings: new CoreAISettingsOptions(),
                    logger: new SilentLogger(), memoryStore: null, gatewayBinding: _binding);
                return new LlmEndpointClientActivation
                {
                    Client = new OwnedGatewayClientChain(inner: server, owned: server),
                    Mode = LlmExecutionMode.ServerManagedApi,
                    ReleaseOwnedHostAsync = () =>
                    {
                        lock (_gate)
                        {
                            _releaseCounts[key: id] = ReleaseCount(id: id) + 1;
                        }

                        _released[key: id].TrySetResult(result: true);
                        return Task.CompletedTask;
                    }
                };
            }

            public void Dispose()
            {
                foreach (CancellationTokenRegistration registration in _registrations) registration.Dispose();
            }
        }

        private sealed class DisposalWarningLogger : IGameLogger
        {
            public int WarningCount;

            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Interlocked.Increment(location: ref WarningCount);
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }

        private static IObjectResolver BuildPipelineContainer(CoreAISettingsAsset settings,
            LlmRoutingManifest manifest, OwnedLeafBinding binding)
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<IGameLogger>(instance: new SilentLogger());
            builder.RegisterInstance<IAgentMemoryStore>(instance: new NullAgentMemoryStore());
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.RegisterInstance<IUnityGatewayClientBinding>(
                instance: new BorrowedBindingAdapter(binding: binding));
            LlmPipelineInstaller.RegisterLlmPipelineForPlatform(builder: builder, settings: settings,
                routingManifest: manifest,
                platform: RuntimePlatform.WebGLPlayer, endpointRegistryStore: new EmptyRegistryStore());
            return builder.Build();
        }

        private static void ConfigureTwoGatewayProfiles(LlmRoutingManifest manifest, OpenAiHttpLlmSettings http)
        {
            SerializedObject serialized = new(obj: manifest);
            SerializedProperty profiles = serialized.FindProperty(propertyPath: "profiles");
            profiles.arraySize = 2;
            for (int index = 0; index < 2; index++)
            {
                SerializedProperty profile = profiles.GetArrayElementAtIndex(index: index);
                profile.FindPropertyRelative(relativePropertyPath: "profileId").stringValue =
                    index == 0 ? "first" : "second";
                profile.FindPropertyRelative(relativePropertyPath: "executionMode").intValue =
                    (int)LlmExecutionMode.ServerManagedApi;
                profile.FindPropertyRelative(relativePropertyPath: "kind").intValue =
                    (int)LlmBackendKind.ServerManagedApi;
                profile.FindPropertyRelative(relativePropertyPath: "httpSettings").objectReferenceValue = http;
            }

            SerializedProperty routes = serialized.FindProperty(propertyPath: "routes");
            routes.arraySize = 1;
            routes.GetArrayElementAtIndex(index: 0).FindPropertyRelative(relativePropertyPath: "rolePattern")
                .stringValue = "*";
            routes.GetArrayElementAtIndex(index: 0).FindPropertyRelative(relativePropertyPath: "profileId")
                .stringValue = "first";
            serialized.ApplyModifiedPropertiesWithoutUndo();
            serialized.Dispose();
        }

        private static async Task AwaitBounded(Task operation)
        {
            using CancellationTokenSource deadline = new();
            Task delay = Task.Delay(delay: TimeSpan.FromSeconds(value: 5), cancellationToken: deadline.Token);
            Task first = await Task.WhenAny(operation, delay);
            deadline.Cancel();
            Assert.That(actual: first, expression: Is.SameAs(expected: operation),
                message: "The controlled lifecycle operation did not complete.");
            await operation;
        }

        private static bool ContainsException(Exception failure, Exception expected)
        {
            return ReferenceEquals(objA: failure, objB: expected) ||
                   (failure?.InnerException != null &&
                    ContainsException(failure: failure.InnerException, expected: expected)) ||
                   (failure is AggregateException aggregate &&
                    aggregate.InnerExceptions.Any(inner => ContainsException(failure: inner, expected: expected)));
        }

        private static LlmEndpointDescriptor Endpoint(string url)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "gateway", DisplayName = "gateway", Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = url, Model = "configured", Active = true
            };
        }


        private sealed class EmptyRegistryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState Load()
            {
                return new LlmEndpointRegistryState();
            }

            public void Save(LlmEndpointRegistryState state)
            {
            }
        }

        private sealed class BorrowedBindingAdapter : IUnityGatewayClientBinding
        {
            private readonly OwnedLeafBinding _binding;

            public BorrowedBindingAdapter(OwnedLeafBinding binding)
            {
                _binding = binding;
            }

            public ILlmClient CreateClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
                IGameLogger logger, IAgentMemoryStore memoryStore, string routingProfileId = "")
            {
                return _binding.CreateClient(settings: settings, coreSettings: coreSettings, logger: logger,
                    memoryStore: memoryStore, routingProfileId: routingProfileId);
            }
        }

        private sealed class ControlledEndpointFactory : ILlmEndpointClientFactory
        {
            private readonly OwnedLeafBinding _binding;
            private readonly TaskCompletionSource<LlmEndpointClientActivation> _pending = new();
            private string _url;
            private string _model;
            private int _calls;

            public ControlledEndpointFactory(OwnedLeafBinding binding)
            {
                _binding = binding;
            }

            public int HoldCall = 1;
            public readonly TaskCompletionSource<bool> Entered = new();
            public readonly BorrowedClient BorrowedResult = new();
            public CountingOwnedChat ProducedOwnedLeaf;
            public Func<Task> PendingRelease;

            public Task<LlmEndpointClientActivation> ActivateAsync(LlmEndpointDescriptor descriptor,
                string sessionApiKey, CancellationToken cancellationToken)
            {
                if (++_calls != HoldCall)
                    return Task.FromResult(
                        result: Create(url: descriptor.BaseUrl, model: descriptor.Model, owned: true));
                _url = descriptor.BaseUrl;
                _model = descriptor.Model;
                Entered.TrySetResult(result: true);
                return _pending.Task;
            }

            public void CompletePending(bool owned)
            {
                LlmEndpointClientActivation result = Create(url: _url, model: _model, owned: owned);
                result.ReleaseOwnedHostAsync = PendingRelease;
                if (owned) ProducedOwnedLeaf = _binding.Leaves.Last();
                _pending.TrySetResult(result: result);
            }

            private LlmEndpointClientActivation Create(string url, string model, bool owned)
            {
                if (!owned)
                    return new LlmEndpointClientActivation
                        { Client = BorrowedResult, Mode = LlmExecutionMode.ServerManagedApi };
                ServerManagedLlmClient server = new(settings: new OpenAiHttpOptions
                        { ApiBaseUrl = url, Model = model }, coreSettings: new CoreAISettingsOptions(),
                    logger: new SilentLogger(), memoryStore: null,
                    gatewayBinding: _binding);
                return new LlmEndpointClientActivation
                {
                    Client = new OwnedGatewayClientChain(inner: server, owned: server),
                    Mode = LlmExecutionMode.ServerManagedApi
                };
            }
        }

        private sealed class OwnedLeafBinding : IUnityGatewayClientBinding, IDisposable
        {
            private readonly CancellationTokenSource _lifetime = new();
            public readonly List<CountingOwnedChat> Leaves = new();
            public readonly BorrowedWire Wire = new();
            public readonly BorrowedAuth Auth = new();
            public readonly BorrowedHeaders Headers = new();
            public ILlmEntitlementPolicy Policy;
            public int FailAtCreate;
            public Exception CreationFailure;
            public Action DisposalCallback;
            private int _creates;
            private int _disposed;

            public ILlmClient CreateClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
                IGameLogger logger, IAgentMemoryStore memoryStore, string routingProfileId = "")
            {
                if (++_creates == FailAtCreate) throw CreationFailure;
                GatewayChatClient gateway = GatewayClientFactory.Create(settings: settings, completionTransport: Wire,
                    options: new GatewayClientOptions { EnableClientPreflight = Policy != null },
                    authContextProvider: Auth, headerProvider: Headers, entitlementPolicy: Policy,
                    asyncMarshaler: PassThroughLlmAsyncMarshaler.Instance, hostLifetime: _lifetime.Token);
                CountingOwnedChat leaf = new(gateway: gateway);
                leaf.OnDispose = DisposalCallback;
                Leaves.Add(item: leaf);
                return new MeaiLlmClient(innerClient: leaf, logger: logger, settings: coreSettings,
                    supportsNativeToolCalling: true, memoryStore: memoryStore, endpointSettings: settings,
                    ownedGatewayResource: leaf);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
                try
                {
                    _lifetime.Cancel();
                }
                finally
                {
                    _lifetime.Dispose();
                }
            }
        }

        private sealed class CountingOwnedChat : MEAI.IChatClient
        {
            public CountingOwnedChat(GatewayChatClient gateway)
            {
                Gateway = gateway;
            }

            public GatewayChatClient Gateway { get; }
            public int Disposals;
            public Action OnDispose;

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Gateway.GetResponseAsync(messages: messages, options: options,
                    cancellationToken: cancellationToken);
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                return Gateway.GetStreamingResponseAsync(messages: messages, options: options,
                    cancellationToken: cancellationToken);
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return Gateway.GetService(serviceType: serviceType, serviceKey: serviceKey);
            }

            public void Dispose()
            {
                Disposals++;
                try
                {
                    OnDispose?.Invoke();
                }
                finally
                {
                    Gateway.Dispose();
                }
            }
        }

        private sealed class BorrowedWire : IOpenAiHttpTransport, IDisposable
        {
            public int Disposals;
            public int Sends;
            public string DebugLabel => "owned-source-fake";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Sends++;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText =
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}"
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Sends++;
                string data =
                    "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }
                    .WithRawStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: data))));
            }

            public void Dispose()
            {
                Disposals++;
            }
        }

        private sealed class BorrowedAuth : ILlmAuthContextProvider, IDisposable
        {
            public int Disposals;

            public string GetAuthorizationHeader()
            {
                return "Bearer host-owned";
            }

            public string TenantId => "";
            public string UserId => "";
            public string SessionId => "";

            public void Dispose()
            {
                Disposals++;
            }
        }

        private sealed class BorrowedHeaders : IRequestHeaderProvider, IDisposable
        {
            public int Disposals;

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                return Array.Empty<KeyValuePair<string, string>>();
            }

            public string IdempotencyKey => "";
            public string RequestId => "";

            public void Dispose()
            {
                Disposals++;
            }
        }

        private sealed class BorrowedClient : ILlmClient, IDisposable
        {
            public int Disposals;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "borrowed" });
            }

            public void Dispose()
            {
                Disposals++;
            }
        }

        private sealed class OwnedEndpointFactory : ILlmEndpointClientFactory
        {
            private readonly OwnedLeafBinding _binding;

            public OwnedEndpointFactory(OwnedLeafBinding binding)
            {
                _binding = binding;
            }

            public Task<LlmEndpointClientActivation> ActivateAsync(LlmEndpointDescriptor descriptor,
                string sessionApiKey, CancellationToken cancellationToken)
            {
                ServerManagedLlmClient server = new(settings: new OpenAiHttpOptions
                        { ApiBaseUrl = descriptor.BaseUrl, Model = descriptor.Model },
                    coreSettings: new CoreAISettingsOptions(), logger: new SilentLogger(), memoryStore: null,
                    gatewayBinding: _binding);
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = new OwnedGatewayClientChain(inner: server, owned: server),
                    Mode = LlmExecutionMode.ServerManagedApi
                });
            }
        }

        private sealed class ProbeBinding : IUnityGatewayClientBinding
        {
            public int Creates;
            public string Profile;
            public readonly List<string> Endpoints = new();
            public readonly ProbeClient Client = new();

            public ILlmClient CreateClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
                IGameLogger logger, IAgentMemoryStore memoryStore, string routingProfileId = "")
            {
                Creates++;
                Profile = routingProfileId;
                Endpoints.Add(item: settings.ApiBaseUrl);
                return Client;
            }
        }

        private sealed class ProbeClient : ILlmClient
        {
            public int Calls;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: new LlmCompletionResult
                    { Ok = false, Error = "auth", ErrorCode = LlmErrorCode.AuthExpired, HttpStatus = 401 });
            }
        }

        private sealed class LegacyRefresher : IServerManagedAuthRefresher
        {
            public int Calls;

            public Task<bool> RefreshAsync(CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(result: true);
            }
        }

        private sealed class DenialPolicy : ILlmEntitlementPolicy
        {
            private readonly string _reason;

            public DenialPolicy(string reason)
            {
                _reason = reason;
            }

            public Task<LlmEntitlementDecision> CheckAsync(LlmCompletionRequest request,
                LlmRouteProfile profile, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmEntitlementDecision { IsAllowed = false, ReasonCode = _reason });
            }
        }

        private sealed class PendingPolicy : ILlmEntitlementPolicy
        {
            public readonly TaskCompletionSource<bool> Entered = new();
            public CancellationToken Token;

            public async Task<LlmEntitlementDecision> CheckAsync(LlmCompletionRequest request,
                LlmRouteProfile profile, CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                Entered.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return LlmEntitlementDecision.Allowed;
            }
        }

        private sealed class SilentLogger : IGameLogger
        {
            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }
    }
}
#endif
