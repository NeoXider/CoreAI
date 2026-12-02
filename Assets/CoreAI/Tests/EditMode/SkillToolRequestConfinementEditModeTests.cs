#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// A request whose allowlist names <c>call_skill_tool</c> cannot reach a role tool the allowlist leaves out - not
    /// through the wrapper's fallback and not through an agent-written skill - in every tool loop a request runs in:
    /// the native MEAI loop, its threadless WebGL twin and the Responses wire under that loop. The authoring prompt line
    /// reaches only requests that offer <c>manage_skills</c>.
    /// </summary>
    public sealed class SkillToolRequestConfinementEditModeTests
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

        [Test]
        public async Task Orchestrator_AllowlistNamingCallSkillTool_KeepsItInsideTheRequest()
        {
            AgentMemoryPolicy policy = await ComposeAsync();
            IReadOnlyList<ILlmTool> request = AiOrchestrator.FilterToolsForRequest(
                tools: policy.GetToolsForRole(roleId: Role), task: RestrictedTask());
            IResolvedLlmToolCallProvider call =
                (IResolvedLlmToolCallProvider)request.Single(tool => tool.Name == "call_skill_tool");

            Assert.IsFalse(condition: call.TryResolveInvocation(arguments: Call(tool: "privileged_action"),
                invocation: out _, error: out string refused), message: "the request left the tool out");
            StringAssert.Contains(expected: "nothing ran", actual: refused,
                message: "the agent-written skill lists it, and it still may not run");
            Assert.IsTrue(condition: call.TryResolveInvocation(arguments: Call(tool: "place_block"),
                invocation: out _, error: out string placeError), message: placeError);
            Assert.IsTrue(condition: call.TryResolveInvocation(arguments: Call(tool: "host_tool"),
                invocation: out _, error: out string hostError), message: hostError);
            IResolvedLlmToolCallProvider unrestricted = (IResolvedLlmToolCallProvider)AiOrchestrator
                .FilterToolsForRequest(tools: policy.GetToolsForRole(roleId: Role), task: new AiTaskRequest())
                .Single(tool => tool.Name == "call_skill_tool");
            Assert.IsTrue(condition: unrestricted.TryResolveInvocation(arguments: Call(tool: "privileged_action"),
                invocation: out _, error: out string unrestrictedError), message: unrestrictedError);
        }

        [TestCase(arg: "native")]
        [TestCase(arg: "webgl")]
        [TestCase(arg: "responses")]
        public async Task ToolLoop_RestrictedRequest_NeverRunsAWithheldToolThroughCallSkillTool(string loop)
        {
            AgentMemoryPolicy policy = await ComposeAsync();
            IReadOnlyList<ILlmTool> request = AiOrchestrator.FilterToolsForRequest(
                tools: policy.GetToolsForRole(roleId: Role), task: RestrictedTask());
            List<(string Tool, string Arguments)> moves = new()
            {
                ("call_skill_tool", ArgumentsJson(tool: "privileged_action")),
                ("call_skill_tool", ArgumentsJson(tool: "place_block"))
            };

            List<string> results = await RunLoopAsync(loop: loop, tools: request, moves: moves);

            Assert.AreEqual(expected: 0, actual: _privilegedRuns, message: string.Join(separator: "\n", values: results));
            Assert.AreEqual(expected: 1, actual: _placeRuns, message: "the loop still runs the tools it offers");
            Assert.IsTrue(condition: results.Any(result => result.Contains(value: "nothing ran")),
                message: string.Join(separator: "\n", values: results));
        }

        [Test]
        public async Task Orchestrator_RequestWithoutManageSkills_GetsNoAuthoringLine()
        {
            AgentMemoryPolicy policy = await ComposeAsync();
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = Role, Hint = "build" },
                cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: AgentConfig.SkillAuthoringPromptHint, actual: llm.LastRequest.SystemPrompt);

            await orchestrator.RunTaskAsync(task: RestrictedTask(), cancellationToken: CancellationToken.None);
            StringAssert.DoesNotContain(expected: AgentConfig.SkillAuthoringPromptHint,
                actual: llm.LastRequest.SystemPrompt, message: "a restricted sub-agent of the role has no manage_skills");
            StringAssert.Contains(expected: "Base prompt.", actual: llm.LastRequest.SystemPrompt);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = Role, Hint = "build",
                AllowedToolNames = new[] { "manage_skills", "read_skill", "call_skill_tool", "place_block" }
            }, cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: AgentConfig.SkillAuthoringPromptHint, actual: llm.LastRequest.SystemPrompt);
        }

        [TestCase(arg: "native")]
        [TestCase(arg: "webgl")]
        [TestCase(arg: "responses")]
        [TestCase(arg: "text")]
        public async Task ToolLoop_ProxyChecksTheResolvedTargetAgainstTheCallGate(string loop)
        {
            AgentMemoryPolicy policy = await ComposeAsync();
            List<string> seen = await RunLoopAsync(loop: loop, tools: policy.GetToolsForRole(roleId: Role),
                moves: new List<(string, string)>
                {
                    ("call_skill_tool", ArgumentsJson(tool: "privileged_action")),
                    ("call_skill_tool", ArgumentsJson(tool: "host_tool")),
                    ("call_skill_tool", ArgumentsJson(tool: "place_block"))
                },
                gate: new CoreAI.Ai.SubAgents.SubAgentToolCallGate(subAgentId: "copy",
                    callable: new[] { "call_skill_tool", "place_block" }));

            Assert.AreEqual(expected: 0, actual: _privilegedRuns);
            Assert.AreEqual(expected: 1, actual: _placeRuns);
            Assert.IsTrue(condition: seen.Any(result => result.Contains(value: "not_this_agents_tool") &&
                result.Contains(value: "host_tool")));
        }

        private async Task<AgentMemoryPolicy> ComposeAsync()
        {
            AgentMemoryPolicy policy = new();
            await new AgentBuilder(roleId: Role) { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Base prompt.")
                .WithTool(tool: new DelegateLlmTool(name: "place_block", description: "Places one block.",
                    action: (Action)(() => _placeRuns++)))
                .WithTool(tool: new DelegateLlmTool(name: "privileged_action", description: "Privileged.",
                    action: (Action)(() => _privilegedRuns++)))
                .WithSkill(skill: new SkillSet(name: "host", description: "Host guide", instructions: "Use it.",
                    new DelegateLlmTool(name: "host_tool", description: "Host tool.", action: (Action)(() => { }))))
                .WithSkillAuthoring().BuildDetached().ApplyToPolicyAsync(policy: policy);
            ManageSkillsLlmTool manage = policy.GetToolsForRole(roleId: Role).OfType<ManageSkillsLlmTool>().Single();
            JObject created = JObject.Parse(json: await manage.ExecuteAsync(action: "create", name: "ops",
                instructions: "Run it.", tool_names: "[\"privileged_action\"]"));
            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
            return policy;
        }

        private static AiTaskRequest RestrictedTask()
        {
            return new AiTaskRequest
            {
                RoleId = Role, Hint = "build",
                AllowedToolNames = new[] { "read_skill", "call_skill_tool", "place_block" }
            };
        }

        private static Dictionary<string, object> Call(string tool)
        {
            return new Dictionary<string, object> { ["tool_name"] = tool, ["arguments_json"] = "{}" };
        }

        private static string ArgumentsJson(string tool)
        {
            return new JObject { ["tool_name"] = tool, ["arguments_json"] = "{}" }.ToString(
                formatting: Newtonsoft.Json.Formatting.None);
        }

        /// <summary>Runs the scripted moves through one loop; returns what the model was sent back after its calls.</summary>
        private static async Task<List<string>> RunLoopAsync(string loop, IReadOnlyList<ILlmTool> tools,
            List<(string Tool, string Arguments)> moves, ILlmToolCallGate gate = null)
        {
            List<string> seen = new();
            MEAI.IChatClient model = loop == "responses"
                ? new MeaiOpenAiChatClient(settings: new OpenAiHttpOptions
                {
                    ApiBaseUrl = "https://api.openai.com/v1", Model = "gpt-6.1-terra",
                    ApiSurface = LlmApiSurface.Responses, OverrideTemperature = false, MaxTokens = 0,
                    LogLlmInput = false, LogLlmOutput = false
                }, transport: new ResponsesTransport(moves: moves, seen: seen))
                : new ScriptedModel(moves: moves, seen: seen, textCalls: loop == "text");
            SmartToolCallingChatClient client = new(innerClient: model, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions
                    { DefaultToolTimeoutMs = 0, MaxParallelToolCalls = 1, MaxToolCallRoundtrips = 10 },
                allowDuplicateToolCalls: true, tools: tools, roleId: Role, allowTextShapedToolCalls: loop == "text")
                { ToolCallGate = gate };
            List<MEAI.AITool> functions = new();
            foreach (ILlmTool tool in tools)
                if (tool is IAIFunctionLlmTool function)
                    functions.Add(item: function.CreateAIFunction());
            MEAI.ChatOptions options = new() { Tools = functions, ToolMode = MEAI.ChatToolMode.Auto };
            List<MEAI.ChatMessage> messages = new() { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "build") };
            if (loop == "webgl")
            {
                MethodInfo webGl = typeof(SmartToolCallingChatClient).GetMethod(name: "GetWebGlResponseAsync",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: webGl, message: "The threadless WebGL loop is compiled on every platform.");
                await (Task<MEAI.ChatResponse>)webGl.Invoke(obj: client,
                    parameters: new object[] { messages, options, CancellationToken.None });
            }
            else
            {
                await client.GetResponseAsync(chatMessages: messages, options: options,
                    cancellationToken: CancellationToken.None);
            }

            return seen;
        }

        /// <summary>Asks for each scripted tool call in turn, then answers with text.</summary>
        private sealed class ScriptedModel : MEAI.IChatClient
        {
            private readonly List<(string Tool, string Arguments)> _moves;
            private readonly List<string> _seen;
            private int _step;
            private readonly bool _textCalls;

            public ScriptedModel(List<(string Tool, string Arguments)> moves, List<string> seen, bool textCalls)
            {
                _moves = moves;
                _seen = seen;
                _textCalls = textCalls;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                foreach (MEAI.ChatMessage message in messages)
                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.FunctionResultContent result)
                        _seen.Add(item: result.Result?.ToString() ?? "");
                int step = _step++;
                if (_textCalls && step < _moves.Count)
                {
                    (string name, string json) = _moves[index: step];
                    JObject args = JObject.Parse(json: json);
                    string body = "<function=" + name + "><parameter=tool_name>" +
                                  args.Value<string>(key: "tool_name") + "</parameter>" +
                                  "<parameter=arguments_json>{}</parameter></function>";
                    return Task.FromResult(result: new MEAI.ChatResponse(message:
                        new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: body)));
                }

                MEAI.ChatMessage reply = step < _moves.Count
                    ? new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "call-" + step, name: _moves[index: step].Tool,
                            arguments: JObject.Parse(json: _moves[index: step].Arguments).ToObject<Dictionary<string, object>>())
                    })
                    : new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "Done.");
                return Task.FromResult(result: new MEAI.ChatResponse(message: reply));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>The same script on the Responses wire: one function_call item per request, then a message.</summary>
        private sealed class ResponsesTransport : IOpenAiHttpTransport
        {
            private readonly List<(string Tool, string Arguments)> _moves;
            private readonly List<string> _seen;
            private int _step;

            public ResponsesTransport(List<(string Tool, string Arguments)> moves, List<string> seen)
            {
                _moves = moves;
                _seen = seen;
            }

            public string DebugLabel => "ResponsesConfinement";
            public bool SupportsSseStreaming => false;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                StringAssert.EndsWith(expected: "/responses", actual: request.Url);
                foreach (JToken input in JObject.Parse(json: request.JsonBody)[propertyName: "input"] ?? new JArray())
                    if (input[key: "type"]?.Value<string>() == "function_call_output")
                        _seen.Add(item: input[key: "output"]?.ToString() ?? "");
                int step = _step++;
                JObject item = step < _moves.Count
                    ? new JObject
                    {
                        ["type"] = "function_call", ["id"] = "fc_" + step, ["call_id"] = "call_" + step,
                        ["name"] = _moves[index: step].Tool, ["arguments"] = _moves[index: step].Arguments,
                        ["status"] = "completed"
                    }
                    : new JObject
                    {
                        ["type"] = "message", ["id"] = "m_" + step, ["role"] = "assistant",
                        ["content"] = new JArray { new JObject { ["type"] = "output_text", ["text"] = "Done." } }
                    };
                string body = new JObject
                {
                    ["id"] = "resp_" + step, ["status"] = "completed", ["output"] = new JArray { item }
                }.ToString();
                return Task.FromResult(result: new OpenAiHttpPostResult { StatusCode = 200, BodyText = body });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }
        }
    }
}
#endif
