using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Checks the size of the bare read and each section of every built-in skill, from the C# constants and
    /// shipped Resources text.
    /// </summary>
    public sealed class BuiltInSkillReadsFitTheToolResultCapEditModeTests
    {
        private const string ResourcesFolder = "Assets/CoreAiUnity/Resources/AgentSkills";

        private const int SectionReadBudgetChars = 16_000;

        /// <summary>
        /// Every <c>BuiltIn*SkillText</c> class of the core assembly, found by its shape (the three constants a
        /// built-in skill has), so a new built-in skill is checked without editing this test.
        /// </summary>
        internal static IReadOnlyList<(string Name, string Description, string Instructions)> BuiltInSkills()
        {
            List<(string, string, string)> skills = new();
            foreach (Type type in typeof(SkillSet).Assembly.GetTypes())
            {
                if (!type.IsClass || !type.IsAbstract || !type.IsSealed || !type.Name.StartsWith(value: "BuiltIn") ||
                    !type.Name.EndsWith(value: "SkillText"))
                    continue;

                string name = Constant(type: type, name: "SkillName");
                string description = Constant(type: type, name: "SkillDescription");
                string instructions = Constant(type: type, name: "Instructions");
                if (name != null && description != null && instructions != null)
                    skills.Add(item: (name, description, instructions));
            }

            skills.Sort((left, right) => string.CompareOrdinal(strA: left.Item1, strB: right.Item1));
            return skills;
        }

        private static string Constant(Type type, string name)
        {
            FieldInfo field = type.GetField(name: name, bindingAttr: BindingFlags.Public | BindingFlags.Static);
            return field != null && field.IsLiteral && field.FieldType == typeof(string)
                ? (string)field.GetRawConstantValue()
                : null;
        }

        /// <summary>The reads of one skill that exceed the regression budget.</summary>
        private static List<string> OversizedReads(string origin, string name, string description, string text)
        {
            SkillSet skill = SkillSet.FromTextContent(name: name, description: description, instructionsContent: text);
            List<string> sections = new() { null };
            for (int index = 1; index < skill.Sections.Count; index++)
                sections.Add(item: skill.Sections[index: index].Name);

            List<string> oversized = new();
            foreach (string section in sections)
            {
                string json =
                    ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill }, skillName: name, section: section);
                Assert.IsTrue(condition: JObject.Parse(json: json).Value<bool>(key: "success"),
                    message: origin + " " + name + ": " + json);
                if (json.Length > SectionReadBudgetChars)
                    oversized.Add(item: origin + " '" + name + "' " +
                                        (section == null ? "bare read" : "section " + section) +
                                        ": " + json.Length + " chars > " + SectionReadBudgetChars);
            }

            return oversized;
        }

        [Test]
        public void TheBuiltInSkills_AreFound()
        {
            List<string> names = new();
            foreach ((string name, _, _) in BuiltInSkills()) names.Add(item: name);

            CollectionAssert.IsSubsetOf(subset: new[] { "Full Lua", "Lua Modding", "Rbx API" }, superset: names);
        }

        [Test]
        public void EveryReadOfEveryBuiltInSkill_FitsTheSectionBudget()
        {
            List<string> oversized = new();
            foreach ((string name, string description, string instructions) in BuiltInSkills())
                oversized.AddRange(collection: OversizedReads(origin: "C# constant", name: name,
                    description: description, text: instructions));

            CollectionAssert.IsEmpty(collection: oversized,
                message:
                "split the skill into sections (skill-sources/<Skill>, tools/generate_skills.py) or move text " +
                "out of the oversized section:\n" + string.Join(separator: "\n", values: oversized));
        }

        [Test]
        public void EveryReadOfEveryShippedResourcesSkillText_FitsTheSectionBudget()
        {
            string folder = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: ResourcesFolder);
            Assume.That(condition: Directory.Exists(path: folder),
                message: "the test runs from the project root: " + folder);
            IReadOnlyList<(string Name, string Description, string Instructions)> builtIn = BuiltInSkills();
            List<string> oversized = new();
            string[] files = Directory.GetFiles(path: folder, searchPattern: "*.txt");
            Array.Sort(array: files, comparer: StringComparer.Ordinal);
            Assert.IsNotEmpty(collection: files);
            foreach (string file in files)
            {
                string text = File.ReadAllText(path: file, encoding: Encoding.UTF8)
                    .Replace(oldValue: "\r\n", newValue: "\n");
                string name = Path.GetFileNameWithoutExtension(path: file);
                string description = name;
                foreach ((string skillName, string skillDescription, string instructions) in builtIn)
                    if (string.Equals(a: instructions.Replace(oldValue: "\r\n", newValue: "\n"), b: text,
                            comparisonType: StringComparison.Ordinal))
                    {
                        name = skillName;
                        description = skillDescription;
                    }

                oversized.AddRange(collection: OversizedReads(origin: "Resources " + Path.GetFileName(path: file),
                    name: name, description: description, text: text));
            }

            CollectionAssert.IsEmpty(collection: oversized,
                message: "Split the oversized section in skill-sources and rerun tools/generate_skills.py.\n" +
                         string.Join(separator: "\n", values: oversized));
        }

        [Test]
        public void LuaModding_IsReadInSections_AndItsCommonErrorsAreReachable()
        {
            SkillSet skill = SkillSet.FromTextContent(name: BuiltInLuaModdingSkillText.SkillName,
                description: BuiltInLuaModdingSkillText.SkillDescription,
                instructionsContent: BuiltInLuaModdingSkillText.Instructions);

            Assert.AreEqual(expected: "core", actual: skill.Sections[index: 0].Name);
            JObject bare =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill }, skillName: skill.Name));
            CollectionAssert.Contains(collection: bare[propertyName: "sections"].ToObject<string[]>(),
                actual: "errors");
            StringAssert.Contains(expected: "read_skill('Lua Modding', section='<name>')",
                actual: bare.Value<string>(key: "instructions"));
            StringAssert.Contains(expected: "manage_mods", actual: bare.Value<string>(key: "instructions"),
                message: "the core keeps how to change a mod");
            JObject errors = JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: new[] { skill },
                skillName: skill.Name, section: "errors"));
            StringAssert.Contains(expected: "double-escaped newlines",
                actual: errors.Value<string>(key: "instructions"));
        }
    }
}
