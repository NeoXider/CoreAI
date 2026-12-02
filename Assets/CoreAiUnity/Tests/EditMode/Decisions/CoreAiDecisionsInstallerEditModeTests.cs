using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The decision block's composition: every service registers and resolves, a host registration made first wins
    /// (the replace-with-fake proof), the local preset routes every consumer to a System One sidecar, and the chat
    /// registry's endpoints are routed only when they declare a decision protocol.
    /// </summary>
    public sealed class CoreAiDecisionsInstallerEditModeTests
    {
        [Test]
        public void Installer_RegistersEveryBlock()
        {
            ContainerBuilder builder = new();

            builder.RegisterCoreAiDecisions(settings: CoreAiDecisionSettings.LocalLlamaServer());
            using IObjectResolver container = builder.Build();

            Assert.IsNotNull(anObject: container.Resolve<IDecisionClock>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionEndpointSource>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionRouter>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionClientFactory>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionHttpGet>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionCapabilityProbe>());
            Assert.IsNotNull(anObject: container.Resolve<IDecisionClientProvider>());
            Assert.IsInstanceOf<InMemoryDecisionTraceSink>(actual: container.Resolve<IDecisionTraceSink>());
            Assert.AreSame(expected: container.Resolve<IDecisionRouter>(), actual: container.Resolve<DecisionRouter>());
#if COREAI_LLM
            Assert.IsInstanceOf<DecisionClientFactory>(actual: container.Resolve<IDecisionClientFactory>());
#else
            Assert.IsInstanceOf<UnavailableDecisionClientFactory>(container.Resolve<IDecisionClientFactory>());
#endif
        }

        [Test]
        public void LocalPreset_RoutesEveryConsumerToTheSystemOneSidecar()
        {
            ContainerBuilder builder = new();
            builder.RegisterCoreAiDecisions(settings: CoreAiDecisionSettings.LocalLlamaServer());
            using IObjectResolver container = builder.Build();

            DecisionRouteResolution npc = container.Resolve<IDecisionRouter>()
                .Resolve(consumerId: DecisionConsumers.NpcBrain);
            DecisionRouteResolution autopilot =
                container.Resolve<IDecisionRouter>().Resolve(consumerId: DecisionConsumers.Autopilot);

            Assert.IsTrue(condition: npc.Ok, message: npc.Message);
            Assert.IsTrue(condition: autopilot.Ok, message: autopilot.Message);
            Assert.AreEqual(expected: CoreAiDecisionSettings.LocalEndpointId, actual: npc.Endpoint.EndpointId);
            Assert.AreEqual(expected: LlmDecisionProtocol.SystemOne, actual: npc.Endpoint.DecisionProtocol);
            Assert.AreEqual(expected: "http://127.0.0.1:8080/v1/systemone",
                actual: SystemOneWire.BuildUrl(baseUrl: npc.Endpoint.BaseUrl));
        }

        [Test]
        public void NoSettings_RefusesEveryConsumerWithNoRoute()
        {
            ContainerBuilder builder = new();
            builder.RegisterCoreAiDecisions();
            using IObjectResolver container = builder.Build();

            Assert.AreEqual(expected: DecisionErrorReasons.NoRoute,
                actual: container.Resolve<IDecisionRouter>().Resolve(consumerId: DecisionConsumers.NpcBrain).Reason);
        }

        [Test]
        public async Task HostRegistrationsMadeFirst_Win_AndTheProviderUsesThem()
        {
            FakeDecisionClient fake = new();
            FakeFactory factory = new(client: fake);
            ContainerBuilder builder = new();
            builder.RegisterInstance<IDecisionClientFactory>(instance: factory);
            builder.RegisterInstance<IDecisionTraceSink>(instance: new NullDecisionTraceSink());

            builder.RegisterCoreAiDecisions(settings: CoreAiDecisionSettings.LocalLlamaServer());
            using IObjectResolver container = builder.Build();
            DecisionResult result = await container.Resolve<IDecisionClientProvider>()
                .ForConsumer(consumerId: DecisionConsumers.NpcBrain)
                .DecideAsync(request: new DecisionRequest(state: "s",
                    DecisionQuestion.Choice(id: "action", instructions: "pick", "attack", "flee")));

            Assert.AreSame(expected: factory, actual: container.Resolve<IDecisionClientFactory>());
            Assert.IsInstanceOf<NullDecisionTraceSink>(actual: container.Resolve<IDecisionTraceSink>());
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: 1, actual: fake.Calls);
            Assert.AreEqual(expected: CoreAiDecisionSettings.LocalEndpointId,
                actual: factory.Created[index: 0].EndpointId);
        }

        [Test]
        public void RegistryEndpoint_WithTheProtocol_Routes_AndTheChatOneIsRefused()
        {
            FakeRegistry registry = new();
            LlmEndpointDescriptor chat = new()
            {
                EndpointId = "chat", Kind = LlmEndpointKind.HttpOpenAi, BaseUrl = "https://openrouter.ai/api/v1",
                Model = "openai/gpt-4o-mini"
            };
            LlmEndpointDescriptor jev = new()
            {
                EndpointId = "jev", Kind = LlmEndpointKind.HttpOpenAi, BaseUrl = "https://openrouter.ai/api/v1",
                Model = "typesafe/jev-1.14", DecisionProtocol = LlmDecisionProtocol.OpenRouter
            };
            registry.Snapshots.Add(item: new LlmEndpointSnapshot
                { Descriptor = chat, State = LlmEndpointLifecycleState.Ready });
            registry.Snapshots.Add(
                item: new LlmEndpointSnapshot { Descriptor = jev, State = LlmEndpointLifecycleState.Ready });
            CoreAiDecisionSettings settings = new()
            {
                Routes = new DecisionRouteTable
                {
                    Profiles = new List<DecisionRouteProfile>
                    {
                        new() { ConsumerPattern = DecisionConsumers.NpcBrain, EndpointId = "jev" },
                        new() { ConsumerPattern = DecisionConsumers.Autopilot, EndpointId = "chat" }
                    }
                }
            };
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILlmEndpointRegistry>(instance: registry);

            builder.RegisterCoreAiDecisions(settings: settings);
            using IObjectResolver container = builder.Build();
            IDecisionRouter router = container.Resolve<IDecisionRouter>();

            Assert.IsTrue(condition: router.Resolve(consumerId: DecisionConsumers.NpcBrain).Ok);
            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityMissing,
                actual: router.Resolve(consumerId: DecisionConsumers.Autopilot).Reason);
        }

        [Test]
        public void IncludeRegistryEndpointsOff_IgnoresTheRegistry()
        {
            FakeRegistry registry = new();
            registry.Snapshots.Add(item: new LlmEndpointSnapshot
            {
                Descriptor = new LlmEndpointDescriptor
                {
                    EndpointId = "jev", Kind = LlmEndpointKind.HttpOpenAi, BaseUrl = "https://openrouter.ai/api/v1",
                    Model = "typesafe/jev-1.14", DecisionProtocol = LlmDecisionProtocol.OpenRouter
                },
                State = LlmEndpointLifecycleState.Ready
            });
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILlmEndpointRegistry>(instance: registry);

            builder.RegisterCoreAiDecisions(settings: new CoreAiDecisionSettings
            {
                Routes = DecisionRouteTable.AllTo(endpointId: "jev"), IncludeRegistryEndpoints = false
            });
            using IObjectResolver container = builder.Build();

            Assert.AreEqual(expected: DecisionErrorReasons.EndpointNotFound,
                actual: container.Resolve<IDecisionRouter>().Resolve(consumerId: DecisionConsumers.NpcBrain).Reason);
        }

        private sealed class FakeDecisionClient : IDecisionClient
        {
            public int Calls { get; private set; }

            public Task<DecisionResult> DecideAsync(DecisionRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                DecisionQuestion question = request.Questions[index: 0];
                DecisionAnswer answer = new(questionId: question.Id, kind: question.Kind,
                    optionIds: new[] { "attack", "flee" }, probabilities: new[] { 0.2, 0.8 },
                    chosenIndex: 1,
                    confidence: 0.8, calibrated: true);
                return Task.FromResult(result: DecisionResult.Success(answers: new[] { answer },
                    usage: new LlmUsageRecord(), model: "fake", backend: "fake"));
            }
        }

        private sealed class FakeFactory : IDecisionClientFactory
        {
            private readonly IDecisionClient _client;

            public FakeFactory(IDecisionClient client)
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

        private sealed class FakeRegistry : ILlmEndpointRegistry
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
