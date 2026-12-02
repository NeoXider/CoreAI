using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
#if COREAI_LLM
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
#endif
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The "Rbx API" skill is read in parts: a bare <c>read_skill("Rbx API")</c> returns the core rules and the
    /// section list, and <c>read_skill("Rbx API", section)</c> returns one section. Each read has a regression
    /// budget to catch growth in the text paid by routine requests.
    /// </summary>
    public sealed class RbxApiSkillTieredReadEditModeTests
    {
        private const string BeforeTextVariable = "COREAI_RBX_SKILL_BEFORE";

        private const int SectionReadBudgetChars = 16_000;
        private const int LegacyHardCapChars = 8000;

        /// <summary>The skill exactly as <c>CoreAiModsInstaller</c> builds it from the shipped text.</summary>
        internal static SkillSet ShippedSkill()
        {
            return SkillSet.FromTextContent(name: BuiltInRbxApiSkillText.SkillName,
                description: BuiltInRbxApiSkillText.SkillDescription,
                instructionsContent: BuiltInRbxApiSkillText.Instructions);
        }

        /// <summary>The same facts as one document: the shape the skill had before it was tiered.</summary>
        private static SkillSet WholeSkillAsOneDocument()
        {
            return new SkillSet(name: BuiltInRbxApiSkillText.SkillName,
                description: BuiltInRbxApiSkillText.SkillDescription,
                instructions: ShippedSkill().Instructions);
        }

        private static string Read(SkillSet skill, string section = null)
        {
            return ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill }, skillName: skill.Name, section: section);
        }

        private static IEnumerable<string> SectionNames()
        {
            return ShippedSkill().Sections.Skip(count: 1).Select(section => section.Name).ToArray();
        }

        /// <summary>The three measured turns: the reads each one makes (null is the bare core read).</summary>
        internal static readonly (string Turn, string[] Reads)[] MeasuredTurns =
        {
            ("Move a part", new string[] { null }),
            ("Build a watchtower at the crosshair", new[] { null, "terrain", "building" }),
            ("Make a HUD with a hotbar", new[] { null, "uxml" })
        };

        [Test]
        public void ShippedSkill_IsReadInSections_CoreFirst()
        {
            SkillSet skill = ShippedSkill();

            Assert.AreEqual(expected: "core", actual: skill.Sections[index: 0].Name);
            Assert.GreaterOrEqual(arg1: skill.Sections.Count, arg2: 10);
            foreach (string needed in new[] { "terrain", "building", "uxml", "gui", "input", "camera", "characters" })
                Assert.IsTrue(condition: skill.TryGetSection(sectionName: needed, section: out _),
                    message: "the skill has a '" + needed + "' section");
        }

        [Test]
        public void BareRead_ReturnsTheCoreAndTheSectionList_WithinTheSectionBudget()
        {
            string json = Read(skill: ShippedSkill());
            JObject result = JObject.Parse(json: json);

            Assert.LessOrEqual(arg1: json.Length, arg2: SectionReadBudgetChars,
                message: "Move text out of 00-core.md into a section and rerun tools/generate_skills.py.");
            Assert.AreEqual(expected: "core", actual: result.Value<string>(key: "section"));
            string core = result.Value<string>(key: "instructions");
            StringAssert.Contains(expected: "1 stud = 0.28 m", actual: core);
            StringAssert.Contains(expected: "read_skill('Rbx API', section='<name>')", actual: core);
            StringAssert.DoesNotContain(expected: "WriteVoxels(region", actual: core,
                message: "section bodies stay out of the core read");
            CollectionAssert.AreEqual(expected: SectionNames().ToArray(),
                actual: result[propertyName: "sections"].ToObject<string[]>());
        }

        [Test]
        public void CoreRead_SetsTheLiveBuildRules()
        {
            JObject result = JObject.Parse(json: Read(skill: ShippedSkill()));
            string core = result.Value<string>(key: "instructions");
            foreach (string rule in new[]
                     {
                         "progress in the same turn or name the blocker", "required planning, reads and checks",
                         "first safe edit small",
                         "Read each needed skill section once per task", "clean mod logs",
                         "after the delay", "not yet verified", "CanTouch", "CanQuery", "CastShadow",
                         "Never write the state", "BlockWorldPlayerCell", "ScreenGuis for overlaps and off-screen elements",
                         "player-screen capture for controls outside the tree"
                     })
                StringAssert.Contains(expected: rule, actual: core);
        }

        [Test]
        public void BuildingSection_PinsTheScaleAndPartialEditChecks()
        {
            string building = JObject.Parse(json: Read(skill: ShippedSkill(), section: "building"))
                .Value<string>(key: "instructions");
            StringAssert.Contains(expected: "state the planned size before editing", actual: building);
            StringAssert.Contains(expected: "1.12 m per cell", actual: building);
            StringAssert.Contains(expected: "10 m terrain build rounds to 9 cells", actual: building);
            StringAssert.Contains(expected: "read the cells it already changed", actual: building);
        }

        [Test]
        public void AiAndVehicleSections_CoverTheLiveQaFailures()
        {
            string ai = JObject.Parse(json: Read(skill: ShippedSkill(), section: "ai")).Value<string>(key: "instructions");
            StringAssert.Contains(expected: "capabilities: Read, Gameplay, WorldEdit, Ai", actual: ai);
            StringAssert.Contains(expected: "no tools or camera", actual: ai);
            StringAssert.Contains(expected: "JsonSchema = schema", actual: ai);
            StringAssert.Contains(expected: "voice:Say", actual: ai);

            string vehicles = JObject.Parse(json: Read(skill: ShippedSkill(), section: "vehicles"))
                .Value<string>(key: "instructions");
            StringAssert.Contains(expected: "E opens inventory and left click breaks the hull", actual: vehicles);
            StringAssert.Contains(expected: "thrust, steering, landing and dismount", actual: vehicles);
            StringAssert.DoesNotContain(expected: "Use E to board", actual: vehicles);
        }

        [TestCaseSource(sourceName: nameof(SectionNames))]
        public void SectionRead_FitsTheSectionBudget_AndHoldsOnlyThatSection(string section)
        {
            string json = Read(skill: ShippedSkill(), section: section);
            JObject result = JObject.Parse(json: json);

            Assert.IsTrue(condition: result.Value<bool>(key: "success"), message: json);
            Assert.LessOrEqual(arg1: json.Length, arg2: SectionReadBudgetChars,
                message: $"Split the '{section}' section and rerun tools/generate_skills.py.");
            Assert.AreEqual(expected: section, actual: result.Value<string>(key: "section"));
            string body = result.Value<string>(key: "instructions");
            StringAssert.DoesNotContain(expected: "<!-- section:", actual: body);
            StringAssert.DoesNotContain(expected: "## Rules\n- Coordinates are in STUDS", actual: body,
                message: "the core is not repeated");
        }

        [Test]
        public void EverySection_IsListedInTheCore_WithItsSummary()
        {
            SkillSet skill = ShippedSkill();
            string core = skill.Sections[index: 0].Content;

            foreach (SkillSection section in skill.Sections.Skip(count: 1))
            {
                string summary = section.Content.Split(separator: '\n')[0].Substring(startIndex: 2);
                StringAssert.Contains(expected: "- " + section.Name + ": " + summary, actual: core,
                    message: "a weak model picks a section by its line in the core");
            }
        }

        [Test]
        public void TheWholeSkillAsOneDocument_ExceedsTheSectionBudget()
        {
            int whole = Read(skill: WholeSkillAsOneDocument()).Length;

            Assert.Greater(arg1: whole, arg2: SectionReadBudgetChars * 4,
                message: "Keep the tiered reads so routine requests pay for only the sections they use.");
        }

        [Test]
        public void UnknownSection_FailsAndListsTheRealOnes()
        {
            JObject result = JObject.Parse(json: Read(skill: ShippedSkill(), section: "voxels"));

            Assert.IsFalse(condition: result.Value<bool>(key: "success"));
            CollectionAssert.Contains(collection: result[propertyName: "sections"].ToObject<string[]>(),
                actual: "terrain");
        }

        [Test]
        public void MeasuredTurns_CostLessThanTheWholeSkill()
        {
            PromptTokenCostMeter meter = new();
            string whole = Read(skill: WholeSkillAsOneDocument());

            foreach ((string turn, string[] reads) in MeasuredTurns)
            {
                string[] blocks = reads.Select(section => Read(skill: ShippedSkill(), section: section)).ToArray();
                int characters = blocks.Sum(block => block.Length);
                int tokens = blocks.Sum(block => meter.CountText(text: block));

                Assert.Less(arg1: characters * 4, arg2: whole.Length,
                    message: turn + ": a turn pays for its sections, not for all of them");
                Assert.Less(arg1: tokens * 4, arg2: meter.CountText(text: whole), message: turn);
                TestContext.Write(value: $"{turn}: previous {blocks.Sum(LegacyDeliveryLength)}, current {characters} chars.\n");
            }
        }

        private static int LegacyDeliveryLength(string block)
        {
            if (block.Length <= LegacyHardCapChars) return block.Length;

            int shown = char.IsHighSurrogate(c: block[index: LegacyHardCapChars - 1])
                ? LegacyHardCapChars - 1 : LegacyHardCapChars;
            string note = $"[Result cut: only the first {shown} of {block.Length} characters are below; the rest is missing. " +
                          "Do not repeat this call; ask for less instead (a narrower filter, a range or a smaller count).]\n";
            return shown + note.Length + $"\n...[truncated: {block.Length} chars total -> {shown} shown]".Length;
        }

        /// <summary>
        /// Prints the before/after table of the three measured turns with CoreAI's own counter. Set
        /// COREAI_RBX_SKILL_BEFORE to a file with the pre-tiering text to measure that text as the "before".
        /// </summary>
        [Test]
        [Explicit(reason: "Prints the measured turns for the token-cost document.")]
        public void PrintMeasuredTurns()
        {
            PromptTokenCostMeter meter = new();
            string beforeText = BuiltInRbxApiSkillText.Instructions;
            string beforeLabel = "the same text as one document";
            string beforePath = Environment.GetEnvironmentVariable(variable: BeforeTextVariable);
            if (!string.IsNullOrWhiteSpace(value: beforePath) && File.Exists(path: beforePath))
            {
                beforeText = Encoding.UTF8.GetString(bytes: File.ReadAllBytes(path: beforePath));
                beforeLabel = Path.GetFileName(path: beforePath);
            }

            SkillSet before = new(name: BuiltInRbxApiSkillText.SkillName,
                description: BuiltInRbxApiSkillText.SkillDescription,
                instructions: beforeText == BuiltInRbxApiSkillText.Instructions
                    ? ShippedSkill().Instructions
                    : beforeText);
            string beforeJson = Read(skill: before);
            string beforeDelivered = beforeJson.Length > LegacyHardCapChars
                ? beforeJson.Substring(startIndex: 0, length: LegacyHardCapChars) + "\n...[truncated: " + beforeJson.Length +
                  " chars total -> " +
                  LegacyHardCapChars + " shown]"
                : beforeJson;

            StringBuilder table = new();
            table.Append(value: "Counter: ")
                .Append(value: meter.IsExact ? "BPE (" + meter.Model + ")" : "BpeTokenCounter fallback estimator")
                .Append(value: "; before = ").Append(value: beforeLabel).Append(value: '\n').Append(value: '\n');
            table.Append(value: "| Turn | Reads | Before: characters | Before: tokens | Before as delivered (cap ")
                .Append(value: LegacyHardCapChars)
                .Append(value: "): tokens | After: characters | After: tokens |\n|---|---|---|---|---|---|---|\n");
            foreach ((string turn, string[] reads) in MeasuredTurns)
            {
                int characters = reads.Sum(section => Read(skill: ShippedSkill(), section: section).Length);
                int tokens = reads.Sum(section => meter.CountText(text: Read(skill: ShippedSkill(), section: section)));
                string readList = string.Join(separator: " + ", values: reads.Select(section => section ?? "core"));
                table.Append(value: "| ").Append(value: turn).Append(value: " | ").Append(value: readList)
                    .Append(value: " | ").Append(value: beforeJson.Length)
                    .Append(value: " | ").Append(value: meter.CountText(text: beforeJson)).Append(value: " | ")
                    .Append(value: meter.CountText(text: beforeDelivered))
                    .Append(value: " | ").Append(value: characters).Append(value: " | ").Append(value: tokens)
                    .Append(value: " |\n");
            }

            table.Append(value: '\n').Append(value: "| Read | Characters | Tokens |\n|---|---|---|\n");
            foreach (SkillSection section in ShippedSkill().Sections)
            {
                string json = Read(skill: ShippedSkill(), section: section.Name == "core" ? null : section.Name);
                table.Append(value: "| ").Append(value: section.Name == "core" ? "core (bare read)" : section.Name)
                    .Append(value: " | ")
                    .Append(value: json.Length).Append(value: " | ").Append(value: meter.CountText(text: json))
                    .Append(value: " |\n");
            }

            TestContext.Write(value: table.ToString());
        }

