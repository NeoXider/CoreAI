using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="OfflineLlmClient"/>.
    /// </summary>
    public sealed class OfflineLlmClientEditModeTests
    {
        [Test]
        public void Constructor_ShouldNotThrow()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);
            Assert.IsNotNull(anObject: client);
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_ShouldReturnDefaultResponse()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Creator",
                SystemPrompt = "test",
                UserPayload = "test"
            });

            Assert.IsTrue(condition: result.Ok);
            // Creator has a role-specific offline stub.
            Assert.AreEqual(expected: "{\"created\": false, \"note\": \"offline\"}", actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_UnknownRole_ShouldReturnGenericResponse()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "UnknownRole",
                SystemPrompt = "test",
                UserPayload = "hello"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(
                expected: "{\"status\": \"offline\", \"role\":\"unknownrole\"}",
                actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_AgentRole_SaysNoModelIsSetUp()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Agent",
                SystemPrompt = "test",
                UserPayload = "create function"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: OfflineLlmClient.OfflineAgentReply, actual: result.Content);
            StringAssert.DoesNotContain(expected: "```", actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_SmartChat_DoesNotEchoUserPayload()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);

            string huge = "{\"telemetry\":{},\"hint\":\"hi\",\"blob\":\"" + new string(c: 'x', count: 5000) + "\"}";
            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.SmartChat,
                UserPayload = huge
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: settings.OfflineCustomResponse, actual: result.Content);
            StringAssert.DoesNotContain(expected: "blob\":", actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_TeacherRole_UsesShortOfflineMessage()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Teacher",
                UserPayload = "{\"telemetry\":{},\"hint\":\"ку\"}"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: settings.OfflineCustomResponse, actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_NpcRole_FailsAsNotConfigured_SoTheNpcSpeaksItsOwnLine()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            OfflineLlmClient client = new(settings: settings);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = BuiltInAgentRoleIds.AiNpc,
                UserPayload = "Player: hello"
            };

            LlmCompletionResult result = await client.CompleteAsync(request: request);
            LlmStreamChunk last = null;
            await foreach (LlmStreamChunk chunk in ((ILlmClient)client).CompleteStreamingAsync(request: request))
                last = chunk;

            Assert.IsFalse(condition: result.Ok, message: "an NPC never gets the offline system line as its answer");
            Assert.AreEqual(expected: LlmErrorCode.NotConfigured, actual: result.ErrorCode,
                message: "a configuration fault: never retried");
            StringAssert.DoesNotContain(expected: "Offline mode", actual: result.Content ?? "");
            Assert.IsNotNull(anObject: last);
            Assert.AreEqual(expected: LlmErrorCode.NotConfigured, actual: last.ErrorCode,
                message: "the streamed turn fails the same way");

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_NpcRole_NamedForTheCustomLine_GetsIt_NegativeTwin()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureOffline(useCustomResponse: true, customResponse: "The villager only shrugs.",
                roles: BuiltInAgentRoleIds.AiNpc);
            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.AiNpc,
                UserPayload = "Player: hello"
            });

            Assert.IsTrue(condition: result.Ok, message: "a game that names the NPC role chose this line for its NPCs");
            Assert.AreEqual(expected: "The villager only shrugs.", actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_CustomResponse_ShouldReturnCustomText()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            settings.ConfigureOffline(useCustomResponse: true, customResponse: "Custom offline message");

            OfflineLlmClient client = new(settings: settings);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Creator",
                SystemPrompt = "test",
                UserPayload = "test"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "Custom offline message", actual: result.Content);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_CustomResponseForSpecificRoles_ShouldApplyOnlyToThose()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            settings.ConfigureOffline(useCustomResponse: true, customResponse: "Custom", roles: "Creator");

            OfflineLlmClient client = new(settings: settings);

            // Creator gets the custom response.
            LlmCompletionResult result1 = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Creator",
                UserPayload = "test"
            });
            Assert.AreEqual(expected: "Custom", actual: result1.Content);

            // WHY: the Agent keeps its own no-model reply; the custom response applies only to the listed roles.
            LlmCompletionResult result2 = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Agent",
                UserPayload = "test"
            });
            Assert.AreEqual(expected: OfflineLlmClient.OfflineAgentReply, actual: result2.Content);

            Object.DestroyImmediate(obj: settings);
        }
    }
}
