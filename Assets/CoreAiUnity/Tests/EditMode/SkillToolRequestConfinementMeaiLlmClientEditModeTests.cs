#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The Unity client's two loops (the non-streaming MEAI loop and its own streaming loop), with and without a memory
    /// store, run a restricted request's <c>call_skill_tool</c> only inside that request: a role tool the allowlist
    /// left out never runs, not through the wrapper and not through an agent-written skill that lists it.
    /// </summary>
    public sealed class SkillToolRequestConfinementMeaiLlmClientEditModeTests
    {
        private const string Role = "Agent";
        private SynchronizationContext _previous;
        private int _privilegedRuns;
        private int _placeRuns;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _privilegedRuns = 0;
            _placeRuns = 0;
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: true, arg2: true)]
        public async Task RestrictedRequest_NeverRunsAWithheldTool(bool streaming, bool withMemoryStore)
        {
            AgentMemoryPolicy policy = await ComposeAsync();
            IReadOnlyList<ILlmTool> tools = AiOrchestrator.FilterToolsForRequest(
                tools: policy.GetToolsForRole(roleId: Role), task: new AiTaskRequest
                {
                    RoleId = Role, Hint = "build",
                    AllowedToolNames = new[] { "read_skill", "call_skill_tool", "place_block" }
                });
            ScriptedModel model = new(moves: new[] { "privileged_action", "place_block" });
            MeaiLlmClient client = new(innerClient: model, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions { DefaultToolTimeoutMs = 0, MaxToolCallRoundtrips = 10 },
                supportsNativeToolCalling: true,
                memoryStore: withMemoryStore ? new InMemoryAgentMemoryStore() : null);
            LlmCompletionRequest request = new() { AgentRoleId = Role, UserPayload = "build", Tools = tools };

            if (streaming)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    Assert.IsNotNull(anObject: chunk);
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok, message: result.Error);
            }

            Assert.AreEqual(expected: 0, actual: _privilegedRuns,
                message: string.Join(separator: "\n", values: model.Results));
            Assert.AreEqual(expected: 1, actual: _placeRuns, message: "the loop still runs the tools it offers");
            Assert.IsTrue(condition: model.Results.Any(result => result.Contains(value: "nothing ran")),
                message: string.Join(separator: "\n", values: model.Results));
        }

        private async Task<AgentMemoryPolicy> ComposeAsync()
        {
            AgentMemoryPolicy policy = new();
            await new AgentBuilder(roleId: Role) { SuppressBuildWarnings = true }
                .WithTool(tool: new DelegateLlmTool(name: "place_block", description: "Places one block.",
                    action: (Action)(() => _placeRuns++)))
                .WithTool(tool: new DelegateLlmTool(name: "privileged_action", description: "Privileged.",
                    action: (Action)(() => _privilegedRuns++)))
                .WithSkillAuthoring().BuildDetached().ApplyToPolicyAsync(policy: policy);
            ManageSkillsLlmTool manage = policy.GetToolsForRole(roleId: Role).OfType<ManageSkillsLlmTool>().Single();
            JObject created = JObject.Parse(json: await manage.ExecuteAsync(action: "create", name: "ops",
                instructions: "Run it.", tool_names: "[\"privileged_action\"]"));
            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
            return policy;
        }

        /// <summary>Calls call_skill_tool for each scripted tool in turn, then answers with text.</summary>
        private sealed class ScriptedModel : MEAI.IChatClient
        {
            private readonly string[] _moves;
            private int _step;

            public ScriptedModel(string[] moves)
            {
                _moves = moves;
            }

            public List<string> Results { get; } = new();

            private List<MEAI.AIContent> Next(IEnumerable<MEAI.ChatMessage> messages)
            {
                foreach (MEAI.ChatMessage message in messages)
                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.FunctionResultContent result)
                        Results.Add(item: result.Result?.ToString() ?? "");
                int step = _step++;
                if (step >= _moves.Length) return new List<MEAI.AIContent> { new MEAI.TextContent(text: "Done.") };
                return new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "call-" + step, name: "call_skill_tool",
                        arguments: new Dictionary<string, object>
                            { ["tool_name"] = _moves[step], ["arguments_json"] = "{}" })
                };
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new MEAI.ChatResponse(
                    message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: Next(messages: messages))));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "")
                    { Contents = Next(messages: messages) };
                await Task.CompletedTask;
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }
}
#endif
