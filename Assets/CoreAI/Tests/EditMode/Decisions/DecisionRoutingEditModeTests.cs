using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// Routing consumers to decision endpoints: the capability gate with named refusals, consumer profiles, the
    /// registry adapter, and the provider that composes routing, budgets and replaceable backends.
    /// </summary>
    [TestFixture]
    public sealed class DecisionRoutingEditModeTests
    {
        [Test]
        public void EndpointWithoutTheCapability_IsRefused_WithANamedReason()
        {
            DecisionRouter router = Router(table: DecisionRouteTable.AllTo(endpointId: "chat"),
                DecisionFixtures.Endpoint(id: "chat", protocol: LlmDecisionProtocol.None));

            DecisionRouteResolution route = router.Resolve(consumerId: DecisionConsumers.NpcBrain);

            Assert.IsFalse(condition: route.Ok);
            Assert.AreEqual(expected: LlmErrorCode.RoutingError, actual: route.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityMissing, actual: route.Reason);
            StringAssert.Contains(expected: "chat", actual: route.Message);
        }

        [Test]
        public void EndpointWithTheCapability_Routes()
        {
            DecisionRouter router = Router(table: DecisionRouteTable.AllTo(endpointId: "local"),
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne));

            DecisionRouteResolution route = router.Resolve(consumerId: DecisionConsumers.NpcBrain);

            Assert.IsTrue(condition: route.Ok, message: route.Message);
            Assert.AreEqual(expected: "local", actual: route.Endpoint.EndpointId);
        }

        [Test]
        public void NoMatchingProfile_IsNoRoute()
        {
            DecisionRouteTable table = new()
            {
                Profiles = new List<DecisionRouteProfile> { new() { ConsumerPattern = "npc-*", EndpointId = "local" } }
            };

            DecisionRouteResolution route =
                Router(table: table, DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne))
                    .Resolve(consumerId: DecisionConsumers.Autopilot);

            Assert.AreEqual(expected: DecisionErrorReasons.NoRoute, actual: route.Reason);
        }

        [Test]
        public void UnknownEndpoint_IsEndpointNotFound()
        {
            Assert.AreEqual(expected: DecisionErrorReasons.EndpointNotFound,
                actual: Router(table: DecisionRouteTable.AllTo(endpointId: "missing")).Resolve(consumerId: "x").Reason);
        }

        [Test]
        public void InactiveEndpoint_IsRefused()
        {
            LlmEndpointDescriptor endpoint =
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne);
            endpoint.Active = false;

            Assert.AreEqual(expected: DecisionErrorReasons.EndpointInactive,
                actual: Router(table: DecisionRouteTable.AllTo(endpointId: "local"), endpoint).Resolve(consumerId: "x")
                    .Reason);
        }

        [Test]
        public void LlmUnityEndpoint_IsRefusedAsInvalid_DecisionsAreHttp()
        {
            LlmEndpointDescriptor endpoint =
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne, baseUrl: "");
            endpoint.Kind = LlmEndpointKind.LlmUnity;

            Assert.AreEqual(expected: DecisionErrorReasons.EndpointInvalid,
                actual: Router(table: DecisionRouteTable.AllTo(endpointId: "local"), endpoint).Resolve(consumerId: "x")
                    .Reason);
        }

        [Test]
        public void ConsumerProfiles_ExactBeatsPrefixBeatsWildcard()
        {
            DecisionRouteTable table = new()
            {
                Profiles = new List<DecisionRouteProfile>
                {
                    new() { ConsumerPattern = "*", EndpointId = "remote" },
                    new() { ConsumerPattern = "npc-*", EndpointId = "chat-logprobs" },
                    new() { ConsumerPattern = DecisionConsumers.NpcBrain, EndpointId = "local" }
                }
            };
            DecisionRouter router = Router(table: table,
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                DecisionFixtures.Endpoint(id: "chat-logprobs", protocol: LlmDecisionProtocol.ChatLogprobs),
                DecisionFixtures.Endpoint(id: "remote", protocol: LlmDecisionProtocol.OpenRouter));

            Assert.AreEqual(expected: "local",
                actual: router.Resolve(consumerId: DecisionConsumers.NpcBrain).Endpoint.EndpointId);
            Assert.AreEqual(expected: "chat-logprobs",
                actual: router.Resolve(consumerId: "npc-merchant").Endpoint.EndpointId);
            Assert.AreEqual(expected: "remote",
                actual: router.Resolve(consumerId: DecisionConsumers.Autopilot).Endpoint.EndpointId);
        }

        [Test]
        public void SortOrder_ComesBeforeSpecificity()
        {
            DecisionRouteTable table = new()
            {
                Profiles = new List<DecisionRouteProfile>
                {
                    new() { ConsumerPattern = DecisionConsumers.NpcBrain, EndpointId = "local", SortOrder = 10 },
                    new() { ConsumerPattern = "*", EndpointId = "remote", SortOrder = 0 }
                }
            };
            DecisionRouter router = Router(table: table,
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                DecisionFixtures.Endpoint(id: "remote", protocol: LlmDecisionProtocol.OpenRouter));

            Assert.AreEqual(expected: "remote",
                actual: router.Resolve(consumerId: DecisionConsumers.NpcBrain).Endpoint.EndpointId);
        }

        [Test]
        public void ModelListThatRefutesTheProtocol_IsCapabilityNotAdvertised()
        {
            DecisionRouter router = Router(table: DecisionRouteTable.AllTo(endpointId: "local"),
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne));

            router.RecordCapability(report: new DecisionCapabilityReport
            {
                EndpointId = "local", Reachable = true, ModelListed = true, AdvertisesDecisions = false
            });

            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityNotAdvertised,
                actual: router.Resolve(consumerId: "x").Reason);
        }

        [Test]
        public void UnreachableModelList_ProvesNothing_AndStillRoutes()
        {
            DecisionRouter router = Router(table: DecisionRouteTable.AllTo(endpointId: "local"),
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne));

            router.RecordCapability(report: new DecisionCapabilityReport { EndpointId = "local", Reachable = false });

            Assert.IsTrue(condition: router.Resolve(consumerId: "x").Ok);
        }

        [Test]
        public void ReplaceTable_AppliesToTheNextResolve()
        {
            DecisionRouter router = Router(table: DecisionRouteTable.AllTo(endpointId: "a"),
                DecisionFixtures.Endpoint(id: "a", protocol: LlmDecisionProtocol.SystemOne),
                DecisionFixtures.Endpoint(id: "b", protocol: LlmDecisionProtocol.SystemOne));

            router.ReplaceTable(table: DecisionRouteTable.AllTo(endpointId: "b"));

            Assert.AreEqual(expected: "b", actual: router.Resolve(consumerId: "x").Endpoint.EndpointId);
        }

        [Test]
        public void RegistrySource_ListsHostEndpointsFirst_AndSkipsRemoved()
        {
            FakeEndpointRegistry registry = new();
            registry.Snapshots.Add(item: new LlmEndpointSnapshot
            {
                Descriptor = DecisionFixtures.Endpoint(id: "shared", protocol: LlmDecisionProtocol.None),
                State = LlmEndpointLifecycleState.Ready
            });
            registry.Snapshots.Add(item: new LlmEndpointSnapshot
            {
                Descriptor = DecisionFixtures.Endpoint(id: "gone", protocol: LlmDecisionProtocol.SystemOne),
                State = LlmEndpointLifecycleState.Removed
            });
            StaticDecisionEndpointSource sidecar = new(endpoints: new[]
            {
                DecisionFixtures.Endpoint(id: "shared", protocol: LlmDecisionProtocol.SystemOne)
            });
            DecisionRouter router = new(table: DecisionRouteTable.AllTo(endpointId: "shared"),
                endpoints: new RegistryDecisionEndpointSource(registry: registry, first: sidecar));

            Assert.IsTrue(condition: router.Resolve(consumerId: "x").Ok,
                message: "the host's sidecar entry wins over the chat registry's");
            router.ReplaceTable(table: DecisionRouteTable.AllTo(endpointId: "gone"));
            Assert.AreEqual(expected: DecisionErrorReasons.EndpointNotFound,
                actual: router.Resolve(consumerId: "x").Reason);
        }

        [Test]
        public void RegistrySource_ChatEndpointWithoutTheCapability_IsRefused()
        {
            FakeEndpointRegistry registry = new();
            registry.Snapshots.Add(item: new LlmEndpointSnapshot
            {
                Descriptor = DecisionFixtures.Endpoint(id: "chat", protocol: LlmDecisionProtocol.None),
                State = LlmEndpointLifecycleState.Ready
            });
            DecisionRouter router = new(table: DecisionRouteTable.AllTo(endpointId: "chat"),
                endpoints: new RegistryDecisionEndpointSource(registry: registry));

            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityMissing,
                actual: router.Resolve(consumerId: "x").Reason);
        }

        [Test]
        public async Task Provider_WithAFakeFactory_RoutesTheConsumerToTheFakeBackend()
        {
            ScriptedDecisionClient fake = new();
            RecordingFactory factory = new(client: fake);
            DecisionClientProvider provider = new(
                router: Router(table: DecisionRouteTable.AllTo(endpointId: "local"),
                    DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne)),
                factory: factory, clock: new ManualDecisionClock());

            DecisionResult result = await provider.ForConsumer(consumerId: DecisionConsumers.NpcBrain)
                .DecideAsync(request: new DecisionRequest(state: "s",
                    DecisionQuestion.Choice(id: "q", instructions: "", "a", "b")));

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: fake.Calls);
            Assert.AreEqual(expected: DecisionConsumers.NpcBrain, actual: result.Usage.RoleId);
            Assert.AreEqual(expected: 1, actual: factory.Created.Count);
        }

        [Test]
        public async Task Provider_RoutingRefusal_NeverBuildsABackend()
        {
            RecordingFactory factory = new(client: new ScriptedDecisionClient());
            DecisionClientProvider provider = new(
                router: Router(table: DecisionRouteTable.AllTo(endpointId: "chat"),
                    DecisionFixtures.Endpoint(id: "chat", protocol: LlmDecisionProtocol.None)),
                factory: factory, clock: new ManualDecisionClock());

            DecisionResult result = await provider.ForConsumer(consumerId: "x")
                .DecideAsync(request: new DecisionRequest(state: "s",
                    DecisionQuestion.YesNo(id: "q", instructions: "a")));

            Assert.AreEqual(expected: LlmErrorCode.RoutingError, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityMissing, actual: result.ErrorReason);
            Assert.AreEqual(expected: 0, actual: factory.Created.Count);
        }

        [Test]
        public async Task Provider_ReusesTheBackend_UntilTheDescriptorChanges()
        {
            LlmEndpointDescriptor endpoint =
                DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne);
            RecordingFactory factory = new(client: new ScriptedDecisionClient());
            DecisionClientProvider provider = new(
                router: Router(table: DecisionRouteTable.AllTo(endpointId: "local"), endpoint), factory: factory,
                clock: new ManualDecisionClock());
            IDecisionClient client = provider.ForConsumer(consumerId: "x");
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"));

            await client.DecideAsync(request: request);
            await client.DecideAsync(request: request);
            endpoint.Model = "d1-2B-Q8_0";
            await client.DecideAsync(request: request);

            Assert.AreEqual(expected: 2, actual: factory.Created.Count);
            Assert.AreSame(expected: client, actual: provider.ForConsumer(consumerId: "x"));
        }

        [Test]
        public async Task Provider_AppliesTheRouteBudget_PerConsumer()
        {
            DecisionRouteTable table = DecisionRouteTable.AllTo(endpointId: "local",
                budget: new DecisionBudget { MaxCallsPerSecond = 1, MaxInFlight = 0, DeadlineMilliseconds = 0 });
            DecisionClientProvider provider = new(
                router: Router(table: table,
                    DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne)),
                factory: new RecordingFactory(client: new ScriptedDecisionClient()), clock: new ManualDecisionClock());
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"));

            DecisionResult npcFirst = await provider.ForConsumer(consumerId: "npc-1").DecideAsync(request: request);
            DecisionResult npcSecond = await provider.ForConsumer(consumerId: "npc-1").DecideAsync(request: request);
            DecisionResult otherNpc = await provider.ForConsumer(consumerId: "npc-2").DecideAsync(request: request);

            Assert.IsTrue(condition: npcFirst.Ok);
            Assert.AreEqual(expected: DecisionErrorReasons.RateBudgetExceeded, actual: npcSecond.ErrorReason);
            Assert.IsTrue(condition: otherNpc.Ok, message: "each consumer has its own counters");
        }

