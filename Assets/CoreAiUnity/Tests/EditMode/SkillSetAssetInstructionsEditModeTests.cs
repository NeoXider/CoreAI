using System;
using CoreAI.Ai;
using CoreAI.Unity;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers a skill written across several documents: the Inspector accepts more than one
    /// instruction file, and a skill that still uses exactly one keeps its text byte-for-byte.
    /// </summary>
    public sealed class SkillSetAssetInstructionsEditModeTests
    {
        private SkillSetAsset _asset;
        private TextAsset _overview;
        private TextAsset _details;
        private TextAsset _empty;

        [SetUp]
        public void SetUp()
        {
            _asset = ScriptableObject.CreateInstance<SkillSetAsset>();
            _overview = new TextAsset(text: "Alpha body.") { name = "overview" };
            _details = new TextAsset(text: "Beta body.") { name = "details" };
            _empty = new TextAsset(text: "   ") { name = "blank" };
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(obj: _asset);
            UnityEngine.Object.DestroyImmediate(obj: _overview);
            UnityEngine.Object.DestroyImmediate(obj: _details);
            UnityEngine.Object.DestroyImmediate(obj: _empty);
        }

        private void Apply(TextAsset primary, params TextAsset[] additional)
        {
            _asset.SetInstructionAssets(primary: primary, additional: additional);
        }

        [Test]
        public void SingleInstructionFile_KeepsItsTextExactly()
        {
            // WHY: adding a heading to a one-file skill would silently rewrite the instructions of
            // every asset that already exists in a project.
            Apply(primary: _overview);

            Assert.AreEqual(expected: "Alpha body.", actual: _asset.Instructions);
        }

        [Test]
        public void SeveralInstructionFiles_JoinInOrderUnderTheirOwnHeadings()
        {
            Apply(primary: _overview, _details);

            Assert.AreEqual(expected: "## overview\nAlpha body.\n\n## details\nBeta body.",
                actual: _asset.Instructions);
        }

        [Test]
        public void JoinedInstructions_MatchTheEngineFreeJoiner()
        {
            // The Unity asset and SkillSet.FromTextParts must produce the same document, or the same
            // skill would read differently depending on which door it came through.
            Apply(primary: _overview, _details);

            string expected = SkillSet.JoinInstructionParts(namedParts: new[]
            {
                new System.Collections.Generic.KeyValuePair<string, string>(key: "overview", value: "Alpha body."),
                new System.Collections.Generic.KeyValuePair<string, string>(key: "details", value: "Beta body.")
            });

            Assert.AreEqual(expected: expected, actual: _asset.Instructions);
        }

        [Test]
        public void EmptyAndUnassignedSlots_AreSkipped()
        {
            Apply(primary: _overview, null, _empty, _details);

            Assert.AreEqual(expected: "## overview\nAlpha body.\n\n## details\nBeta body.",
                actual: _asset.Instructions);
        }

        [Test]
        public void NoInstructionFiles_FallsBackToTheInlineField()
        {
            _asset.ApplyDefinition(definition: new SkillSetDefinition
                { Instructions = "Typed straight into the Inspector." });
            Apply(primary: null);

            Assert.AreEqual(expected: "Typed straight into the Inspector.", actual: _asset.Instructions);
        }

        [Test]
        public void ApplyDefinition_ClearsEveryFileReference()
        {
            Apply(primary: _overview, _details);
            _asset.ApplyDefinition(definition: new SkillSetDefinition
            {
                Name = "Rewritten",
                Description = "d",
                Instructions = "Replacement body."
            });

            Assert.AreEqual(expected: "Replacement body.", actual: _asset.Instructions,
                message: "a definition carries the whole body inline, so stale files must not be appended to it");
        }

        [Test]
        public void BuiltSkillSet_CarriesTheJoinedInstructions()
        {
            _asset.ApplyDefinition(definition: new SkillSetDefinition
                { Name = "MultiDoc", Description = "Written across two files" });
            Apply(primary: _overview, _details);

            SkillSet skill = _asset.BuildSkillSet();

            Assert.AreEqual(expected: "MultiDoc", actual: skill.Name);
            Assert.That(actual: skill.Instructions, expression: Does.Contain(expected: "## overview"));
            Assert.That(actual: skill.Instructions, expression: Does.Contain(expected: "## details"));
        }

        [Test]
        public void DefinitionRoundtrip_PreservesCompleteEntryAndRelativeReferences()
        {
            _asset.SetInstructionAssets(primary: _overview, additional: new[] { _details }, primaryPath: "SKILL.md",
                additionalPaths: new[] { "references/api.md" });
            SkillSetDefinition definition = _asset.ToSkillDefinition();
            _asset.ApplyDefinition(definition: definition);
            SkillSet skill = _asset.BuildSkillSet();
            Assert.AreEqual(expected: _overview.text, actual: skill.Sections[index: 0].Content);
            Assert.AreEqual(expected: "SKILL.md", actual: skill.Sections[index: 0].Name);
            Assert.IsTrue(condition: skill.TryGetSection(sectionName: "references/api.md",
                section: out SkillSection reference));
            Assert.AreEqual(expected: _details.text, actual: reference.Content);
            Assert.AreEqual(expected: skill.Instructions, actual: definition.BuildSkillSet().Instructions);
        }

        [Test]
        public void MissingPrimary_DoesNotPromoteReferenceToEntry()
        {
            _asset.SetInstructionAssets(primary: null, additional: new[] { _details }, primaryPath: "SKILL.md",
                additionalPaths: new[] { "references/api.md" });
            SkillSet skill = _asset.BuildSkillSet();
            Assert.AreEqual(expected: "SKILL.md", actual: skill.Sections[index: 0].Name);
            Assert.AreEqual(expected: "", actual: skill.Sections[index: 0].Content);
            Assert.AreEqual(expected: _details.text, actual: skill.Sections[index: 1].Content);
        }

        [Test]
        public void SingleFileBuiltSkill_PreservesExactText()
        {
            Apply(primary: _overview);
            Assert.AreEqual(expected: _overview.text, actual: _asset.BuildSkillSet().Instructions);
        }
    }
}
