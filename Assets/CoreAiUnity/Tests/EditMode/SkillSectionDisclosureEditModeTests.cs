using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Progressive disclosure for a skill written across several documents: <c>read_skill</c> hands
    /// back the entry document plus an index, and one section only when asked.
    /// <para>
    /// WHY these are pinned: the whole point is that a reader stops paying for four documents to use
    /// one. A regression here is silent — the answer still looks correct, it is just the whole blob
    /// again — so the size relationship is asserted, not just the shape.
    /// </para>
    /// </summary>
    public sealed class SkillSectionDisclosureEditModeTests
    {
        private static DelegateLlmTool MakeTool(string name)
        {
            return new DelegateLlmTool(name: name, description: "Test tool: " + name, action: new Action(() => { }));
        }

        private static SkillSet MultiDocSkill()
        {
            return SkillSet.FromTextParts(name: "Quiz", description: "Quizzes and tests",
                namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: "overview.md", value: "ENTRY_BODY: start here."),
                    new KeyValuePair<string, string>(key: "scoring.md", value: "SCORING_BODY: how points work."),
                    new KeyValuePair<string, string>(key: "edge-cases.md", value: "EDGE_BODY: the awkward ones."),
                    new KeyValuePair<string, string>(key: "blank.md", value: "   ")
                },
                MakeTool(name: "ask_question"));
        }

        private static async Task<JObject> ReadSkillAsync(SkillSet skill, string section = null, bool all = false)
        {
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new[] { skill });
            AIFunction function = ((IAIFunctionLlmTool)tool).CreateAIFunction();
            Dictionary<string, object> args = new() { [key: "skill_name"] = skill.Name };
            args[key: "all"] = all;
            if (section != null) args[key: "section"] = section;

            object result = await function.InvokeAsync(arguments: new AIFunctionArguments(arguments: args),
                cancellationToken: CancellationToken.None);
            return JObject.Parse(json: result?.ToString() ?? "{}");
        }

        [Test]
        public void MultiDocSkill_KeepsItsPartsAddressable()
        {
            SkillSet skill = MultiDocSkill();

            Assert.AreEqual(expected: 3, actual: skill.Sections.Count,
                message: "the whitespace-only part must not become an index entry that fetches nothing");
            Assert.AreEqual(expected: "overview.md", actual: skill.Sections[index: 0].Name);
            Assert.IsTrue(condition: skill.TryGetSection(sectionName: "SCORING.MD", section: out SkillSection scoring),
                message: "section lookup is case-insensitive, like the skill name lookup");
            Assert.AreEqual(expected: "SCORING_BODY: how points work.", actual: scoring.Content);
            Assert.IsFalse(condition: skill.TryGetSection(sectionName: "nope.md", section: out _));
        }

        [Test]
        public void SingleDocSkill_HasExactlyOneSection()
        {
            SkillSet skill = new(name: "Plain", description: "One document", instructions: "THE BODY",
                MakeTool(name: "t"));

            Assert.AreEqual(expected: 1, actual: skill.Sections.Count);
            Assert.AreEqual(expected: "THE BODY", actual: skill.Sections[index: 0].Content);
        }

        [Test]
        public async Task ReadSkill_OnAMultiDocSkill_ReturnsTheEntryDocumentAndAnIndex()
        {
            JObject response = await ReadSkillAsync(skill: MultiDocSkill());

            Assert.IsTrue(condition: response[propertyName: "success"].Value<bool>());
            Assert.AreEqual(expected: "overview.md", actual: response[propertyName: "section"].Value<string>());
            StringAssert.Contains(expected: "ENTRY_BODY",
                actual: response[propertyName: "instructions"].Value<string>());
            Assert.That(actual: response[propertyName: "instructions"].Value<string>(),
                expression: Does.Not.Contain(expected: "SCORING_BODY"),
                message: "the other documents must NOT arrive with the entry one — that is the whole point");
            Assert.That(actual: response[propertyName: "instructions"].Value<string>(),
                expression: Does.Not.Contain(expected: "EDGE_BODY"));

            string[] sections = response[propertyName: "sections"].ToObject<string[]>();
            CollectionAssert.AreEqual(expected: new[] { "scoring.md", "edge-cases.md" }, actual: sections,
                message: "the index lists the remaining documents in order, entry excluded");
        }

        [Test]
        public async Task ReadSkill_WithASectionName_ReturnsThatDocumentAlone()
        {
            JObject response = await ReadSkillAsync(skill: MultiDocSkill(), section: "edge-cases.md");

            Assert.IsTrue(condition: response[propertyName: "success"].Value<bool>());
            Assert.AreEqual(expected: "edge-cases.md", actual: response[propertyName: "section"].Value<string>());
            StringAssert.Contains(expected: "EDGE_BODY",
                actual: response[propertyName: "instructions"].Value<string>());
            Assert.That(actual: response[propertyName: "instructions"].Value<string>(),
                expression: Does.Not.Contain(expected: "ENTRY_BODY"));
            Assert.That(actual: response[propertyName: "instructions"].Value<string>(),
                expression: Does.Not.Contain(expected: "SCORING_BODY"));
        }

        [Test]
        public async Task ReadSkill_StagedAnswer_IsSmallerThanTheWholeSkill()
        {
            // WHY: the size relationship IS the feature. A regression that quietly returns the blob
            // again would pass every shape assertion above.
            SkillSet skill = MultiDocSkill();
            JObject staged = await ReadSkillAsync(skill: skill);

            int stagedLength = staged[propertyName: "instructions"].Value<string>().Length;
            Assert.Less(arg1: stagedLength, arg2: skill.Instructions.Length,
                message: "the entry document must cost less than the assembled skill");
        }

        [Test]
        public async Task ReadSkill_WithAnUnknownSection_FailsAndListsTheRealOnes()
        {
            JObject response = await ReadSkillAsync(skill: MultiDocSkill(), section: "does-not-exist.md");

            Assert.IsFalse(condition: response[propertyName: "success"].Value<bool>());
            StringAssert.Contains(expected: "does-not-exist.md",
                actual: response[propertyName: "error"].Value<string>());
            CollectionAssert.Contains(collection: response[propertyName: "sections"].ToObject<string[]>(),
                actual: "scoring.md",
                message: "a wrong section name must show the reader what it could have asked for");
        }

        [Test]
        public async Task ReadSkill_OnASingleDocSkill_IsUnchanged()
        {
            // The backward-compatibility guard: staging must not alter an existing one-document skill.
            SkillSet skill = new(name: "Plain", description: "One document", instructions: "THE WHOLE BODY",
                MakeTool(name: "t"));
            JObject response = await ReadSkillAsync(skill: skill);

            Assert.IsTrue(condition: response[propertyName: "success"].Value<bool>());
            Assert.AreEqual(expected: "THE WHOLE BODY", actual: response[propertyName: "instructions"].Value<string>());
            Assert.IsNull(anObject: response[propertyName: "sections"],
                message: "a one-document skill must advertise no index");
            Assert.IsNull(anObject: response[propertyName: "section"], message: "and must not claim to be a fragment");
        }

        [Test]
        public async Task ReadSkill_ToolsAreListedOnEveryStage()
        {
            // WHY: the tools must not be staged away. A reader that fetched one section still needs to
            // know what it can call, or the staging would cost it a round trip to find out.
            JObject entry = await ReadSkillAsync(skill: MultiDocSkill());
            JObject section = await ReadSkillAsync(skill: MultiDocSkill(), section: "scoring.md");

            Assert.AreEqual(expected: "ask_question",
                actual: entry[propertyName: "tools"][key: 0][key: "tool_name"].Value<string>());
            Assert.AreEqual(expected: "ask_question",
                actual: section[propertyName: "tools"][key: 0][key: "tool_name"].Value<string>());
        }

        [Test]
        public async Task ReadAll_ReturnsEveryDocumentExactlyOnceAndRejectsSectionConflict()
        {
            SkillSet skill = MultiDocSkill();
            JObject all = await ReadSkillAsync(skill: skill, all: true);
            Assert.IsTrue(condition: all[propertyName: "success"].Value<bool>());
            Assert.AreEqual(expected: skill.Instructions, actual: all[propertyName: "instructions"].Value<string>());
            CollectionAssert.AreEqual(expected: new[] { "overview.md", "scoring.md", "edge-cases.md" },
                actual: all[propertyName: "sections"].ToObject<string[]>());
            JObject conflict = await ReadSkillAsync(skill: skill, section: "scoring.md", all: true);
            Assert.IsFalse(condition: conflict[propertyName: "success"].Value<bool>());
            Assert.IsNull(anObject: conflict[propertyName: "instructions"]);
        }

        [Test]
        public async Task EmptyEntry_IsNotReplacedByReference()
        {
            SkillSet skill = SkillSet.FromTextParts(name: "empty-entry", description: "", namedParts: new[]
            {
                new KeyValuePair<string, string>(key: "SKILL.md", value: ""),
                new KeyValuePair<string, string>(key: "references/api.md", value: "reference")
            });
            JObject response = await ReadSkillAsync(skill: skill);
            Assert.AreEqual(expected: "SKILL.md", actual: response[propertyName: "section"].Value<string>());
            Assert.AreEqual(expected: "", actual: response[propertyName: "instructions"].Value<string>());
            CollectionAssert.Contains(collection: response[propertyName: "sections"].ToObject<string[]>(),
                actual: "references/api.md");
        }

        [TestCase(arg: "../secret.md")]
        [TestCase(arg: "/absolute.md")]
        [TestCase(arg: "C:/secret.md")]
        [TestCase(arg: "references//api.md")]
        public void InvalidDocumentPaths_AreRejected(string path)
        {
            Assert.Throws<ArgumentException>(() => SkillSet.FromTextParts(name: "paths", description: "",
                namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: path, value: "body")
                }));
        }

        [Test]
        public void DuplicateNormalizedPaths_AreRejected()
        {
            Assert.Throws<ArgumentException>(() => SkillSet.FromTextParts(name: "paths", description: "",
                namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: "references\\api.md", value: "one"),
                    new KeyValuePair<string, string>(key: "References/api.md", value: "two")
                }));
        }

        [Test]
        public void FileLoader_RetainsDirectoriesForEqualBasenames()
        {
            string root = System.IO.Path.Combine(path1: System.IO.Path.GetTempPath(),
                path2: "coreai-skill-" + Guid.NewGuid().ToString(format: "N"));
            try
            {
                System.IO.Directory.CreateDirectory(path: System.IO.Path.Combine(path1: root, path2: "a"));
                System.IO.Directory.CreateDirectory(path: System.IO.Path.Combine(path1: root, path2: "b"));
                System.IO.File.WriteAllText(path: System.IO.Path.Combine(path1: root, path2: "SKILL.md"),
                    contents: "entry");
                System.IO.File.WriteAllText(path: System.IO.Path.Combine(path1: root, path2: "a", path3: "api.md"),
                    contents: "first");
                System.IO.File.WriteAllText(path: System.IO.Path.Combine(path1: root, path2: "b", path3: "api.md"),
                    contents: "second");
                SkillSet skill = SkillSet.FromFiles(name: "files", description: "", baseDirectory: root,
                    instructionFilePaths: new[] { "SKILL.md", "a/api.md", "b/api.md" });
                Assert.IsTrue(condition: skill.TryGetSection(sectionName: "a/api.md", section: out SkillSection first));
                Assert.IsTrue(condition: skill.TryGetSection(sectionName: "b/api.md",
                    section: out SkillSection second));
                Assert.AreEqual(expected: "first", actual: first.Content);
                Assert.AreEqual(expected: "second", actual: second.Content);
            }
            finally
            {
                if (System.IO.Directory.Exists(path: root)) System.IO.Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public void SkillSnapshots_CannotBeMutatedThroughExposedCollections()
        {
            SkillSet skill = MultiDocSkill();
            Assert.Throws<NotSupportedException>(() => ((IList<SkillSection>)skill.Sections).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<ILlmTool>)skill.Tools).Clear());
            string[] names = skill.ToolNames;
            names[0] = "tampered";
            Assert.AreEqual(expected: "ask_question", actual: skill.ToolNames[0]);
        }

        [Test]
        public void DefinitionJsonRoundtrip_PreservesDocumentsWithBothSupportedSerializers()
        {
            SkillSetDefinition definition = new()
            {
                Name = "portable",
                Sections = new[]
                {
                    new SkillSection(name: "SKILL.md", content: "whole entry\nlast line"),
                    new SkillSection(name: "references/api.md", content: "reference")
                }
            };
            SkillSetDefinition newtonsoft = Newtonsoft.Json.JsonConvert.DeserializeObject<SkillSetDefinition>(
                value: Newtonsoft.Json.JsonConvert.SerializeObject(value: definition));
            SkillSetDefinition systemText = System.Text.Json.JsonSerializer.Deserialize<SkillSetDefinition>(
                json: System.Text.Json.JsonSerializer.Serialize(value: definition));
            foreach (SkillSetDefinition restored in new[] { newtonsoft, systemText })
            {
                SkillSet skill = restored.BuildSkillSet();
                Assert.AreEqual(expected: definition.Sections[0].Content, actual: skill.Sections[index: 0].Content);
                Assert.IsTrue(condition: skill.TryGetSection(sectionName: "references/api.md",
                    section: out SkillSection reference));
                Assert.AreEqual(expected: definition.Sections[1].Content, actual: reference.Content);
            }
        }
    }
}
