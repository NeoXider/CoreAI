using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Regression tests for the 2026-07-16 routing audit fixes: the "fallback" sentinel echo,
    /// wildcard role patterns, owned-host release on re-save, CancelInFlight semantics,
    /// key-auth restore, descriptor behavior-field round-trip, and atomic route resolution.
    /// </summary>
    public sealed class LlmRoutingRegressionEditModeTests
    {
        private sealed class MemoryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState State { get; set; } = new();

            public LlmEndpointRegistryState Load()
            {
                return State;
            }

            public void Save(LlmEndpointRegistryState state)
            {
                State = state;
            }
        }

        private sealed class FakeFactory : ILlmEndpointClientFactory
        {
            public int Calls { get; private set; }
            public string LastApiKey { get; private set; }
            public ILlmClient Client { get; set; } = new StubLlmClient();
            public Func<Task> ReleaseOwnedHostAsync { get; set; }
            public TaskCompletionSource<LlmEndpointClientActivation> Pending { get; set; }

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                Calls++;
                LastApiKey = sessionApiKey;
                if (Pending != null) return Pending.Task;

                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = Client,
                    Mode = LlmExecutionMode.ClientOwnedApi,
                    ReleaseOwnedHostAsync = ReleaseOwnedHostAsync
                });
            }
        }

        private sealed class NamedClient : ILlmClient
        {
            private readonly string _content;
            public int SettingsResolutions { get; private set; }

            public NamedClient(string content)
            {
                _content = content;
            }

            public void ResolveRequestSettings(LlmCompletionRequest request)
            {
                SettingsResolutions++;
                request.EffectiveTemperature = 0.75f;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _content });
            }
        }

        private sealed class UnresolvableSecretProvider : ILlmEndpointSecretProvider
        {
            public bool TryResolve(string secretReference, out string secret)
            {
                secret = "";
                return false;
            }
        }

        private CoreAISettingsAsset _settings;

        [SetUp]
        public void SetUp()
        {
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(obj: _settings);
        }

        [Test]
        public async Task FallbackSentinelEcho_ResolvesLegacyFallbackInsteadOfRoutingUnavailable()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            registry.SetLegacyFallback(legacy: new NamedClient(content: "legacy"));

            string reported = registry.ResolveProfileIdForRole(roleId: "Chat");
            LlmCompletionResult retry = await registry.ResolveClientForRole(roleId: "Chat", explicitProfileId: reported)
                .CompleteAsync(request: new LlmCompletionRequest());

            Assert.AreEqual(expected: "fallback", actual: reported);
            Assert.IsTrue(condition: retry.Ok,
                message: "A retried request annotated with the sentinel must re-resolve: " + retry.Error);
            Assert.AreEqual(expected: "legacy", actual: retry.Content);
        }

        [Test]
        public async Task ExplicitProfileNamedFallback_StillResolvesThatProfile()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "real-fallback") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "fallback",
                url: "https://example.test/v1"));

            LlmCompletionResult result = await registry
                .ResolveClientForRole(roleId: "Chat", explicitProfileId: "fallback")
                .CompleteAsync(request: new LlmCompletionRequest());

            Assert.AreEqual(expected: "real-fallback", actual: result.Content);
        }

        [Test]
        public async Task WildcardRolePattern_MatchesPrefixAndPrefersExactAssignment()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "brain",
                url: "https://example.test/v1"));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "boss-brain",
                url: "https://example.test/v1"));
            registry.AssignRoleProfile(rolePattern: "npc.*", profileId: "brain");
            registry.AssignRoleProfile(rolePattern: "npc.boss", profileId: "boss-brain");

            Assert.AreEqual(expected: "brain", actual: registry.GetRoleProfile(roleId: "npc.guard"));
            Assert.AreEqual(expected: "boss-brain", actual: registry.GetRoleProfile(roleId: "npc.boss"));
            Assert.AreEqual(expected: "", actual: registry.GetRoleProfile(roleId: "player"));
        }

        [Test]
        public async Task WildcardRolePattern_LongestPrefixWinsOverStar()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "generic",
                url: "https://example.test/v1"));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "npc-brain",
                url: "https://example.test/v1"));
            registry.AssignRoleProfile(rolePattern: "*", profileId: "generic");
            registry.AssignRoleProfile(rolePattern: "npc.*", profileId: "npc-brain");

            Assert.AreEqual(expected: "npc-brain", actual: registry.GetRoleProfile(roleId: "npc.guard"));
            Assert.AreEqual(expected: "generic", actual: registry.GetRoleProfile(roleId: "player"));
        }

        [Test]
        public async Task ResaveAsInactive_ReleasesTheReadyOwnedHost()
        {
            int releases = 0;
            TaskCompletionSource<bool> released =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            FakeFactory factory = new()
            {
                ReleaseOwnedHostAsync = () =>
                {
                    releases++;
                    released.TrySetResult(result: true);
                    return Task.CompletedTask;
                }
            };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "owned", url: "https://example.test/v1");
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: registry.GetEndpoints().Single().State);

            descriptor.Active = false;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            // WHY (bounded wait): the drain-then-release runs fire-and-forget; asserting inline only
            // works while the release path happens to complete synchronously.
            Task finished = await Task.WhenAny(released.Task, Task.Delay(millisecondsDelay: 5000));
            Assert.AreSame(expected: released.Task, actual: finished,
                message: "Re-saving a Ready endpoint as inactive must release its owned host.");
            Assert.AreEqual(expected: 1, actual: releases);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Inactive,
                actual: registry.GetEndpoints().Single().State);
        }

        [Test]
        public async Task CancelInFlightRemoval_ThrowsNotSupportedWithoutMutation()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));

            NotSupportedException caught = null;
            try
            {
                await registry.RemoveEndpointAsync(endpointId: "cloud", mode: LlmEndpointRemovalMode.CancelInFlight);
            }
            catch (NotSupportedException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "CancelInFlight must be rejected loudly, not reported as 'not found'.");
            Assert.AreEqual(expected: "cloud", actual: registry.GetEndpoints().Single().Descriptor.EndpointId);
        }

        [Test]
        public void Restore_KeyAuthEndpointWithUnresolvableSecret_WaitsInsteadOfFailing()
        {
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.SecretReference = "MISSING_ENV_KEY";
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState { Endpoints = new[] { descriptor } }
            };
            FakeFactory factory = new();

            LlmClientRegistry registry = BuildRegistry(store: store, factory: factory,
                secretProvider: new UnresolvableSecretProvider());
            LlmEndpointSnapshot snapshot = registry.GetEndpoints().Single();

            Assert.AreEqual(expected: 0, actual: factory.Calls,
                message: "Activation with an empty key would deterministically fail.");
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Inactive, actual: snapshot.State);
            Assert.That(actual: snapshot.Error, expression: Does.Contain(expected: "MISSING_ENV_KEY"));
        }

        [TestCase(arg: "http://127.0.0.1:8080/v1")]
        [TestCase(arg: "http://192.168.10.8:8080/v1")]
        public async Task Restore_LocalEndpointWithUnresolvableSecret_ActivatesKeyless(string url)
        {
            LlmEndpointDescriptor descriptor = Descriptor(id: "local", url: url);
            descriptor.SecretReference = "MISSING_ENV_KEY";
            MemoryStore store = new()
            {
                State = new LlmEndpointRegistryState { Endpoints = new[] { descriptor } }
            };
            FakeFactory factory = new();

            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory,
                secretProvider: new UnresolvableSecretProvider());
            // WHY wait: restore activates in the background; under Unity's synchronization context the publish
            // epilogue runs on a later editor tick, so the first snapshot may still read WaitingForHttp.
            LlmEndpointSnapshot snapshot = registry.GetEndpoints().Single();
            for (int i = 0; i < 200 && snapshot.State == LlmEndpointLifecycleState.WaitingForHttp; i++)
            {
                await Task.Delay(millisecondsDelay: 10);
                snapshot = registry.GetEndpoints().Single();
            }

            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: snapshot.State);
            Assert.IsEmpty(aString: factory.LastApiKey);
        }

        [Test]
        public async Task DescriptorBehaviorFields_SurvivePersistenceAndSnapshots()
        {
            MemoryStore store = new();
            LlmClientRegistry registry = BuildRegistry(store: store, factory: new FakeFactory());
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.MaxTokens = 512;
            descriptor.ThinkingBudgetTokens = 2048;
            descriptor.ExtraBodyJson = "{\"top_k\":40}";

            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            LlmEndpointDescriptor snapshot = registry.GetEndpoints().Single().Descriptor;
            Assert.AreEqual(expected: 512, actual: snapshot.MaxTokens);
            Assert.AreEqual(expected: 2048, actual: snapshot.ThinkingBudgetTokens);
            Assert.AreEqual(expected: "{\"top_k\":40}", actual: snapshot.ExtraBodyJson);
            LlmEndpointDescriptor persisted = store.State.Endpoints.Single();
            Assert.AreEqual(expected: 512, actual: persisted.MaxTokens);
            Assert.AreEqual(expected: 2048, actual: persisted.ThinkingBudgetTokens);
            Assert.AreEqual(expected: "{\"top_k\":40}", actual: persisted.ExtraBodyJson);
        }

        [Test]
        public async Task EditingBehaviorFields_IsNotCoalescedWithAnInFlightActivation()
        {
            FakeFactory factory = new() { Pending = new TaskCompletionSource<LlmEndpointClientActivation>() };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            Task<LlmEndpointSnapshot> first = registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            descriptor.MaxTokens = 999;
            Task<LlmEndpointSnapshot> second = registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            Assert.AreEqual(expected: 2, actual: factory.Calls,
                message: "A behavior-field edit must re-activate, not join the old activation.");
            factory.Pending.SetResult(result: new LlmEndpointClientActivation
            {
                Client = new StubLlmClient(),
                Mode = LlmExecutionMode.ClientOwnedApi
            });
            await Task.WhenAll(first, second);
        }

        [Test]
        public async Task ResolveRouteForRole_MatchesIndividualResolversUnderStableState()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "routed") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.ContextWindowTokens = 8192;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");

            LlmRoleRouteSnapshot route = registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "");

            Assert.AreEqual(expected: registry.ResolveProfileIdForRole(roleId: "Chat"), actual: route.ProfileId);
            Assert.AreEqual(expected: registry.ResolveContextWindowForRole(roleId: "Chat"),
                actual: route.ContextWindowTokens);
            Assert.AreEqual(expected: registry.ResolveExecutionModeForRole(roleId: "Chat"), actual: route.Mode);
            Assert.AreEqual(expected: "routed",
                actual: (await route.Client.CompleteAsync(request: new LlmCompletionRequest())).Content);
        }

        [Test]
        public async Task ModThinkingFollowsLiveProfileWithoutReactivation()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "mods") };
            MemoryStore store = new();
            using LlmClientRegistry registry = BuildRegistry(store: store, factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "mods", url: "https://example.test/v1"));
            LlmRuntimeProfile profile = new() { ProfileId = "mod-ai", EndpointId = "mods" };
            registry.AddOrUpdateProfile(profile: profile);
            registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.AiNpc, profileId: profile.ProfileId);
            RoutingLlmClient router = new(registry: registry);

            foreach (LlmReasoningEffort effort in new[] { LlmReasoningEffort.None, LlmReasoningEffort.High,
                         LlmReasoningEffort.None, LlmReasoningEffort.Default })
            {
                profile.ReasoningEffort = effort;
                registry.AddOrUpdateProfile(profile: profile);
                LlmCompletionRequest generator = new() { AgentRoleId = BuiltInAgentRoleIds.AiNpc };
                LlmCompletionRequest agent = new() { AgentRoleId = "CustomNpc", RoutingProfileId = "mod-ai" };
                Assert.AreEqual(expected: "mods", actual: (await router.CompleteAsync(request: generator)).Content);
                Assert.AreEqual(expected: "mods", actual: (await router.CompleteAsync(request: agent)).Content);
                Assert.AreEqual(expected: effort, actual: generator.RouteReasoningEffort);
                Assert.AreEqual(expected: effort, actual: agent.RouteReasoningEffort);
                Assert.AreEqual(expected: effort,
                    actual: store.State.Profiles.Single(saved => saved.ProfileId == "mod-ai").ReasoningEffort);
            }

            Assert.AreEqual(expected: 1, actual: factory.Calls);
        }

        [Test]
        public async Task TrackedEndpoint_ResolvesSettingsWithoutTakingLease()
        {
            NamedClient client = new(content: "ready");
            using LlmClientRegistry registry =
                BuildRegistry(store: new MemoryStore(), factory: new FakeFactory { Client = client });
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));
            LlmCompletionRequest request = new();
            registry.ResolveClientForRole(roleId: "Chat", explicitProfileId: "cloud")
                .ResolveRequestSettings(request: request);
            Assert.AreEqual(expected: 1, actual: client.SettingsResolutions);
            Assert.AreEqual(expected: 0.75f, actual: request.EffectiveTemperature);
            Assert.AreEqual(expected: 0, actual: registry.GetEndpoints().Single().InFlightRequests);
        }

        [Test]
        public async Task ActivatingEndpoint_SettingsResolutionDoesNotActivateAndForwardsWhenReady()
        {
            NamedClient client = new(content: "ready");
            FakeFactory factory = new() { Pending = new TaskCompletionSource<LlmEndpointClientActivation>() };
            using LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            Task<LlmEndpointSnapshot> activation = registry.AddOrUpdateEndpointAsync(
                descriptor: Descriptor(id: "cloud", url: "https://example.test/v1"));
            ILlmClient activating = registry.ResolveClientForRole(roleId: "Chat", explicitProfileId: "cloud");
            LlmCompletionRequest request = new();
            activating.ResolveRequestSettings(request: request);
            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.IsFalse(condition: activation.IsCompleted);
            Assert.AreEqual(expected: 0, actual: client.SettingsResolutions);
            factory.Pending.SetResult(result: new LlmEndpointClientActivation
            {
                Client = client,
                Mode = LlmExecutionMode.ClientOwnedApi
            });
            await activation;
            activating.ResolveRequestSettings(request: request);
            Assert.AreEqual(expected: 1, actual: factory.Calls);
            Assert.AreEqual(expected: 1, actual: client.SettingsResolutions);
            Assert.AreEqual(expected: 0.75f, actual: request.EffectiveTemperature);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: 0)]
        [TestCase(arg: 345)]
        public void RouteSnapshot_PreservesSelectedManifestOutputCap(int? cap)
        {
            using LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            registry.ApplyRouteTable(routeTable: new LlmRouteTable
            {
                Profiles = new[] { new LlmRouteProfile { ProfileId = "manifest", MaxOutputTokens = cap } },
                Rules = new[] { new LlmRouteRule { RolePattern = "Chat", ProfileId = "manifest" } }
            }, profiles: new[] { new LlmBackendProfileEntry { profileId = "manifest", kind = LlmBackendKind.Offline } });
            Assert.AreEqual(expected: cap,
                actual: registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "").MaxOutputTokens);
            Assert.AreEqual(expected: cap,
                actual: registry.ResolveRouteForRole(roleId: "Other", explicitProfileId: "manifest").MaxOutputTokens);
            Assert.IsNull(
                anObject: registry.ResolveRouteForRole(roleId: "Other", explicitProfileId: "").MaxOutputTokens);
            registry.ApplyRouteTable(routeTable: null, profiles: null, enableRouting: false);
            Assert.IsNull(anObject: registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "")
                .MaxOutputTokens);
        }

        private sealed class NativeToolsClient : ILlmClient
        {
            public bool SupportsNativeToolCalling => true;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "native" });
            }
        }

        [Test]
        public async Task ToolStrategy_FollowsTheRoutedEndpointNotTheRoleDefault()
        {
            FakeFactory factory = new() { Client = new NativeToolsClient() };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            registry.SetLegacyFallback(legacy: new NamedClient(content: "legacy-no-tools"));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));
            RoutingLlmClient routing = new(registry: registry);

            Assert.IsFalse(condition: routing.SupportsNativeToolCallingForRole(agentRoleId: "Chat"),
                message: "Unrouted role must keep the legacy backend's text tool contract.");
            Assert.IsTrue(
                condition: routing.SupportsNativeToolCallingForRole(agentRoleId: "Chat", routingProfileId: "cloud"),
                message: "A profile-pinned request must use the routed endpoint's native tool contract.");

            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");
            Assert.IsTrue(
                condition: routing.SupportsNativeToolCallingForRole(agentRoleId: "Chat", routingProfileId: ""),
                message: "After a runtime re-route the role default must follow the new endpoint.");
        }

        [Test]
        public async Task RoutedContextWindow_ReportedOnlyForRealRoutes()
        {
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            descriptor.ContextWindowTokens = 8192;
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            RoutingLlmClient routing = new(registry: registry);

            Assert.IsNull(
                anObject: routing.ResolveContextWindowTokensForRole(agentRoleId: "Chat", routingProfileId: ""),
                message: "Unrouted requests are budgeted by settings, not by a routing constant.");
            Assert.AreEqual(expected: 8192,
                actual: routing.ResolveContextWindowTokensForRole(agentRoleId: "Chat", routingProfileId: "cloud"));

            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");
            Assert.AreEqual(expected: 8192,
                actual: routing.ResolveContextWindowTokensForRole(agentRoleId: "Chat", routingProfileId: ""));
        }

        [Test]
        public void DefaultedContextWindow_HasNoReportedProvenance()
        {
            // WHY: a saved descriptor must now carry a valid window (>= 256); "defaulted" means the legacy
            // unrouted path, where no endpoint supplies a reported provenance.
            FakeFactory factory = new();
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            RoutingLlmClient routing = new(registry: registry);

            LlmRoleRouteSnapshot snapshot = registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "cloud");
            Assert.IsFalse(condition: snapshot.IsRouted);
            Assert.AreEqual(expected: CoreAISettings.DefaultContextWindowTokens, actual: snapshot.ContextWindowTokens);
            Assert.IsNull(anObject: snapshot.ReportedContextWindowTokens);
            Assert.IsNull(anObject: routing.ResolveContextWindowTokensForRole(
                agentRoleId: "Chat", routingProfileId: "cloud"));
        }

        [Test]
        public async Task KeepWarmOnly_ActivatesTheHostWithoutServingTraffic()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "warm") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "warm", url: "https://example.test/v1");
            descriptor.Active = false;
            descriptor.KeepWarm = true;

            LlmEndpointSnapshot snapshot = await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);

            Assert.AreEqual(expected: 1, actual: factory.Calls,
                message: "KeepWarm must start the host even while inactive.");
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: snapshot.State);
            LlmCompletionResult routed = await registry.ResolveClientForRole(roleId: "Chat", explicitProfileId: "warm")
                .CompleteAsync(request: new LlmCompletionRequest());
            Assert.IsFalse(condition: routed.Ok, message: "An inactive keep-warm endpoint must not serve traffic.");
        }

        [Test]
        public async Task ChangedEvent_FiresOnEndpointAndRoleMutations()
        {
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: new FakeFactory());
            int changes = 0;
            registry.Changed += () => changes++;

            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));
            int afterAdd = changes;
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");
            int afterAssign = changes;
            await registry.RemoveEndpointAsync(endpointId: "cloud");

            Assert.GreaterOrEqual(arg1: afterAdd, arg2: 1, message: "Adding an endpoint must raise Changed.");
            Assert.Greater(arg1: afterAssign, arg2: afterAdd, message: "Assigning a role profile must raise Changed.");
            Assert.Greater(arg1: changes, arg2: afterAssign, message: "Removing an endpoint must raise Changed.");
        }

        private sealed class FailingThenHealthyClient : ILlmClient
        {
            public LlmErrorCode NextErrorCode { get; set; } = LlmErrorCode.AuthExpired;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: NextErrorCode == LlmErrorCode.None
                    ? new LlmCompletionResult { Ok = true, Content = "ok" }
                    : new LlmCompletionResult
                    {
                        Ok = false,
                        Error = "401 Unauthorized",
                        ErrorCode = NextErrorCode
                    });
            }
        }

        [Test]
        public async Task EndpointFailureMidConversation_SurfacesDegradedHealthAndRecovers()
        {
            FailingThenHealthyClient client = new();
            FakeFactory factory = new() { Client = client };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "cloud",
                url: "https://example.test/v1"));
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");
            RoutingLlmClient routing = new(registry: registry);
            int changedEvents = 0;
            registry.Changed += () => changedEvents++;

            LlmCompletionResult failed = await routing.CompleteAsync(
                request: new LlmCompletionRequest { AgentRoleId = "Chat" });
            Assert.IsFalse(condition: failed.Ok);
            LlmEndpointSnapshot degraded = registry.GetEndpoints().Single();
            Assert.AreEqual(expected: LlmEndpointLifecycleState.Ready, actual: degraded.State,
                message: "The endpoint must stay routable — degradation is a health note, not a hard demotion.");
            StringAssert.Contains(expected: "Degraded", actual: degraded.Error,
                message: "An auth failure mid-conversation must be visible on the endpoint snapshot.");
            StringAssert.Contains(expected: "AuthExpired", actual: degraded.Error);
            Assert.GreaterOrEqual(arg1: changedEvents, arg2: 1,
                message: "Health degradation must raise Changed for the UI.");

            client.NextErrorCode = LlmErrorCode.None;
            LlmCompletionResult recovered = await routing.CompleteAsync(
                request: new LlmCompletionRequest { AgentRoleId = "Chat" });
            Assert.IsTrue(condition: recovered.Ok);
            Assert.AreEqual(expected: "", actual: registry.GetEndpoints().Single().Error,
                message: "A successful request must clear the degraded health note.");
        }

        [Test]
        public async Task StaleGenerationHealthReport_DoesNotTouchTheReplacementEndpoint()
        {
            FakeFactory factory = new() { Client = new NamedClient(content: "ok") };
            LlmClientRegistry registry = BuildRegistry(store: new MemoryStore(), factory: factory);
            LlmEndpointDescriptor descriptor = Descriptor(id: "cloud", url: "https://example.test/v1");
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            registry.AssignRoleProfile(rolePattern: "Chat", profileId: "cloud");
            long staleGeneration = registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "").Generation;
            Assert.Greater(arg1: staleGeneration, arg2: 0L,
                message: "A routed runtime endpoint must expose its generation.");

            descriptor.Model = "replacement-model";
            await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            long currentGeneration = registry.ResolveRouteForRole(roleId: "Chat", explicitProfileId: "").Generation;
            Assert.AreNotEqual(expected: staleGeneration, actual: currentGeneration,
                message: "Replacement must advance the generation.");

            registry.ReportRouteFailure(profileId: "cloud", generation: staleGeneration,
                errorCode: LlmErrorCode.AuthExpired,
                error: "401 from the old generation");
            Assert.AreEqual(expected: "", actual: registry.GetEndpoints().Single().Error,
                message: "A late failure from the replaced generation must not degrade its successor.");

            registry.ReportRouteFailure(profileId: "cloud", generation: currentGeneration,
                errorCode: LlmErrorCode.AuthExpired, error: "401");
            StringAssert.Contains(expected: "Degraded", actual: registry.GetEndpoints().Single().Error,
                message: "A failure from the serving generation must still degrade health.");
            registry.ReportRouteFailure(profileId: "cloud", generation: staleGeneration, errorCode: LlmErrorCode.None,
                error: "");
            StringAssert.Contains(expected: "Degraded", actual: registry.GetEndpoints().Single().Error,
                message: "A late success from the replaced generation must not clear the successor's degradation.");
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
    }
}
