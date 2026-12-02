using System;
using System.IO;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.AiMemory;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The one orchestrator history test that needs the engine: <see cref="FileAgentMemoryStore"/> is a
    /// CoreAiUnity type using a GUID-owned temporary directory here. Everything else about the
    /// orchestrator's history lives in <see cref="AiOrchestratorHistoryEditModeTests"/>, which is linked into
    /// the portable test project and must stay engine-free.
    /// </summary>
    [TestFixture]
    public sealed class AiOrchestratorHistoryFileStoreEditModeTests
    {
        [Test]
        public async Task RunTaskAsync_WithFileStore_AndPersistChatHistory_WritesDiskReadableByNewStore()
        {
            string roleId = "EditMode_OrchPersist_" + Guid.NewGuid().ToString(format: "N");
            string ownedDirectoryName = "CoreAI-orchestrator-history-" + Guid.NewGuid().ToString(format: "N");
            string directory =
                Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(), path2: ownedDirectoryName));
            Assert.IsFalse(condition: Directory.Exists(path: directory),
                message: "The owned test directory must not already exist.");
            Directory.CreateDirectory(path: directory);

            try
            {
                using FileAgentMemoryStore store1 = new(rootDirectory: directory);
                AgentMemoryPolicy policy = new();
                policy.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: 8192, persist: true,
                    maxChatHistoryMessages: 50);
                policy.DisableMemoryTool(roleId: roleId);
                policy.SetToolsForRole(roleId: roleId, tools: Array.Empty<ILlmTool>());

                AiOrchestratorHistoryEditModeTests.TestLlmClient llm = new();
                AiOrchestratorHistoryEditModeTests.TestSettings settings = new();
                AiOrchestrator orchestrator = new(
                    authority: new AiOrchestratorHistoryEditModeTests.TestAuthority(), llm: llm,
                    commandSink: new AiOrchestratorHistoryEditModeTests.TestSink(),
                    telemetry: new AiOrchestratorHistoryEditModeTests.TestTelemetry(),
                    promptComposer: new AiPromptComposer(
                        systemPrompts: new AiOrchestratorHistoryEditModeTests.NullSys(),
                        userTemplates: new AiOrchestratorHistoryEditModeTests.NullUsr(),
                        luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                    memoryStore: store1, memoryPolicy: policy, structuredPolicy: null, metrics: null,
                    settings: settings,
                    actorIdentityProvider: AiOrchestratorHistoryEditModeTests.TestActorIdentityProvider);

                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = roleId, Hint = "persist hint" });

                ChatMessage[] h1 = store1.GetChatHistory(roleId: roleId);
                Assert.GreaterOrEqual(arg1: h1.Length, arg2: 2,
                    message: "After a successful turn the store should contain user + assistant lines.");

                using FileAgentMemoryStore store2 = new(rootDirectory: directory);
                ChatMessage[] h2 = store2.GetChatHistory(roleId: roleId);
                Assert.AreEqual(expected: h1.Length, actual: h2.Length,
                    message: "A new FileAgentMemoryStore should reload the same persisted chat from disk.");
                Assert.AreEqual(expected: h1[^1].Content, actual: h2[^1].Content);
            }
            finally
            {
                if (Directory.Exists(path: directory))
                {
                    Assert.AreEqual(
                        expected: Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(),
                            path2: ownedDirectoryName)), actual: directory,
                        message: "Cleanup may remove only this test's GUID-owned temporary directory.");
                    Assert.IsFalse(condition: (File.GetAttributes(path: directory) & FileAttributes.ReparsePoint) != 0,
                        message: "Cleanup refuses a redirected temporary directory.");
                    Directory.Delete(path: directory, recursive: true);
                }
            }
        }
    }
}
