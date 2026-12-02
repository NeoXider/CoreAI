using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// An authored skill's text is changed in part (exact replacement) and by document, without resending the skill.
    /// </summary>
    public sealed class SkillDocumentEditEditModeTests
    {
        private const string Body = "Step one: gather wood.\nStep two: craft planks.\nStep three: build.\n";

        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [Test]
        public async Task Edit_ReplacesTheOnePlace_KeepsTheRest_AndRecordsAVersion()
        {
            SavedSkills saved = new();
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: catalog, saved: saved);
            Assert.IsTrue(condition: (await coordinator.CreateAsync(id: "house", description: "How to build",
                instructions: Body, toolNames: null)).Success);

            SkillAuthoringResult result = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "craft planks", newText: "craft 16 planks", replaceAll: false);

            Assert.IsTrue(condition: result.Success, message: result.Message);
            StringAssert.Contains(expected: "line 2 of 3", actual: result.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: "Step one: gather wood.\nStep two: craft 16 planks.\nStep three: build.\n",
                actual: record.Instructions);
            Assert.AreEqual(expected: 1, actual: record.Version);
            Assert.AreEqual(expected: "How to build", actual: record.Description);
            Assert.AreEqual(expected: 0, actual: record.Sections.Count, message: "one plain text stays one plain text");
            Assert.AreEqual(expected: record.Instructions, actual: catalog.Get(name: "house").Instructions,
                message: "the next read_skill returns the edited text");
        }

        [Test]
        public async Task Edit_ThatDoesNotMatchOnce_ChangesNothing_AndSaysWhereToLook()
        {
            SavedSkills saved = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: new MutableSkillCatalog(), saved: saved);
            await coordinator.CreateAsync(id: "house", description: "", instructions: Body, toolNames: null);

            SkillAuthoringResult missing = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "Step two: craft boards.", newText: "x", replaceAll: false);
            Assert.IsFalse(condition: missing.Success);
            StringAssert.Contains(expected: "was not found", actual: missing.Message);
            StringAssert.Contains(expected: "nothing changed", actual: missing.Message);

            SkillAuthoringResult twice = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "Step", newText: "Stage", replaceAll: false);
            Assert.IsFalse(condition: twice.Success);
            StringAssert.Contains(expected: "occurs 3 times", actual: twice.Message);
            StringAssert.Contains(expected: "1, 2, 3", actual: twice.Message);

            SkillAuthoringResult same = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "build", newText: "build", replaceAll: false);
            Assert.IsFalse(condition: same.Success);

            SkillAuthoringResult empty = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "", newText: "x", replaceAll: false);
            Assert.IsFalse(condition: empty.Success);

            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: Body, actual: record.Instructions);
            Assert.AreEqual(expected: 0, actual: record.Version, message: "a refused edit records no version");

            SkillAuthoringResult all = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "Step", newText: "Stage", replaceAll: true);
            Assert.IsTrue(condition: all.Success, message: all.Message);
            StringAssert.Contains(expected: "3 replacements", actual: all.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out record));
            Assert.AreEqual(expected: Body.Replace(oldValue: "Step", newValue: "Stage"), actual: record.Instructions);
        }

        [Test]
        public async Task Write_AddsAFurtherDocument_ThatIsReadEditedAndRemovedByName()
        {
            SavedSkills saved = new();
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: catalog, saved: saved);
            await coordinator.CreateAsync(id: "house", description: "", instructions: Body, toolNames: null);

            SkillAuthoringResult added = await coordinator.WriteDocumentAsync(id: "house", section: "roof",
                content: "Use stairs for the slope.\n");
            Assert.IsTrue(condition: added.Success, message: added.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            CollectionAssert.AreEqual(expected: new[] { SkillAuthoringCoordinator.MainDocumentName, "roof" },
                actual: record.Sections.Select(selector: section => section.Name).ToArray());
            Assert.AreEqual(expected: Body, actual: record.Sections[index: 0].Content,
                message: "the main document is untouched by a write of another");
            SkillSet skill = catalog.Get(name: "house");
            Assert.AreEqual(expected: 2, actual: skill.Sections.Count);

            SkillAuthoringResult edited = await coordinator.EditDocumentAsync(id: "house", section: "roof",
                oldText: "stairs", newText: "slabs", replaceAll: false);
            Assert.IsTrue(condition: edited.Success, message: edited.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out record));
            Assert.AreEqual(expected: "Use slabs for the slope.\n", actual: record.Sections[index: 1].Content);
            Assert.AreEqual(expected: Body, actual: record.Sections[index: 0].Content);

            SkillAuthoringResult unknown = await coordinator.EditDocumentAsync(id: "house", section: "walls",
                oldText: "a", newText: "b", replaceAll: false);
            Assert.IsFalse(condition: unknown.Success);
            StringAssert.Contains(expected: "main, roof", actual: unknown.Message);

            SkillAuthoringResult removed = await coordinator.WriteDocumentAsync(id: "house", section: "roof",
                content: "");
            Assert.IsTrue(condition: removed.Success, message: removed.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out record));
            Assert.AreEqual(expected: Body, actual: catalog.Get(name: "house").Instructions);
            Assert.AreEqual(expected: 3, actual: record.Version);
        }

        [Test]
        public async Task Edit_PastTheAuthoringLimit_IsRefused_AndTheSkillIsUnchanged()
        {
            SavedSkills saved = new();
            SkillAuthoringLimits limits = new(maxSkills: 4, maxInstructionCharacters: 100, maxRecordCharacters: 4000,
                maxDescriptionCharacters: 100);
            SkillAuthoringCoordinator coordinator = Make(catalog: new MutableSkillCatalog(), saved: saved,
                limits: limits);
            await coordinator.CreateAsync(id: "house", description: "", instructions: Body, toolNames: null);

            SkillAuthoringResult result = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "build", newText: new string(c: 'x', count: 200), replaceAll: false);

            Assert.IsFalse(condition: result.Success);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: Body, actual: record.Instructions);
        }

        /// <summary>
        /// TODO 5126: an update whose tool_names is blank keeps the skill's tools; only an explicit [] clears them.
        /// </summary>
        [Test]
        public async Task Tool_UpdateWithBlankToolNames_KeepsTheAllowlist_AndAnEmptyArrayClearsIt()
        {
            SavedSkills saved = new();
            SkillAuthoringCoordinator coordinator = new(catalog: new MutableSkillCatalog(),
                store: new InlineAsyncSkillStoreAdapter(store: saved), versionStore: null, toolResolver: _ => null,
                requireKnownTools: false);
            ManageSkillsLlmTool tool = new(coordinator: coordinator);
            JObject created = JObject.Parse(json: await tool.ExecuteAsync(action: "create", name: "house",
                description: "d", instructions: Body, tool_names: "[\"place_block\"]"));
            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());

            foreach (string blank in new[] { "", "  ", "[\"\"]", "[\" \", \"\"]" })
            {
                JObject updated = JObject.Parse(json: await tool.ExecuteAsync(action: "update", name: "house",
                    description: "new " + blank.Length, tool_names: blank));
                Assert.IsTrue(condition: updated.Value<bool>(key: "success"), message: updated.ToString());
                Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord kept));
                CollectionAssert.AreEqual(expected: new[] { "place_block" }, actual: kept.ToolNames,
                    message: "a blank tool_names leaves the tools as they were");
            }

            JObject cleared = JObject.Parse(json: await tool.ExecuteAsync(action: "update", name: "house",
                tool_names: "[]"));
            Assert.IsTrue(condition: cleared.Value<bool>(key: "success"), message: cleared.ToString());
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord emptied));
            CollectionAssert.IsEmpty(collection: emptied.ToolNames, message: "an explicit [] clears the tools");
        }

        [Test]
        public async Task Tool_EditAndSectionWrite_GoThroughManageSkills()
        {
            SavedSkills saved = new();
            ManageSkillsLlmTool tool = new(coordinator: Make(catalog: new MutableSkillCatalog(), saved: saved));
            await tool.ExecuteAsync(action: "create", name: "house", description: "d", instructions: Body);

            JObject edited = JObject.Parse(json: await tool.ExecuteAsync(action: "edit", name: "house",
                old_text: "gather wood", new_text: "gather oak wood"));
            Assert.IsTrue(condition: edited.Value<bool>(key: "success"), message: edited.ToString());
            Assert.AreEqual(expected: 1, actual: edited[key: "data"].Value<int>(key: "version"));

            JObject mixed = JObject.Parse(json: await tool.ExecuteAsync(action: "update", name: "house",
                description: "new", instructions: "text", section: "roof"));
            Assert.IsFalse(condition: mixed.Value<bool>(key: "success"));

            JObject written = JObject.Parse(json: await tool.ExecuteAsync(action: "update", name: "house",
                instructions: "Roof notes.", section: "roof"));
            Assert.IsTrue(condition: written.Value<bool>(key: "success"), message: written.ToString());

            JObject got = JObject.Parse(json: await tool.ExecuteAsync(action: "get", name: "house"));
            JArray sections = (JArray)got[key: "data"][key: "sections"];
            Assert.AreEqual(expected: 2, actual: sections.Count);
            StringAssert.Contains(expected: "gather oak wood", actual: sections[index: 0].Value<string>(key: "Content"));

            JObject unknown = JObject.Parse(json: await tool.ExecuteAsync(action: "edit", name: "missing",
                old_text: "a", new_text: "b"));
            Assert.IsFalse(condition: unknown.Value<bool>(key: "success"));
            StringAssert.Contains(expected: "not found", actual: unknown.Value<string>(key: "message"));
        }

        [Test]
        public async Task TheMainDocument_CannotBeEmptied_AndItsNameIsReserved()
        {
            SavedSkills saved = new();
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: catalog, saved: saved);
            await coordinator.CreateAsync(id: "house", description: "", instructions: Body, toolNames: null);

            SkillAuthoringResult asMain = await coordinator.WriteDocumentAsync(id: "house",
                section: SkillAuthoringCoordinator.MainDocumentName, content: "Replaced.");
            Assert.IsFalse(condition: asMain.Success,
                message: "a skill kept as one text has no document called main to write");
            StringAssert.Contains(expected: "one document", actual: asMain.Message);

            SkillAuthoringResult emptied = await coordinator.WriteDocumentAsync(id: "house", section: null,
                content: "  ");
            Assert.IsFalse(condition: emptied.Success);
            StringAssert.Contains(expected: "cannot be empty", actual: emptied.Message);

            SkillAuthoringResult editedAway = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: Body, newText: "", replaceAll: false);
            Assert.IsFalse(condition: editedAway.Success);
            StringAssert.Contains(expected: "nothing changed", actual: editedAway.Message);

            SkillAuthoringResult nothing = await coordinator.WriteDocumentAsync(id: "house", section: "roof",
                content: null);
            Assert.IsFalse(condition: nothing.Success, message: "no text is not the same as an empty text");

            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: Body, actual: record.Instructions);
            Assert.AreEqual(expected: 0, actual: record.Version);

            await coordinator.WriteDocumentAsync(id: "house", section: "roof", content: "Roof.");
            SkillAuthoringResult main = await coordinator.EditDocumentAsync(id: "house", section: "MAIN",
                oldText: "gather wood", newText: "gather oak", replaceAll: false);
            Assert.IsTrue(condition: main.Success, message: main.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out record));
            StringAssert.Contains(expected: "gather oak", actual: record.Sections[index: 0].Content,
                message: "once the skill has documents, main is the name its main one is read and edited under");
        }

        [Test]
        public async Task AnEditThatLeavesAFurtherDocumentEmpty_RemovesIt_AsAWriteOfNothingDoes()
        {
            SavedSkills saved = new();
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: catalog, saved: saved);
            await coordinator.CreateAsync(id: "house", description: "", instructions: Body, toolNames: null);
            await coordinator.WriteDocumentAsync(id: "house", section: "roof", content: "Roof.");

            SkillAuthoringResult result = await coordinator.EditDocumentAsync(id: "house", section: "roof",
                oldText: "Roof.", newText: "", replaceAll: false);

            Assert.IsTrue(condition: result.Success, message: result.Message);
            StringAssert.Contains(expected: "removed", actual: result.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: 1, actual: record.Sections.Count,
                message: "the record holds no document a read cannot find");
            Assert.IsFalse(condition: catalog.Get(name: "house").TryGetSection(sectionName: "roof", section: out _));
        }

        [Test]
        public async Task WhatIsStored_Loads_AndWhatWouldNotLoad_IsRefused_ByEveryWayOfChangingASkill()
        {
            SavedSkills saved = new();
            SkillAuthoringLimits limits = new(maxSkills: 4, maxInstructionCharacters: 100, maxRecordCharacters: 420,
                maxDescriptionCharacters: 100);
            SkillAuthoringCoordinator coordinator = Make(catalog: new MutableSkillCatalog(), saved: saved,
                limits: limits);
            await coordinator.CreateAsync(id: "house", description: "",
                instructions: new string(c: 'a', count: 49), toolNames: null);

            SkillAuthoringResult joined = await coordinator.WriteDocumentAsync(id: "house", section: "roof",
                content: new string(c: 'b', count: 49));
            Assert.IsTrue(condition: joined.Success,
                message: "two documents within the limit are accepted although joined under headings they are " +
                         "longer: " + joined.Message);

            SkillAuthoringResult tooMuch = await coordinator.WriteDocumentAsync(id: "house", section: "walls",
                content: new string(c: 'c', count: 30));
            Assert.IsFalse(condition: tooMuch.Success, message: "the documents together pass the limit");

            SkillAuthoringResult edited = await coordinator.EditDocumentAsync(id: "house", section: null,
                oldText: "aaa", newText: "aab", replaceAll: false);
            Assert.IsFalse(condition: edited.Success, message: "aaa occurs many times");
            SkillAuthoringResult sameLength = await coordinator.EditDocumentAsync(id: "house", section: "roof",
                oldText: new string(c: 'b', count: 49), newText: new string(c: 'd', count: 49), replaceAll: false);
            Assert.IsTrue(condition: sameLength.Success,
                message: "a skill that loads can also be edited: " + sameLength.Message);

            SkillAuthoringResult record = await coordinator.UpdateAsync(id: "house",
                description: new string(c: 'e', count: 100), instructions: null, toolNames: null);
            Assert.IsFalse(condition: record.Success,
                message: "an update is checked against what will be stored, the joined text included");
            StringAssert.Contains(expected: "limit", actual: record.Message);

            SkillAuthoringResult blank = await coordinator.UpdateAsync(id: "house", description: null,
                instructions: " ", toolNames: null);
            Assert.IsFalse(condition: blank.Success);
            StringAssert.Contains(expected: "cannot be empty", actual: blank.Message);

            MutableSkillCatalog fresh = new();
            SkillAuthoringCoordinator restarted = Make(catalog: fresh, saved: saved, limits: limits);
            restarted.RehydrateFromStore();
            SkillSet loaded = fresh.Get(name: "house");
            Assert.IsNotNull(anObject: loaded, message: "what was stored still loads");
            Assert.IsTrue(condition: loaded.TryGetSection(sectionName: "roof", section: out SkillSection roof));
            Assert.AreEqual(expected: new string(c: 'd', count: 49), actual: roof.Content);
        }

        [Test]
        public async Task AFurtherDocumentAlreadyCalledMain_StaysEditable()
        {
            SavedSkills saved = new();
            saved.Save(record: new SkillRecord(id: "house", description: "", instructions: "Entry.",
                toolNames: new List<string>(), version: 3, sections: new List<SkillSection>
                {
                    new(name: "entry", content: "Entry."), new(name: "main", content: "Old notes.")
                }));
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = Make(catalog: catalog, saved: saved);
            coordinator.RehydrateFromStore();

            SkillAuthoringResult edited = await coordinator.EditDocumentAsync(id: "house", section: "main",
                oldText: "Old", newText: "New", replaceAll: false);

            Assert.IsTrue(condition: edited.Success, message: edited.Message);
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: "Entry.", actual: record.Sections[index: 0].Content);
            Assert.AreEqual(expected: "New notes.", actual: record.Sections[index: 1].Content);
        }

        [Test]
        public async Task Tool_Write_CreatesASkillThatDoesNotExist_AndReplacesOnlyTheNamedDocumentAfterwards()
        {
            SavedSkills saved = new();
            ManageSkillsLlmTool tool = new(coordinator: Make(catalog: new MutableSkillCatalog(), saved: saved));

            JObject early = JObject.Parse(json: await tool.ExecuteAsync(action: "write", name: "house",
                instructions: "Roof.", section: "roof"));
            Assert.IsFalse(condition: early.Value<bool>(key: "success"),
                message: "a further document needs a skill to belong to");

            JObject created = JObject.Parse(json: await tool.ExecuteAsync(action: "write", name: "house",
                instructions: "# Building a house\n" + Body));
            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: "Building a house", actual: record.Description,
                message: "a skill written as a file takes its summary from its first line");

            await tool.ExecuteAsync(action: "write", name: "house", instructions: "Roof.", section: "roof");
            JObject rewritten = JObject.Parse(json: await tool.ExecuteAsync(action: "write", name: "house",
                instructions: "New main text."));
            Assert.IsTrue(condition: rewritten.Value<bool>(key: "success"), message: rewritten.ToString());
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out record));
            Assert.AreEqual(expected: "New main text.", actual: record.Sections[index: 0].Content);
            Assert.AreEqual(expected: "Roof.", actual: record.Sections[index: 1].Content,
                message: "writing the main document leaves the further ones");
            Assert.AreEqual(expected: "Building a house", actual: record.Description);
        }

        [Test]
        public async Task Tool_Write_KeepsTheSummaryWithinThisGamesLimit()
        {
            SavedSkills saved = new();
            SkillAuthoringLimits limits = new(maxSkills: 4, maxInstructionCharacters: 4000,
                maxRecordCharacters: 16000, maxDescriptionCharacters: 12);
            ManageSkillsLlmTool tool = new(coordinator: Make(catalog: new MutableSkillCatalog(), saved: saved,
                limits: limits));

            JObject created = JObject.Parse(json: await tool.ExecuteAsync(action: "write", name: "house",
                instructions: "# Building a very large house\n" + Body));

            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
            Assert.IsTrue(condition: saved.TryLoad(id: "house", record: out SkillRecord record));
            Assert.AreEqual(expected: "Building a v", actual: record.Description);
        }

        [Test]
        public async Task Tool_KeepsTheCallShapeItHadBeforeDocuments()
        {
            ManageSkillsLlmTool tool = new(coordinator: Make(catalog: new MutableSkillCatalog(),
                saved: new SavedSkills()));

            JObject created = JObject.Parse(json: await tool.ExecuteAsync("create", "house", "d", Body, null,
                CancellationToken.None));

            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
        }

        private static SkillAuthoringCoordinator Make(MutableSkillCatalog catalog, SavedSkills saved,
            SkillAuthoringLimits limits = null)
        {
            return new SkillAuthoringCoordinator(catalog: catalog,
                store: new InlineAsyncSkillStoreAdapter(store: saved), versionStore: null,
                _ => null, limits: limits);
        }

        private sealed class SavedSkills : ISkillStore
        {
            private readonly Dictionary<string, SkillRecord> _records = new(comparer: StringComparer.OrdinalIgnoreCase);

            public void Save(SkillRecord record)
            {
                _records[key: record.Id] = record;
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                return _records.TryGetValue(key: id, value: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                return _records.Values.ToArray();
            }

            public void Delete(string id)
            {
                _records.Remove(key: id);
            }
        }
    }
}
