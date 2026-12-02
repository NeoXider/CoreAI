using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Flagship product scenario: an agent switches to another API endpoint mid-conversation and
    /// keeps its history, while routing metadata (profile id, context window) follows the new
    /// endpoint. Uses the real registry + routing client + orchestrator, with fake endpoint clients.
    /// </summary>
    [TestFixture]
    public sealed class LlmEndpointSwitchFlagshipEditModeTests
    {
        private sealed class CapturingClient : ILlmClient
        {
            private readonly string _reply;

            public CapturingClient(string reply, bool nativeTools)
            {
                _reply = reply;
                SupportsNativeToolCalling = nativeTools;
            }

            public bool SupportsNativeToolCalling { get; }
            public List<LlmCompletionRequest> Requests { get; } = new();
            public LlmCompletionRequest LastRequest => Requests.Count > 0 ? Requests[^1] : null;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _reply });
            }
        }

        private sealed class PerEndpointFactory : ILlmEndpointClientFactory
        {
            private readonly Dictionary<string, ILlmClient> _clients;

            public PerEndpointFactory(Dictionary<string, ILlmClient> clients)
            {
                _clients = clients;
            }

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = _clients[key: descriptor.EndpointId],
                    Mode = LlmExecutionMode.ClientOwnedApi
                });
            }
        }

        private sealed class MemoryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState State { get; private set; } = new();

            public LlmEndpointRegistryState Load() => State;

            public void Save(LlmEndpointRegistryState state) => State = state;
        }

        private sealed class HistoryMemoryStore : IAgentMemoryStore
        {
            private readonly List<ChatMessage> _history = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Clear();
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                _history.Add(item: new ChatMessage { Role = role, Content = content });
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return _history.ToArray();
            }
        }

        private sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class TestSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.7f;
            public int ContextWindowTokens => 32768;
            public int MaxLlmRequestRetries => 1;
            public int MaxContextOverflowRetries => 3;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public string UniversalSystemPromptPrefix => "";
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public int MaxLuaRepairRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
        }

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private CoreAISettingsAsset _registrySettings;

        [SetUp]
        public void SetUp()
        {
            _registrySettings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(obj: _registrySettings);
        }

        [Test]
        public void VisionFingerprint_ChangesForAReplacementAtTheSameLocalPath()
        {
            string path = System.IO.Path.GetTempFileName();
            try
            {
                byte[] bytes = new byte[8192];
                System.IO.File.WriteAllBytes(path: path, bytes: bytes);
                DateTime stamp = System.IO.File.GetLastWriteTimeUtc(path: path);
                string before = LlmEndpointClientFactory.FingerprintLocalModel(path: path);
                bytes[4096] = 1;
                System.IO.File.WriteAllBytes(path: path, bytes: bytes);
                System.IO.File.SetLastWriteTimeUtc(path: path, lastWriteTimeUtc: stamp);
                Assert.AreNotEqual(expected: before, actual: LlmEndpointClientFactory.FingerprintLocalModel(path: path));
            }
            finally
            {
                System.IO.File.Delete(path: path);
            }
        }

        [Test]
        public async Task DetectVision_ProbesOnlyTheSelectedEndpointAndPersistsItsEvidence()
        {
            CapturingClient endpointA = new(reply: "default", nativeTools: false);
            CapturingClient endpointB = new(reply: "green blue", nativeTools: true);
            MemoryStore store = new();
            using LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance,
                settings: _registrySettings, memoryStore: null, persistenceStore: store,
                endpointClientFactory: new PerEndpointFactory(clients: new Dictionary<string, ILlmClient>
                {
                    ["endpoint-a"] = endpointA,
                    ["endpoint-b"] = endpointB
                }));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a", contextWindowTokens: 8192));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-b", contextWindowTokens: 8192));
            registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.SmartChat, profileId: "endpoint-a");

            Assert.AreEqual(expected: true, actual: await registry.DetectEndpointVisionAsync(endpointId: "endpoint-b",
                cancellationToken: CancellationToken.None));
            Assert.AreEqual(expected: true, actual: await registry.DetectEndpointVisionAsync(endpointId: "endpoint-b",
                cancellationToken: CancellationToken.None));
            Assert.AreEqual(expected: 0, actual: endpointA.Requests.Count);
            Assert.AreEqual(expected: 1, actual: endpointB.Requests.Count);

            foreach (LlmEndpointDescriptor descriptor in store.State.Endpoints)
                Assert.AreEqual(expected: descriptor.EndpointId == "endpoint-b" ? (bool?)true : null,
                    actual: descriptor.ResolveVision());
        }

        [Test]
        public async Task MidConversationEndpointSwitch_PreservesHistoryAndFollowsTheNewEndpoint()
        {
            CapturingClient endpointA = new(reply: "Understood: velvet.", nativeTools: false);
            CapturingClient endpointB = new(reply: "The code word is velvet.", nativeTools: true);
            LlmClientRegistry registry = new(
                logger: GameLoggerUnscopedFallback.Instance,
                settings: _registrySettings,
                memoryStore: null,
                persistenceStore: new MemoryStore(),
                endpointClientFactory: new PerEndpointFactory(clients: new Dictionary<string, ILlmClient>
                {
                    [key: "endpoint-a"] = endpointA,
                    [key: "endpoint-b"] = endpointB
                }));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a",
                contextWindowTokens: 128000));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-b",
                contextWindowTokens: 8192));
            registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.Agent, profileId: "endpoint-a");

            RoutingLlmClient routing = new(registry: registry);
            AgentMemoryPolicy policy = new();
            TestSettings settings = new();
            HistoryMemoryStore memory = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: routing, commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "endpoint-switch-test"));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "Remember the code word: velvet.",
                SourceTag = "Chat"
            });
            Assert.AreEqual(expected: 1, actual: endpointA.Requests.Count, message: "Turn 1 must reach endpoint A.");
            Assert.AreEqual(expected: 0, actual: endpointB.Requests.Count);

            // The switch: same agent, same conversation, new endpoint.
            registry.AssignRoleProfile(rolePattern: BuiltInAgentRoleIds.Agent, profileId: "endpoint-b");

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "What was the code word?",
                SourceTag = "Chat"
            });

            Assert.AreEqual(expected: 1, actual: endpointA.Requests.Count,
                message: "Turn 2 must not reach the old endpoint.");
            Assert.AreEqual(expected: 1, actual: endpointB.Requests.Count,
                message: "Turn 2 must reach the newly routed endpoint.");
            LlmCompletionRequest turn2 = endpointB.LastRequest;
            Assert.IsNotNull(anObject: turn2.ChatHistory, message: "History must survive the endpoint switch.");
            string history = string.Join(separator: "\n", values: turn2.ChatHistory.Select(m => m.Text ?? ""));
            StringAssert.Contains(expected: "velvet", actual: history,
                message: "The new endpoint must see the conversation held on the old endpoint.");
            StringAssert.Contains(expected: "Understood: velvet.", actual: history,
                message: "The old endpoint's reply must be part of the carried-over history.");
            Assert.AreEqual(expected: "endpoint-b", actual: turn2.RoutingProfileId,
                message: "The request must be annotated with the effective new profile.");
            Assert.AreEqual(expected: 8192, actual: turn2.ContextWindowTokens,
                message: "Routing metadata must report the new endpoint's context window.");
            Assert.IsTrue(
                condition: routing.SupportsNativeToolCallingForRole(agentRoleId: BuiltInAgentRoleIds.Agent,
                    routingProfileId: ""),
                message: "Tool strategy must follow the new endpoint after the switch.");

            registry.Dispose();
        }

        private static LlmEndpointDescriptor Descriptor(string id, int contextWindowTokens)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = id,
                DisplayName = id,
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://example.test/v1",
                Model = "test",
                Active = true,
                ContextWindowTokens = contextWindowTokens
            };
        }
    }
}