#if COREAI_LLM
        [Test]
        public async Task ScriptedTurn_ReadsTheCoreThenOneSection_EachArrivingWhole()
        {
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: new[] { ShippedSkill() });
            ScriptedModel model = new(iteration => iteration switch
            {
                1 => Call(callId: "call-core",
                    arguments: new Dictionary<string, object> { [key: "skill_name"] = "Rbx API" }),
                2 => Call(callId: "call-terrain",
                    arguments: new Dictionary<string, object>
                        { [key: "skill_name"] = "Rbx API", [key: "section"] = "terrain" }),
                _ => new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    content: "Built."))
            });

            await RunTurnAsync(model: model, readSkill: readSkill, userText: "Dig a stone cave under the crosshair.");

            Assert.AreEqual(expected: 3, actual: model.Requests.Count, message: "core read, section read, answer");
            string core = ResultOf(request: model.Requests[index: 1], callId: "call-core");
            StringAssert.Contains(expected: "\"section\":\"core\"", actual: core);
            StringAssert.Contains(expected: "- terrain: ", actual: core,
                message: "the core lists the section the model reads next");
            StringAssert.DoesNotContain(expected: "...[truncated:", actual: core);
            StringAssert.DoesNotContain(expected: "WriteVoxels(region", actual: core);
            string terrain = ResultOf(request: model.Requests[index: 2], callId: "call-terrain");
            StringAssert.Contains(expected: "\"section\":\"terrain\"", actual: terrain);
            StringAssert.Contains(expected: "WriteVoxels(region", actual: terrain);
            StringAssert.DoesNotContain(expected: "...[truncated:", actual: terrain);
            StringAssert.DoesNotContain(expected: "UxmlService:CreateScreen", actual: terrain,
                message: "no other section rides along");
        }

        [Test]
        public async Task ScriptedTurn_TheSameTextAsOneDocument_ArrivesWhole()
        {
            SkillSet skill = WholeSkillAsOneDocument();
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: new[] { skill });
            ScriptedModel model = new(iteration => iteration == 1
                ? Call(callId: "call-whole",
                    arguments: new Dictionary<string, object> { [key: "skill_name"] = "Rbx API" })
                : new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    content: "Built.")));

            await RunTurnAsync(model: model, readSkill: readSkill, userText: "Dig a stone cave under the crosshair.");

            string whole = ResultOf(request: model.Requests[index: 1], callId: "call-whole");
            Assert.AreEqual(expected: Read(skill: skill), actual: whole);
            StringAssert.Contains(expected: "WriteVoxels(region", actual: whole);
            TestContext.Write(value: $"Whole Rbx API tool block: previous {LegacyDeliveryLength(block: whole)}, " +
                                     $"current {whole.Length} chars.\n");
        }

        [TestCase(0, 0)]
        [TestCase(8000, 16_384)]
        [TestCase(8000, 4096)]
        public async Task ScriptedTurn_LongSkillReadOnlyCutsWhenTheWindowRequiresIt(int hardCap, int window)
        {
            SkillSet skill = new(name: "Long", description: "Long skill", instructions: new string(c: 's', count: 40_000));
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: new[] { skill });
            ScriptedModel model = new(iteration => iteration == 1
                ? Call(callId: "skill", arguments: new Dictionary<string, object> { [key: "skill_name"] = skill.Name })
                : new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "Done.")));

            await RunTurnAsync(model: model, readSkill: readSkill, userText: "Read the skill.", hardCap: hardCap,
                window: window);

            string delivered = ResultOf(request: model.Requests[index: 1], callId: "skill");
            if (window == 4096)
            {
                JObject cut = JObject.Parse(json: delivered);
                Assert.AreEqual(expected: "partial", actual: cut.Value<string>(key: "delivery_status"));
                StringAssert.Contains(expected: "context-window safety net", actual: cut.Value<string>(key: "notice"));
            }
            else
                Assert.AreEqual(expected: Read(skill: skill), actual: delivered);
        }

        private static async Task RunTurnAsync(ScriptedModel model, ILlmTool readSkill, string userText,
            int hardCap = 0, int window = 0)
        {
            SmartToolCallingChatClient client = new(innerClient: model, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = hardCap }, allowDuplicateToolCalls: true,
                tools: new List<ILlmTool> { readSkill }, roleId: BuiltInAgentRoleIds.Agent,
                maxConsecutiveErrors: 3)
            {
                LoopCompaction = new ToolLoopCompactionOptions { ContextWindowTokens = window }
            };
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)readSkill).CreateAIFunction() }
            };
            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: userText) },
                options: options,
                cancellationToken: CancellationToken.None);
        }

        private static MEAI.ChatResponse Call(string callId, IDictionary<string, object> arguments)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                    { new MEAI.FunctionCallContent(callId: callId, name: "read_skill", arguments: arguments) }));
        }

        private static string ResultOf(IEnumerable<MEAI.ChatMessage> request, string callId)
        {
            List<MEAI.FunctionResultContent> results = request.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>().Where(result => result.CallId == callId).ToList();
            Assert.AreEqual(expected: 1, actual: results.Count, message: "call " + callId + " is answered once");
            return results[index: 0].Result?.ToString() ?? "";
        }

        /// <summary>A recorded model: answers request N with the scripted response for N, keeping each request.</summary>
        private sealed class ScriptedModel : MEAI.IChatClient
        {
            private readonly Func<int, MEAI.ChatResponse> _script;

            public ScriptedModel(Func<int, MEAI.ChatResponse> script)
            {
                _script = script;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: messages.ToList());
                return Task.FromResult(result: _script(arg: Requests.Count));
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
#endif
    }
}
