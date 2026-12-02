using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using CoreAI.Ai;
using CoreAI.Ai.Logging;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Logging;
using CoreAI.Mods.WorldPackages;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Token cost of the tool contracts that live outside the portable core (the Lua, world-package, world-command
    /// and camera tools), measured with <see cref="PromptTokenCostMeter"/> for
    /// <c>Assets/CoreAI/Docs/PROMPT_TOKEN_COSTS.md</c>. The portable rows come from
    /// <c>PromptTokenCostTableEditModeTests</c>.
    /// </summary>
    public sealed class ToolContractTokenCostEditModeTests
    {
        private const string DocumentPath = "Assets/CoreAI/Docs/PROMPT_TOKEN_COSTS.md";

        /// <summary>Interface stand-in: the contract is read, nothing is ever invoked.</summary>
        public class InertProxy<T> : DispatchProxy
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                return null;
            }
        }

        private static T Inert<T>() where T : class
        {
            return DispatchProxy.Create<T, InertProxy<T>>();
        }

        private static IReadOnlyList<ILlmTool> Tools()
        {
            CoreAISettingsOptions settings = new();
            IActorIdentityProvider identity = new LocalActorIdentityProvider(actorId: "token-cost");
            const string role = BuiltInAgentRoleIds.Agent;
            return new ILlmTool[]
            {
                new CoreAI.Vision.CameraLlmTool(service: Inert<Vision.IAgentCameraService>(), agentRoleId: role),
                new LuaLlmTool(executor: Inert<LuaTool.ILuaExecutor>(), settings: settings, logger: NullLog.Instance),
                new LuaModsLlmTool(runtime: Inert<ILuaModRuntime>(), settings: settings, logger: NullLog.Instance,
                    grantedCapabilities: LuaCapabilities.All, allowModManagement: true,
                    actorIdentityProvider: identity, roleId: role,
                    worldMutationGate: Inert<IConfirmedWorldMutationGate>(), rateLimiter: null),
                // WHY with the engine readers: the shipped Agent definition carries the source argument.
                new GetModLogsLlmTool(logService: Inert<ILuaLogService>(), asyncMarshaler: null, lifecycle: null,
                    runtimeLogs: Inert<Diagnostics.IRuntimeLogSource>(),
                    performance: Inert<Diagnostics.IRuntimePerformanceSource>()),
                new GuiTreeLlmTool(world: () => null),
                new SaveWorldLlmTool(service: Inert<IRbxWorldRuntimeService>(), identityProvider: identity,
                    roleId: role),
                new LoadWorldLlmTool(service: Inert<IRbxWorldRuntimeService>(), identityProvider: identity,
                    roleId: role),
                new ListAutoSavesLlmTool(service: Inert<IRbxWorldRuntimeService>(), identityProvider: identity,
                    roleId: role),
                new LoadAutoSaveLlmTool(service: Inert<IRbxWorldRuntimeService>(), identityProvider: identity,
                    roleId: role),
                new WorldLlmTool(executor: Inert<ICoreAiWorldCommandExecutor>(), settings: settings,
                    logger: Inert<IGameLogger>())
            };
        }

        private static string Rows()
        {
            PromptTokenCostMeter meter = new();
            StringBuilder rows = new();
            foreach (ILlmTool tool in Tools())
                rows.Append(value: meter.FormatTextRow(label: "`" + tool.Name + "`",
                        text: PromptTokenCostMeter.ToProviderToolsJson(tool: tool)))
                    .Append(value: '\n');

            return rows.ToString();
        }

        /// <summary>
        /// The document with every Markdown table row in the compact form <see cref="PromptTokenCostMeter.FormatTextRow"/>
        /// emits (cells trimmed, separator cells as <c>---</c>), so a formatter that pads the columns changes nothing
        /// the row checks and the rows comparison read.
        /// </summary>
        private static string ReadCompactDocument()
        {
            string path = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: DocumentPath);
            Assume.That(condition: File.Exists(path: path), message: "the test runs from the project root: " + path);
            string document = File.ReadAllText(path: path, encoding: Encoding.UTF8)
                .Replace(oldValue: "\r\n", newValue: "\n");
            return Regex.Replace(input: document, pattern: @"^[ \t]*\|.*\|[ \t]*$", evaluator: CompactRow,
                options: RegexOptions.Multiline);
        }

        private static string CompactRow(Match row)
        {
            StringBuilder compact = new();
            compact.Append(value: '|');
            foreach (string cell in row.Value.Trim().Trim(trimChar: '|').Split(separator: '|'))
            {
                string text = cell.Trim();
                compact.Append(value: Regex.IsMatch(input: text, pattern: @"^:?-+:?$") ? "---|" : " " + text + " |");
            }

            return compact.ToString();
        }

        [Test]
        public void Document_HasAMeasuredRowForEveryShippedHostTool()
        {
            string document = ReadCompactDocument();

            foreach (ILlmTool tool in Tools())
                Assert.IsTrue(condition: Regex.IsMatch(input: document,
                    pattern: @"^\| `" + Regex.Escape(str: tool.Name) + @"` \| \d+ \| \d+ \| [1-9]\d* \|",
                    options: RegexOptions.Multiline), message: "the cost table has no measured row for " + tool.Name);
        }

        /// <summary>
        /// P16 DoD: every function the Agent is offered in a play world carries a description within the tool
        /// contract limit, so the cacheable prefix never clips one and a small model reads each in full.
        /// world_command (Creator, Builder) is not in this surface.
        /// </summary>
        [Test]
        public void EveryAgentToolDescription_FitsTheToolContractLimit()
        {
            int limit = AiToolContractPromptFormatter.ToolDescriptionMaxChars;
            List<SkillSet> catalog = new()
            {
                SkillSet.FromTextContent(name: "Lua Modding", description: "Mods.", instructionsContent: "x"),
                SkillSet.FromTextContent(name: "Rbx API", description: "Rbx.", instructionsContent: "y")
            };
            List<Microsoft.Extensions.AI.AIFunction> functions = new()
            {
                new MemoryTool(store: new InMemoryAgentMemoryStore(), roleId: BuiltInAgentRoleIds.Agent)
                    .CreateAIFunction(),
                ((IAIFunctionLlmTool)ReadSkillLlmTool.Create(skills: catalog)).CreateAIFunction()
            };
            foreach (ILlmTool tool in Tools())
            {
                if (tool.Name == "world_command") continue;

                Assert.LessOrEqual(arg1: tool.Description.Length, arg2: limit, message: tool.Name);
                if (tool is IAIFunctionsLlmTool wrapper)
                    functions.AddRange(collection: wrapper.CreateAIFunctions());
                else if (tool is IAIFunctionLlmTool single) functions.Add(item: single.CreateAIFunction());
            }

            foreach (Microsoft.Extensions.AI.AIFunction function in functions)
                Assert.LessOrEqual(arg1: function.Description.Length, arg2: limit, message: function.Name);
        }

        /// <summary>Prints the rows for the host-tool table of the document.</summary>
        [Test]
        [Explicit(reason: "Prints the regenerated host tool-contract rows for the document.")]
        public void PrintCurrentRows()
        {
            string rows = Rows();
            TestContext.Write(value: rows);
            string document = ReadCompactDocument();
            Assert.IsTrue(condition: document.Contains(value: rows.Trim()),
                message: "the document is out of date; replace its host tool-contract rows with the output above");
        }
    }
}
