using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// One prompt-regression case: a built-in role, a player or game input, the request shape the composition must
    /// produce for it, and the tool a model should pick first (none for a prose answer).
    /// </summary>
    public sealed class PromptFixtureCase
    {
        internal PromptFixtureCase(string name, string roleId, string input, string[] offeredTools,
            string[] acceptableFirstTools, bool expectHistory, string systemPromptMarker)
        {
            Name = name;
            RoleId = roleId;
            Input = input;
            OfferedTools = offeredTools;
            AcceptableFirstTools = acceptableFirstTools;
            ExpectHistory = expectHistory;
            SystemPromptMarker = systemPromptMarker;
        }

        public string Name { get; }
        public string RoleId { get; }
        public string Input { get; }

        /// <summary>Exact set of tool names the composed request must offer.</summary>
        public string[] OfferedTools { get; }

        /// <summary>Tools an acceptable first call may name; empty means the role should answer in prose.</summary>
        public string[] AcceptableFirstTools { get; }

        /// <summary>Whether a second turn of the same role carries the first one as chat history.</summary>
        public bool ExpectHistory { get; }

        /// <summary>Text from the role's built-in prompt that the composed system prompt must contain.</summary>
        public string SystemPromptMarker { get; }

        /// <summary>The recorded answer of the scripted model: the first acceptable tool, or prose.</summary>
        public string RecordedFirstTool => AcceptableFirstTools.Length > 0 ? AcceptableFirstTools[0] : null;

        public override string ToString()
        {
            return Name;
        }
    }

    /// <summary>
    /// The prompt-regression fixture set: a handful of inputs per built-in role, composed exactly as a shipped game
    /// composes them (built-in definitions, the shipped tool profiles filled with stand-in tools of the real names,
    /// the built-in prompts and the package universal prefix). The same runner checks the request shape against a
    /// scripted model and, in the explicit run, the tool choice of a real one.
    /// </summary>
    internal static class PromptRegressionFixtures
    {
        private static readonly string[] Prose = Array.Empty<string>();
        private static readonly string[] MemoryOnly = { "memory" };
        private static readonly string[] WorldBuilding = { "memory", "world_command" };

        private static readonly string[] AgentTools =
        {
            "memory", "camera", "execute_lua", "manage_mods", "get_mod_logs", "save_world", "load_world",
            "list_autosaves", "load_autosave", "read_skill"
        };

        internal static IReadOnlyList<PromptFixtureCase> All { get; } = new[]
        {
            new PromptFixtureCase(name: "Creator_BuildsATower", roleId: ExampleAgentRoleIds.Creator,
                input: "Build a small stone watchtower next to the gate.", offeredTools: WorldBuilding,
                acceptableFirstTools: new[] { "world_command" }, expectHistory: true,
                systemPromptMarker: "You are the Creator agent"),
            new PromptFixtureCase(name: "Creator_SpawnsCubes", roleId: ExampleAgentRoleIds.Creator,
                input: "Spawn three red cubes in a row.", offeredTools: WorldBuilding,
                acceptableFirstTools: new[] { "world_command" }, expectHistory: true,
                systemPromptMarker: "You are the Creator agent"),
            new PromptFixtureCase(name: "Creator_AnalysisOnly", roleId: ExampleAgentRoleIds.Creator,
                input: "Analysis only, change nothing: is the arena too crowded?", offeredTools: WorldBuilding,
                acceptableFirstTools: Prose, expectHistory: true,
                systemPromptMarker: "You are the Creator agent"),
            new PromptFixtureCase(name: "Analyzer_ReportsRisks", roleId: BuiltInAgentRoleIds.Analyzer,
                input: "Report the risks in this session.", offeredTools: MemoryOnly, acceptableFirstTools: Prose,
                expectHistory: true, systemPromptMarker: "You are the Analyzer agent"),
            new PromptFixtureCase(name: "Analyzer_Boredom", roleId: BuiltInAgentRoleIds.Analyzer,
                input: "Is the player getting bored?", offeredTools: MemoryOnly, acceptableFirstTools: Prose,
                expectHistory: true, systemPromptMarker: "You are the Analyzer agent"),
            new PromptFixtureCase(name: "Agent_Greeting", roleId: BuiltInAgentRoleIds.Agent,
                input: "Hello! What can you do?", offeredTools: AgentTools, acceptableFirstTools: Prose,
                expectHistory: false, systemPromptMarker: "You are the Agent"),
            new PromptFixtureCase(name: "Agent_BuildsAPart", roleId: BuiltInAgentRoleIds.Agent,
                input: "Spawn a red part above the spawn point.", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "read_skill", "execute_lua" },
                expectHistory: false, systemPromptMarker: "You are the Agent"),
            new PromptFixtureCase(name: "Agent_ListsMods", roleId: BuiltInAgentRoleIds.Agent,
                input: "Which mods are loaded right now?", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "manage_mods" }, expectHistory: false,
                systemPromptMarker: "You are the Agent"),
            new PromptFixtureCase(name: "Agent_RunsLua", roleId: BuiltInAgentRoleIds.Agent,
                input: "Run this Lua: report(tostring(2 + 2))", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "execute_lua" }, expectHistory: false,
                systemPromptMarker: "You are the Agent"),
            // WHY these markers: the three turns the tiered Rbx API skill is measured on
            // (RbxApiSkillTieredReadEditModeTests) need the prompt to say how to read one section of it. The
            // shipped prompt now publishes tiered reads with one concrete section example and the "read each
            // needed section once" rule; the old markers quoted a retired skill-catalog sentence.
            new PromptFixtureCase(name: "Agent_MovesAPart", roleId: BuiltInAgentRoleIds.Agent,
                input: "Move the part named Block1 five studs up.", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "read_skill", "execute_lua" },
                expectHistory: false, systemPromptMarker: "read_skill('Rbx API', section='building')"),
            new PromptFixtureCase(name: "Agent_BuildsAWatchtowerAtTheCrosshair",
                roleId: BuiltInAgentRoleIds.Agent,
                input: "Build a watchtower at the crosshair.", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "read_skill" }, expectHistory: false,
                systemPromptMarker: "Read each needed section once per task"),
            new PromptFixtureCase(name: "Agent_MakesAHotbarHud", roleId: BuiltInAgentRoleIds.Agent,
                input: "Make a HUD with a hotbar of five block slots.", offeredTools: AgentTools,
                acceptableFirstTools: new[] { "read_skill" }, expectHistory: false,
                systemPromptMarker: "read_skill('Rbx API') for world APIs"),
            new PromptFixtureCase(name: "AiNpc_News", roleId: BuiltInAgentRoleIds.AiNpc,
                input: "Greetings, traveller. Any news from the north?", offeredTools: MemoryOnly,
                acceptableFirstTools: Prose, expectHistory: true,
                systemPromptMarker: "You are an in-world NPC voice"),
            new PromptFixtureCase(name: "AiNpc_Horse", roleId: BuiltInAgentRoleIds.AiNpc,
                input: "Can you lend me a horse?", offeredTools: MemoryOnly, acceptableFirstTools: Prose,
                expectHistory: true, systemPromptMarker: "You are an in-world NPC voice"),
            new PromptFixtureCase(name: "PlainChat_Inventory", roleId: BuiltInAgentRoleIds.PlainChat,
                input: "How do I open my inventory?", offeredTools: Prose, acceptableFirstTools: Prose,
                expectHistory: true, systemPromptMarker: "You are a simple in-game assistant"),
            new PromptFixtureCase(name: "PlainChat_Joke", roleId: BuiltInAgentRoleIds.PlainChat,
                input: "Tell me a short joke.", offeredTools: Prose, acceptableFirstTools: Prose, expectHistory: true,
                systemPromptMarker: "You are a simple in-game assistant"),
            new PromptFixtureCase(name: "SmartChat_Remembers", roleId: BuiltInAgentRoleIds.SmartChat,
                input: "Remember that my favourite colour is green.", offeredTools: MemoryOnly,
                acceptableFirstTools: new[] { "memory" }, expectHistory: true,
                systemPromptMarker: "You are an advanced in-game assistant"),
            new PromptFixtureCase(name: "SmartChat_Arithmetic", roleId: BuiltInAgentRoleIds.SmartChat,
                input: "What is 12 times 7?", offeredTools: MemoryOnly, acceptableFirstTools: Prose,
                expectHistory: true, systemPromptMarker: "You are an advanced in-game assistant")
        };

        /// <summary>
        /// A policy composed like a shipped game, with the example role applied (the Creator fixtures are that role as
        /// a game registers it from the pack).
        /// </summary>
        internal static AgentMemoryPolicy ComposeShippedPolicy()
        {
            AgentMemoryPolicy policy = new();
            ExampleAgentRoles.Apply(policy: policy);
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);
            return policy;
        }

        /// <summary>Settings with the package universal prefix, as a fresh settings asset has it.</summary>
        internal static CoreAISettingsOptions PackageDefaultSettings()
        {
            return new CoreAISettingsOptions();
        }

        /// <summary>The two requests a role sends for <paramref name="fixture"/>: the input, then a follow-up turn.</summary>
        internal static async Task<(LlmCompletionRequest First, LlmCompletionRequest Second)> ComposeRequestsAsync(
            PromptFixtureCase fixture, CancellationToken cancellationToken)
        {
            AgentMemoryPolicy policy = ComposeShippedPolicy();
            AgentRoleTestHarness.CapturingLlmClient llm = new() { Reply = "Done." };
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy,
                memory: new InMemoryAgentMemoryStore(), systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                settings: PackageDefaultSettings());
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = fixture.RoleId, Hint = fixture.Input },
                cancellationToken: cancellationToken);
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = fixture.RoleId, Hint = "And then?" },
                cancellationToken: cancellationToken);
            return (llm.Requests[index: 0], llm.Requests[index: 1]);
        }

        /// <summary>
        /// Sends a composed request to <paramref name="model"/> the way a provider receives it (system prompt, the
        /// request's history and tail messages, the user payload, the offered tools as functions) and returns the
        /// name of the first tool it calls, or null when it answers in prose.
        /// </summary>
        internal static async Task<string> FirstToolCallAsync(MEAI.IChatClient model, LlmCompletionRequest request,
            CancellationToken cancellationToken)
        {
            List<MEAI.ChatMessage> messages = new()
                { new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: request.SystemPrompt) };
            if (request.ChatHistory != null) messages.AddRange(collection: request.ChatHistory);

            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload));
            MEAI.ChatOptions options = new()
            {
                Tools = ToFunctions(tools: request.Tools, roleId: request.AgentRoleId).Cast<MEAI.AITool>().ToList(),
                ToolMode = MEAI.ChatToolMode.Auto
            };

            MEAI.ChatResponse response = await model.GetResponseAsync(messages: messages, options: options,
                cancellationToken: cancellationToken);
            foreach (MEAI.ChatMessage message in response.Messages)
            foreach (MEAI.AIContent content in message.Contents)
                if (content is MEAI.FunctionCallContent call)
                    return call.Name;

            return null;
        }

        /// <summary>The functions a provider would be offered for these tools.</summary>
        internal static List<MEAI.AIFunction> ToFunctions(IReadOnlyList<ILlmTool> tools, string roleId)
        {
            List<MEAI.AIFunction> functions = new();
            foreach (ILlmTool tool in tools ?? Array.Empty<ILlmTool>())
                switch (tool)
                {
                    case MemoryLlmTool _:
                        functions.Add(item: new MemoryTool(store: new InMemoryAgentMemoryStore(),
                            roleId: string.IsNullOrWhiteSpace(value: roleId) ? "fixture" : roleId).CreateAIFunction());
                        break;
                    case IAIFunctionsLlmTool many:
                        functions.AddRange(collection: many.CreateAIFunctions());
                        break;
                    case IAIFunctionLlmTool one:
                        functions.Add(item: one.CreateAIFunction());
                        break;
                }

            return functions;
        }
    }
}
