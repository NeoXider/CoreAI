using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.PlayMode.FastNoLlm.Npc
{
    /// <summary>
    /// Three villagers in a running scene, over the real orchestrator and queue with a scripted provider: each answers
    /// the player who named it, within the world's call budget, in the chat sink and in a UI Toolkit bubble placed
    /// over its head; a line naming nobody, or naming a villager out of range, gets no answer.
    /// </summary>
    public sealed class NpcVillagersPlayModeTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.Destroy(obj: created);

            _created.Clear();
        }

        [UnityTest]
        public IEnumerator ThreeVillagers_AnswerTheRightSpeaker_InTheChatAndInBubbles()
        {
            Camera camera = new GameObject(name: "NpcTestCamera").AddComponent<Camera>();
            _created.Add(item: camera.gameObject);
            camera.transform.position = new Vector3(x: 0f, y: 1.6f, z: -8f);
            camera.transform.LookAt(worldPosition: new Vector3(x: 0f, y: 1.6f, z: 0f));
            Transform bob = Villager(name: "Bob", position: new Vector3(x: -3f, y: 0f, z: 0f));
            Transform alice = Villager(name: "Alice", position: new Vector3(x: 0f, y: 0f, z: 0f));
            Transform carl = Villager(name: "Carl", position: new Vector3(x: 3f, y: 0f, z: 0f));

            EchoProvider provider = new();
            using QueuedAiOrchestrator queue = CreateQueue(provider: provider);
            NpcSpeechBubbleBoard board = new(options: null, clock: new UnityNpcClock());
            NpcSpeechAnchorRegistry anchors = new();
            RecordingChat chat = new();
            CompositeNpcSpeechSink sinks = new(sinks: new INpcSpeechSink[]
                { new ChatOverlayNpcSpeechSink(messages: chat), board });
            using NpcDirector director = new(orchestrator: queue, sink: sinks,
                options: new NpcDirectorOptions { MaxCallsPerMinute = 3 },
                clock: new UnityNpcClock());
            List<NpcSaid> said = new();
            director.NpcSaid += s => said.Add(item: s);
            AddVillager(director: director, anchors: anchors, id: "bob", name: "Bob", body: bob);
            AddVillager(director: director, anchors: anchors, id: "alice", name: "Alice", body: alice);
            AddVillager(director: director, anchors: anchors, id: "carl", name: "Carl", body: carl);
            CoreAiNpcSettings settings = new() { HearChat = false, Camera = camera };
            using CoreAiNpcEntryPoint entry = new(director: director, board: board,
                view: new NpcSpeechBubbleView(board: board, anchors: anchors), settings: settings);
            entry.Start();
            yield return null;

            NpcPosition near = new(x: 0d, y: 0d, z: -2d);
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p-bob", speakerName: "Steve", text: "Bob, any bread?",
                speakerPosition: near));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p-alice", speakerName: "Anna",
                text: "Alice, how is the farm?", speakerPosition: near));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p-carl", speakerName: "Ivan",
                text: "Carl, sharpen my axe", speakerPosition: near));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p-none", speakerName: "Zoe", text: "what a lovely day",
                speakerPosition: near));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p-far", speakerName: "Max", text: "Bob, can you hear me?",
                speakerPosition: new NpcPosition(x: 0d, y: 0d, z: 500d)));

            int maxVisible = 0;
            for (int frame = 0; frame < 600 && said.Count < 3; frame++)
            {
                entry.Tick();
                maxVisible = Mathf.Max(a: maxVisible, b: entry.View.VisibleCount);
                yield return null;
            }

            for (int frame = 0; frame < 5; frame++)
            {
                entry.Tick();
                maxVisible = Mathf.Max(a: maxVisible, b: entry.View.VisibleCount);
                yield return null;
            }

            Assert.AreEqual(expected: 3, actual: said.Count,
                message: "Exactly the three named, in-range villagers answered.");
            Assert.AreEqual(expected: 3, actual: provider.NpcCalls,
                message: "One model call per answered line, within the budget of 3.");
            AssertAnswered(said: said, npcId: "bob", speakerId: "p-bob");
            AssertAnswered(said: said, npcId: "alice", speakerId: "p-alice");
            AssertAnswered(said: said, npcId: "carl", speakerId: "p-carl");
            Assert.AreEqual(expected: 3, actual: chat.Lines.Count);
            Assert.AreEqual(expected: 3, actual: maxVisible, message: "Each villager showed its bubble.");
            Assert.IsTrue(condition: entry.View.TryGetElement(npcId: "alice", element: out VisualElement aliceBubble));
            // WHY: panel/layout assertions need a graphics device; speaker routing and the budget run headlessly.
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                Assert.IsNotNull(anObject: entry.Surface?.Root?.panel,
                    message: "The bubbles live on a runtime UI Toolkit panel.");
                Assert.Greater(arg1: aliceBubble.resolvedStyle.left, arg2: 0f,
                    message: "The bubble was placed over its villager.");
            }
        }

        private Transform Villager(string name, Vector3 position)
        {
            GameObject villager = GameObject.CreatePrimitive(type: PrimitiveType.Capsule);
            villager.name = name;
            villager.transform.position = position + Vector3.up;
            _created.Add(item: villager);
            return villager.transform;
        }

        private static void AddVillager(NpcDirector director, NpcSpeechAnchorRegistry anchors, string id, string name,
            Transform body)
        {
            director.Add(definition: new NpcAgentDefinition
            {
                Persona = new NpcPersona
                    { Id = id, DisplayName = name, PromptFragment = name + " lives in the village." },
                Budget = new NpcBudget { CooldownSeconds = 0d },
                PositionSource = () => new NpcPosition(x: body.position.x, y: 0d, z: body.position.z)
            });
            anchors.Register(npcId: id, () =>
            {
                Vector3 head = body.position + Vector3.up * 1.4f;
                return new NpcPosition(x: head.x, y: head.y, z: head.z);
            });
        }

        private static void AssertAnswered(List<NpcSaid> said, string npcId, string speakerId)
        {
            foreach (NpcSaid line in said)
                if (line.NpcId == npcId)
                {
                    Assert.AreEqual(expected: speakerId, actual: line.SpeakerId,
                        message: npcId + " answered the wrong speaker.");
                    Assert.IsFalse(condition: line.IsFallback);
                    return;
                }

            Assert.Fail(message: npcId + " did not answer.");
        }

        private static QueuedAiOrchestrator CreateQueue(ILlmClient provider)
        {
            AiOrchestrator inner = new(
                authority: new SoloAuthorityHost(),
                llm: provider,
                commandSink: new NullCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(systemPrompts: new Prompts(), userTemplates: new Templates(),
                    luaScriptVersions: null),
                memoryStore: new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(),
                    scopeProvider: new DefaultAgentMemoryScopeProvider()),
                memoryPolicy: new AgentMemoryPolicy(),
                structuredPolicy: null,
                metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "player-1"));
            return new QueuedAiOrchestrator(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });
        }

        private sealed class EchoProvider : ILlmClient
        {
            private int _npcCalls;

            public int NpcCalls => Volatile.Read(location: ref _npcCalls);

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(
                    result: new LlmCompletionResult { Ok = true, Content = Answer(request: request) });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                string answer = Answer(request: request);
                await Task.Yield();
                yield return new LlmStreamChunk { Text = answer.Substring(startIndex: 0, length: answer.Length / 2) };
                await Task.Yield();
                yield return new LlmStreamChunk { Text = answer.Substring(startIndex: answer.Length / 2) };
                yield return new LlmStreamChunk { IsDone = true };
            }

            private string Answer(LlmCompletionRequest request)
            {
                if (request.AgentRoleId == BuiltInAgentRoleIds.AiNpc) Interlocked.Increment(location: ref _npcCalls);

                return "Good day to you, friend.";
            }
        }

        private sealed class RecordingChat : ChatOverlay.IChatOverlayMessages
        {
            public readonly List<string> Lines = new();

            public void PostSystemMessage(string text)
            {
                Lines.Add(item: text);
            }

            public void PostMessage(string speaker, string text,
                ChatOverlay.ChatFeedLineKind kind = ChatOverlay.ChatFeedLineKind.System)
            {
                lock (Lines)
                {
                    Lines.Add(item: speaker + ": " + text);
                }
            }
        }

        private sealed class Prompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "You are " + roleId + ".";
                return true;
            }
        }

        private sealed class Templates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class NullCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
