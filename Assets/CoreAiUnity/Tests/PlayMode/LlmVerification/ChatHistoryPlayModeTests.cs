using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Session;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// PlayMode check that a persisted chat history (PersistentChatHistoryBetweenSessions = true) written
    /// by one orchestrator/store pair is replayed by a fresh pair over the same GUID-owned directory.
    /// </summary>
    public sealed class ChatHistoryPlayModeTests
    {
        private string _ownedRoot;
        private string _ownedDirectoryName;

        private sealed class ListSink : IAiGameCommandSink
        {
            public readonly List<ApplyAiGameCommand> Items = new();

            public void Publish(ApplyAiGameCommand command)
            {
                Items.Add(item: command);
            }
        }

        [SetUp]
        public void Setup()
        {
            _ownedRoot = null;
            _ownedDirectoryName = "CoreAI-chat-history-" + Guid.NewGuid().ToString(format: "N");
            string directory =
                Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(), path2: _ownedDirectoryName));
            Assert.IsFalse(condition: Directory.Exists(path: directory),
                message: "The owned test directory must not already exist.");
            Directory.CreateDirectory(path: directory);
            _ownedRoot = directory;
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(value: _ownedRoot) && Directory.Exists(path: _ownedRoot))
            {
                Assert.AreEqual(
                    expected: Path.GetFullPath(
                        path: Path.Combine(path1: Path.GetTempPath(), path2: _ownedDirectoryName)), actual: _ownedRoot,
                    message: "Cleanup may remove only this test's GUID-owned temporary directory.");
                Assert.IsFalse(condition: (File.GetAttributes(path: _ownedRoot) & FileAttributes.ReparsePoint) != 0,
                    message: "Cleanup refuses a redirected temporary directory.");
                Directory.Delete(path: _ownedRoot, recursive: true);
            }

            _ownedRoot = null;
        }

        [UnityTest]
        [Timeout(timeout: 300000)]
        public IEnumerator ChatHistory_PersistentBetweenSessions_Works()
        {
            Debug.Log(message: "[ChatHistory] TEST 1: Persistent Context Across Restarts");

            // Persistent chat transcript only — no MemoryTool and no live model. This test is about
            // deterministic disk persistence/replay; live LLM behavior is covered by focused LLM suites.
            AgentConfig chatAgent = new AgentBuilder(roleId: "TestPersistentChatAgent")
                .WithSystemPrompt(
                    prompt: "You are a helpful assistant. Keep answers brief. " +
                            "When asked about earlier messages in this conversation, answer from the dialogue you already have in context.")
                .WithChatHistory(contextWindowTokens: 8192, persistBetweenSessions: true)
                .WithMode(mode: AgentMode.ChatOnly)
                .Build();

            Debug.Log(message: "[ChatHistory] STEP 1: Sending first message...");

            using FileAgentMemoryStore store1 = new(rootDirectory: _ownedRoot);
            AgentMemoryPolicy policy1 = new();
            chatAgent.ApplyToPolicy(policy: policy1);
            PersistedHistoryStubLlmClient llm1 = new(response: "I will remember Pineapple.");

            AiOrchestrator orch1 = new(
                authority: new SoloAuthorityHost(),
                llm: llm1,
                commandSink: new ListSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(
                    systemPrompts: new CustomAgentPromptProvider(p: chatAgent.SystemPrompt),
                    userTemplates: new NoAgentUserPromptTemplateProvider(),
                    luaScriptVersions: new NullLuaScriptVersionStore()),
                memoryStore: store1, memoryPolicy: policy1, structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "chat-history-first-test"));

            Task t1 = orch1.RunTaskAsync(task: new AiTaskRequest
                { RoleId = chatAgent.RoleId, Hint = "Hello! My secret word is 'Pineapple'." });
            yield return PlayModeTestAwait.WaitTask(task: t1, timeoutSeconds: 5f, operationName: "chat history part 1");

            ChatMessage[] history1 = store1.GetChatHistory(roleId: chatAgent.RoleId);
            Assert.GreaterOrEqual(arg1: history1.Length, arg2: 2,
                message: "History should contain at least 2 messages (user + assistant)");
            bool foundSecret = false;
            foreach (ChatMessage m in history1)
                if (m.Content.Contains(value: "Pineapple"))
                    foundSecret = true;

            Assert.IsTrue(condition: foundSecret,
                message: "The secret word should be preserved in memory store history.");

            Debug.Log(message: "[ChatHistory] STEP 2: Restarting game (creating new orchestrator/store)...");

            using FileAgentMemoryStore store2 = new(rootDirectory: _ownedRoot);
            AgentMemoryPolicy policy2 = new();
            chatAgent.ApplyToPolicy(policy: policy2);
            PersistedHistoryStubLlmClient llm2 = new(response: "Your secret word was Pineapple.");

            AiOrchestrator orch2 = new(
                authority: new SoloAuthorityHost(),
                llm: llm2,
                commandSink: new ListSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(
                    systemPrompts: new CustomAgentPromptProvider(p: chatAgent.SystemPrompt),
                    userTemplates: new NoAgentUserPromptTemplateProvider(),
                    luaScriptVersions: new NullLuaScriptVersionStore()),
                memoryStore: store2, memoryPolicy: policy2, structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "chat-history-second-test"));

            Task t2 = orch2.RunTaskAsync(task: new AiTaskRequest
                { RoleId = chatAgent.RoleId, Hint = "What was my secret word?" });
            yield return PlayModeTestAwait.WaitTask(task: t2, timeoutSeconds: 5f, operationName: "chat history part 2");

            Assert.IsTrue(condition: llm2.LastRequestContainsHistory(value: "Pineapple"),
                message: "The restarted orchestrator should replay persisted chat history to the LLM request.");

            string response2 = llm2.LastContent ?? "";
            Debug.Log(message: $"[ChatHistory] Final Response: {response2}");

            Assert.IsTrue(
                condition: response2.Contains(value: "Pineapple", comparisonType: StringComparison.OrdinalIgnoreCase),
                message: $"Agent did not remember the secret word. Response was: {response2}");

            Debug.Log(message: "[ChatHistory] TEST PASSED");
        }

        private sealed class PersistedHistoryStubLlmClient : ILlmClient
        {
            private readonly string _response;
            private IList<Microsoft.Extensions.AI.ChatMessage> _lastChatHistory;
            public string LastContent;

            public PersistedHistoryStubLlmClient(string response)
            {
                _response = response;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                _lastChatHistory = request.ChatHistory;
                LastContent = _response;
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = _response
                });
            }

            public bool LastRequestContainsHistory(string value)
            {
                if (_lastChatHistory == null) return false;

                foreach (Microsoft.Extensions.AI.ChatMessage message in _lastChatHistory)
                    if ((message.Text ?? string.Empty).Contains(value: value,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        return true;

                return false;
            }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }
        }

        private sealed class CustomAgentPromptProvider : IAgentSystemPromptProvider
        {
            private readonly string _p;

            public CustomAgentPromptProvider(string p)
            {
                _p = p;
            }

            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = _p;
                return !string.IsNullOrEmpty(value: prompt);
            }
        }
    }
}
