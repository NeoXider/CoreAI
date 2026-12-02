using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The token-cost table of <c>Assets/CoreAI/Docs/PROMPT_TOKEN_COSTS.md</c>: every shipped skill and core tool
    /// contract measured with CoreAI's own counter (<see cref="PromptTokenCostMeter"/>). The explicit test prints
    /// the current table for pasting into the document; the ordinary tests keep the generator deterministic and
    /// the document complete.
    /// </summary>
    public sealed class PromptTokenCostTableEditModeTests
    {
        internal const string DocumentPath = "Assets/CoreAI/Docs/PROMPT_TOKEN_COSTS.md";

        private static readonly (string Name, string Description, string ResourcesFile, string Literal)[] Skills =
        {
            (BuiltInLuaModdingSkillText.SkillName, BuiltInLuaModdingSkillText.SkillDescription,
                "Assets/CoreAiUnity/Resources/AgentSkills/LuaModding.txt", BuiltInLuaModdingSkillText.Instructions),
            (BuiltInRbxApiSkillText.SkillName, BuiltInRbxApiSkillText.SkillDescription,
                "Assets/CoreAiUnity/Resources/AgentSkills/RbxApi.txt", BuiltInRbxApiSkillText.Instructions),
            (BuiltInFullLuaSkillText.SkillName, BuiltInFullLuaSkillText.SkillDescription,
                "Assets/CoreAiUnity/Resources/AgentSkills/FullLua.txt", BuiltInFullLuaSkillText.Instructions)
        };

        private static string Lf(string text)
        {
            return (text ?? "").Replace(oldValue: "\r\n", newValue: "\n");
        }

        private static string ReadRepositoryFile(string relativePath)
        {
            string path = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: relativePath);
            Assume.That(condition: File.Exists(path: path), message: "the test runs from the repository root: " + path);
            return Lf(text: File.ReadAllText(path: path, encoding: Encoding.UTF8));
        }

        /// <summary>
        /// The document with every Markdown table row in the compact form <see cref="PromptTokenCostMeter.FormatTextRow"/>
        /// emits (cells trimmed, separator cells as <c>---</c>), so a formatter that pads the columns changes nothing
        /// the row checks and the generated-block comparison read.
        /// </summary>
        internal static string CompactTableRows(string document)
        {
            return Regex.Replace(input: Lf(text: document), pattern: @"^[ \t]*\|.*\|[ \t]*$", evaluator: CompactRow,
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

        /// <summary>
        /// The core tool contracts a built-in role can be offered without the Unity or mods layers, as the provider
        /// receives them (memory as the function the client binds over a memory store; the skill meta-tools over
        /// the Agent's three shipped skills).
        /// </summary>
        internal static IReadOnlyList<(string Name, string Json)> CoreToolContracts()
        {
            List<SkillSet> catalog = new();
            foreach ((string name, string description, _, string literal) in Skills)
                catalog.Add(item: SkillSet.FromTextContent(name: name, description: description,
                    instructionsContent: literal));

            List<(string Name, string Json)> contracts = new()
            {
                ("memory", PromptTokenCostMeter.ToProviderToolsJson(
                    function: new MemoryTool(store: new InMemoryAgentMemoryStore(),
                        roleId: BuiltInAgentRoleIds.SmartChat).CreateAIFunction()))
            };
            foreach (ILlmTool tool in new ILlmTool[]
                     {
                         ReadSkillLlmTool.Create(skills: catalog), CallSkillToolLlmTool.Create(skills: catalog),
                         new WaitLlmTool(),
                         new JobsLlmTool(),
                         new InventoryLlmTool(provider: new EmptyInventory())
                     })
                contracts.Add(item: (tool.Name, PromptTokenCostMeter.ToProviderToolsJson(tool: tool)));

            return contracts;
        }

        /// <summary>The Markdown tables of the document, regenerated from the current sources.</summary>
        internal static string GenerateTables(PromptTokenCostMeter meter)
        {
            StringBuilder text = new();
            text.Append(value: "Counter: ")
                .Append(value: meter.IsExact ? "BPE (" + meter.Model + ")" : "BpeTokenCounter fallback estimator")
                .Append(value: '\n').Append(value: '\n');

            text.Append(value: "| Skill text | Characters | UTF-8 bytes | Tokens |\n|---|---|---|---|\n");
            foreach ((string name, string description, string resourcesFile, string literal) in Skills)
            {
                string resources = ReadRepositoryFile(relativePath: resourcesFile);
                SkillSet skill = SkillSet.FromTextContent(name: name, description: description,
                    instructionsContent: resources);
                text.Append(value: meter.FormatTextRow(label: name + " instructions (Resources)", text: resources))
                    .Append(value: '\n');
                text.Append(value: meter.FormatTextRow(label: name + " instructions (C# literal)",
                    text: Lf(text: literal))).Append(value: '\n');
                text.Append(value: meter.FormatTextRow(label: name + " read_skill result",
                        text: Lf(text: ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill }, skillName: name))))
                    .Append(value: '\n');
                for (int i = 1; i < skill.Sections.Count; i++)
                {
                    string section = skill.Sections[index: i].Name;
                    text.Append(value: meter.FormatTextRow(label: name + " read_skill result, section " + section,
                        text: Lf(text: ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill }, skillName: name,
                            section: section)))).Append(value: '\n');
                }

                text.Append(value: meter.FormatTextRow(label: name + " catalog entry",
                    text: Lf(text: "- **" + name + "** - " + description))).Append(value: '\n');
            }

            text.Append(value: '\n')
                .Append(value: "| Tool contract | Characters | UTF-8 bytes | Tokens |\n|---|---|---|---|\n");
            foreach ((string name, string json) in CoreToolContracts())
                text.Append(value: meter.FormatTextRow(label: "`" + name + "`", text: json)).Append(value: '\n');

            text.Append(value: '\n')
                .Append(value: "| Prompt | Characters | UTF-8 bytes | Tokens |\n|---|---|---|---|\n");
            text.Append(value: meter.FormatTextRow(label: "Universal prefix (package default)",
                text: Lf(text: CoreAISettings.DefaultUniversalSystemPromptPrefix))).Append(value: '\n');
            BuiltInDefaultAgentSystemPromptProvider prompts = new();
            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                prompts.TryGetSystemPrompt(roleId: roleId, systemPrompt: out string prompt);
                text.Append(value: meter.FormatTextRow(label: roleId + " role prompt", text: Lf(text: prompt)))
                    .Append(value: '\n');
            }

            foreach (string roleId in ExampleAgentRoleIds.All)
            {
                ExampleAgentRolePrompts.TryGet(roleId: roleId, prompt: out string prompt);
                text.Append(value: meter.FormatTextRow(label: roleId + " example role prompt", text: Lf(text: prompt)))
                    .Append(value: '\n');
            }

            text.Append(value: meter.FormatTextRow(label: "Skill catalog header",
                text: Lf(text: SkillSet.BuildCatalog(skills: new[]
                        { SkillSet.FromTextContent(name: "x", description: "x", instructionsContent: "x") }))
                    .Replace(oldValue: "\n- **x** - x", newValue: ""))).Append(value: '\n');
            return text.ToString();
        }

        [Test]
        public void Generator_IsDeterministic_AndCountsEveryRow()
        {
            PromptTokenCostMeter meter = new();

            string first = GenerateTables(meter: meter);
            string second = GenerateTables(meter: new PromptTokenCostMeter());

            Assert.AreEqual(expected: first, actual: second);
            foreach (Match row in Regex.Matches(input: first,
                         pattern: @"^\| (?<label>[^|]+) \| (?<chars>\d+) \| (?<bytes>\d+) \| (?<tokens>\d+) \|$",
                         options: RegexOptions.Multiline))
                Assert.Greater(arg1: int.Parse(s: row.Groups[groupname: "tokens"].Value), arg2: 0,
                    message: row.Groups[groupname: "label"].Value);
        }

        [TestCase(arg1: false, arg2: 4800)]
        [TestCase(arg1: true, arg2: 5350)]
        public void CommonSkillReads_StayWithinTheirTokenBudget(bool npc, int budget)
        {
            SkillSet[] skills = Skills.Select(skill => SkillSet.FromTextContent(name: skill.Name,
                description: skill.Description, instructionsContent: skill.Literal)).ToArray();
            (string Skill, string Section)[] reads = npc
                ? new[] { ("Lua Modding", (string)null), ("Rbx API", null), ("Rbx API", "ai") }
                : new[] { ("Rbx API", (string)null), ("Rbx API", "building"), ("Rbx API", "terrain") };
            PromptTokenCostMeter meter = new();
            int tokens = reads.Sum(read => meter.CountText(text: Lf(text: ReadSkillLlmTool.ReadSkillJson(
                skills: skills, skillName: read.Skill, section: read.Section))));
            string scenario = npc ? "Model-backed NPC mod" : "Grounded terrain build";
            TestContext.Out.WriteLine(value: $"{scenario} skill reads: {tokens} tokens (budget {budget}).");
            Assert.LessOrEqual(arg1: tokens, arg2: budget, message: scenario);
        }

        [Test]
        public void ToolJson_IsWhatAProviderReceives()
        {
            string json =
                PromptTokenCostMeter.ToProviderToolsJson(tool: new InventoryLlmTool(provider: new EmptyInventory()));

            StringAssert.StartsWith(expected: "[{\"type\":\"function\",\"function\":{\"name\":\"get_inventory\"",
                actual: json);
            Assert.Greater(arg1: new PromptTokenCostMeter().CountTool(tool: new WaitLlmTool()), arg2: 0);
        }

        [Test]
        public void Document_HasAMeasuredRowForEveryShippedSkillAndCoreTool()
        {
            string document = CompactTableRows(document: ReadRepositoryFile(relativePath: DocumentPath));
            List<string> labels = new();
            foreach ((string name, _, _, _) in Skills)
            {
                labels.Add(item: name + " instructions (Resources)");
                labels.Add(item: name + " read_skill result");
            }

            foreach ((string name, _) in CoreToolContracts()) labels.Add(item: "`" + name + "`");

            foreach (string label in labels)
                Assert.IsTrue(condition: Regex.IsMatch(input: document,
                    pattern: @"^\| " + Regex.Escape(str: label) + @" \| \d+ \| \d+ \| [1-9]\d* \|",
                    options: RegexOptions.Multiline), message: "the cost table has no measured row for " + label);
        }

        [Test]
        public void CompactTableRows_ReadsAPaddedTableAsTheGeneratorWritesIt()
        {
            const string padded = "| Tool contract | Characters |\r\n|---------------|:----------:|\r\n" +
                                  "| `wait`        | 561        |  \nprose | stays as written\n";

            Assert.AreEqual(expected: "| Tool contract | Characters |\n|---|---|\n| `wait` | 561 |\nprose | stays as written\n",
                actual: CompactTableRows(document: padded));
        }

        /// <summary>Prints the current tables; paste them into the document after a skill or tool changes.</summary>
        [Test]
        [Explicit(reason: "Prints the regenerated cost tables for the document.")]
        public void PrintCurrentTables()
        {
            string tables = GenerateTables(meter: new PromptTokenCostMeter());
            TestContext.Write(value: tables);
            string document = CompactTableRows(document: ReadRepositoryFile(relativePath: DocumentPath));
            Assert.IsTrue(condition: document.Contains(value: tables.Trim()),
                message: "the document is out of date; replace its generated tables with the output above");
        }

        private sealed class EmptyInventory : InventoryTool.IInventoryProvider
        {
            public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new List<InventoryTool.InventoryItem>());
            }
        }
    }
}
