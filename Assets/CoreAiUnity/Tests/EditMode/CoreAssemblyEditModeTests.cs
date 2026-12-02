using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Session;
using NUnit.Framework;
using System.Threading;

namespace CoreAI.Tests.EditMode
{
    public sealed class CoreAssemblyEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread. Under
        /// Unity's SynchronizationContext that task's continuation is posted back to the very thread
        /// the wait is blocking, and the whole EditMode run hangs with no results file.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public void CoreAssemblyMarker_IsDefined()
        {
            Assert.AreEqual(expected: "CoreAI.Core", actual: CoreAssemblyMarker.AssemblyName);
        }

        [Test]
        public void StubLlmClient_ReturnsJson()
        {
            StubLlmClient client = new();
            Task<LlmCompletionResult> task = client.CompleteAsync(request: new LlmCompletionRequest
                { UserPayload = "x", AgentRoleId = ExampleAgentRoleIds.Creator });
            LlmCompletionResult result = task.GetAwaiter().GetResult();
            Assert.IsTrue(condition: result.Ok);
            StringAssert.Contains(expected: "ApplyWaveModifier", actual: result.Content);
            StringAssert.Contains(expected: "\"agentRole\":\"Creator\"", actual: result.Content);

            LlmCompletionResult noRole = client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "x" })
                .GetAwaiter().GetResult();
            StringAssert.Contains(expected: "(Agent)", actual: noRole.Content,
                message: "a request without a role is the Agent's");
        }

        [Test]
        public void StubLlmClient_SmartChat_IsConversational()
        {
            StubLlmClient client = new();
            LlmCompletionResult r = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.SmartChat,
                UserPayload = "hello"
            }).GetAwaiter().GetResult();
            Assert.IsTrue(condition: r.Ok);
            StringAssert.Contains(expected: "stub", actual: r.Content.ToLowerInvariant());
        }

        [Test]
        public void StubLlmClient_Teacher_IsShortOfflineMessage()
        {
            StubLlmClient client = new();
            LlmCompletionResult r = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Teacher",
                UserPayload = "{\"telemetry\":{},\"hint\":\"test\"}"
            }).GetAwaiter().GetResult();

            Assert.IsTrue(condition: r.Ok);
            StringAssert.StartsWith(expected: "[stub]", actual: r.Content);
            StringAssert.DoesNotContain(expected: "telemetry", actual: r.Content);
        }

        [Test]
        public void AiPromptComposer_UsesSystemProviderAndTemplates()
        {
            BuiltInDefaultAgentSystemPromptProvider sys = new();
            NoAgentUserPromptTemplateProvider user = new();
            AiPromptComposer composer = new(systemPrompts: sys, userTemplates: user,
                luaScriptVersions: new NullLuaScriptVersionStore());
            string s = composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.Agent);
            StringAssert.Contains(expected: "Agent", actual: s);
            GameSessionSnapshot snap = new();
            snap.Telemetry[key: "wave"] = "2";
            string u = composer.BuildUserPayload(snap: snap,
                task: new AiTaskRequest { RoleId = ExampleAgentRoleIds.Creator, Hint = "h" });
            StringAssert.Contains(expected: "\"wave\":\"2\"", actual: u);
            StringAssert.Contains(expected: "\"hint\":\"h\"", actual: u);
        }
    }
}