#if COREAI_LLM
        [TestCase(arg1: LlmDecisionProtocol.SystemOne, arg2: typeof(SystemOneHttpDecisionClient))]
        [TestCase(arg1: LlmDecisionProtocol.OpenRouter, arg2: typeof(OpenRouterDecisionClient))]
        [TestCase(arg1: LlmDecisionProtocol.ChatLogprobs, arg2: typeof(LogprobDecisionClient))]
        [TestCase(arg1: LlmDecisionProtocol.None, arg2: typeof(UnavailableDecisionClient))]
        public void DefaultFactory_PicksTheBackendFromTheProtocol(LlmDecisionProtocol protocol, Type expected)
        {
            DecisionClientFactory factory = new(transport: new RecordingTransport());

            Assert.IsInstanceOf(expected: expected,
                actual: factory.Create(endpoint: DecisionFixtures.Endpoint(id: "e", protocol: protocol)));
        }
#endif

        private static DecisionRouter Router(DecisionRouteTable table, params LlmEndpointDescriptor[] endpoints)
        {
            return new DecisionRouter(table: table, endpoints: new StaticDecisionEndpointSource(endpoints: endpoints));
        }

        private sealed class RecordingFactory : IDecisionClientFactory
        {
            private readonly IDecisionClient _client;

            public RecordingFactory(IDecisionClient client)
            {
                _client = client;
            }

            public List<LlmEndpointDescriptor> Created { get; } = new();

            public IDecisionClient Create(LlmEndpointDescriptor endpoint)
            {
                Created.Add(item: endpoint);
                return _client;
            }
        }

        internal sealed class FakeEndpointRegistry : ILlmEndpointRegistry
        {
            public event Action Changed
            {
                add { }
                remove { }
            }

            public List<LlmEndpointSnapshot> Snapshots { get; } = new();

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                return Snapshots;
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                return Array.Empty<LlmRuntimeProfile>();
            }

            public Task<LlmEndpointSnapshot> AddOrUpdateEndpointAsync(LlmEndpointDescriptor descriptor,
                string sessionApiKey = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public Task<LlmEndpointSnapshot> SetEndpointActiveAsync(string endpointId, bool active,
                bool keepWarm = false, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public Task<bool> RemoveEndpointAsync(string endpointId,
                LlmEndpointRemovalMode mode = LlmEndpointRemovalMode.Drain, string replacementEndpointId = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void AddOrUpdateProfile(LlmRuntimeProfile profile)
            {
                throw new NotSupportedException();
            }

            public bool RemoveProfile(string profileId, string replacementProfileId = null)
            {
                throw new NotSupportedException();
            }

            public void AssignRoleProfile(string rolePattern, string profileId, int sortOrder = 0)
            {
                throw new NotSupportedException();
            }

            public bool ClearRoleProfile(string rolePattern)
            {
                throw new NotSupportedException();
            }

            public string GetRoleProfile(string roleId)
            {
                return "";
            }
        }
    }
}
