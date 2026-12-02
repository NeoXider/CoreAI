#if UNITY_EDITOR && COREAI_LLM && COREAI_LUA
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Messaging;
using CoreAI.Mods.Rbx.Instances;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>Two real model turns author and edit an owned persistent Lua mod in the published FullAccess scene.</summary>
    [Explicit(
        reason: "Requires explicit COREAI_TEST_BASE_URL / COREAI_TEST_MODEL and real tool-capable HTTP completions.")]
    [Category(name: "LiveLlm")]
    [Timeout(timeout: TestTimeoutMs)]
    public sealed class CoreAiEditorSaveLivePlayModeTests
    {
        private const int TestTimeoutMs = 360_000;
        private PublishedDemoLiveSession _session;

        [SetUp]
        public void SetUp()
        {
            LogAssert.ignoreFailingMessages = false;
            _session = new PublishedDemoLiveSession(timeoutMilliseconds: TestTimeoutMs);
        }

        [TearDown]
        public void RestoreSettings()
        {
            _session?.RestoreSettings();
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_session != null)
            {
                yield return _session.Close();
                _session = null;
            }
        }

        [UnityTest]
        public IEnumerator ActualAgent_ModelCreatesThenEditsOwnedMod_WithSavedSourceAndObservableLuaEffects()
        {
            yield return _session.Open(scenePath: "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity");
            string id = _session.NewModId(suffix: "authored");
            string folderName = _session.RunId + "_folder";
            Assert.IsNull(anObject: _session.Workspace.FindFirstChild(name: folderName));
            string[] tools = { "manage_mods", "read_skill" };
            int createToolBaseline = CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0;

            yield return _session.Turn(role: BuiltInAgentRoleIds.Agent,
                prompt: "Author and LOAD one new persistent Lua mod with the exact id '" + id + "'. " +
                        "Call manage_mods with action='load', mod_id='" + id +
                        "', and code containing the complete Lua source you write yourself. " +
                        "All three arguments must be present in the same structured tool call; action alone cannot load a mod. " +
                        "Its harmless startup behavior must create exactly one Folder under workspace named '" +
                        folderName +
                        "' " +
                        "and set that Folder's Stage attribute to the string 'created'. " +
                        "Only use manage_mods and read_skill. If documentation is needed, call read_skill with the exact " +
                        "catalog skill_name 'Rbx API' or 'Lua Modding', all=true, and section omitted. " +
                        "Markdown headings are not section identifiers. Do not inspect the world or call verification tools: " +
                        "the host checks the saved source and runtime effect independently. " +
                        "Do not change any other mod, rule, object, world, or setting. No timers or event handlers. " +
                        "After manage_mods load succeeds, stop tool use and finish with one short visible confirmation.",
                timeoutSeconds: 120f, maxOutputTokens: 1400, tools: tools);
            AssertHasSuccessfulTool(result: _session.LastCompletion, name: "manage_mods", phase: "create");
            AssertCompletedManageActions(baseline: createToolBaseline, id: id, "load");
            _session.AssertModHealthy(id: id);
            Assert.IsTrue(condition: _session.Runtime.TryGetModSource(caller: _session.Actor, id: id,
                source: out string createdSource));
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: createdSource));
            RbxInstance first = _session.Workspace.FindFirstChild(name: folderName);
            Assert.IsNotNull(anObject: first,
                message: "The model-authored source must actually execute in the scene's Lua VM.");
            Assert.AreEqual(expected: "created", actual: first.GetAttribute(attribute: "Stage"));
            AssertSavedSource(id: id, expected: createdSource);
            IReadOnlyList<LuaScriptRevision> createdVersions =
                _session.Runtime.ListModVersions(caller: _session.Actor, id: id);
            int initialRevisionCount = createdVersions.Count;
            Assert.Greater(arg1: initialRevisionCount, arg2: 0,
                message: "The real load must record the first source revision.");
            _session.Receipt(status: "MODEL_CREATE",
                detail: "owned mod loaded; saved source; Stage=created; revisions=" + initialRevisionCount);

            int editToolBaseline = CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0;
            yield return _session.Turn(role: BuiltInAgentRoleIds.Agent,
                prompt: "Edit the existing persistent Lua mod '" + id + "'. " +
                        "First call manage_mods with action='get_source' and mod_id='" + id +
                        "'. Then call manage_mods " +
                        "with action='reload', mod_id='" + id +
                        "', and code containing your complete replacement Lua source " +
                        "to replace its source, preserving the mod id and granted capabilities. " +
                        "Change its startup behavior so there is exactly one Folder named '" + folderName +
                        "' under workspace " +
                        "whose Stage attribute is now the string 'edited'. " +
                        "Use the normal clean-startup-objects reload mode. The host independently checks the Folder and saved revision. " +
                        "Only use manage_mods and read_skill; do not query the world or call other verification tools. " +
                        "If documentation is needed, read the whole 'Rbx API' or 'Lua Modding' catalog skill with all=true and no section. " +
                        "Do not pass a Markdown heading as a section. " +
                        "Do not change another mod, rule, object, world, or setting. No timers or event handlers. " +
                        "After manage_mods reload succeeds, stop tool use and finish with one short visible confirmation.",
                timeoutSeconds: 120f, maxOutputTokens: 1400, tools: tools);
            AssertHasSuccessfulTool(result: _session.LastCompletion, name: "manage_mods", phase: "edit");
            AssertCompletedManageActions(baseline: editToolBaseline, id: id, "get_source", "reload");
            _session.AssertModHealthy(id: id);
            Assert.IsTrue(condition: _session.Runtime.TryGetModSource(caller: _session.Actor, id: id,
                source: out string editedSource));
            Assert.AreNotEqual(expected: createdSource, actual: editedSource,
                message: "The second turn must replace actual Lua source.");
            RbxInstance edited = _session.Workspace.FindFirstChild(name: folderName);
            Assert.IsNotNull(anObject: edited);
            Assert.AreEqual(expected: "edited", actual: edited.GetAttribute(attribute: "Stage"),
                message: "The edited Lua must execute, not merely be promised in prose.");
            Assert.AreEqual(expected: 1,
                actual: _session.Workspace.GetChildren().Count(child => child.Name == folderName),
                message: "Reload must leave one owned object rather than duplicate startup objects.");
            AssertSavedSource(id: id, expected: editedSource);
            IReadOnlyList<LuaScriptRevision> editedVersions =
                _session.Runtime.ListModVersions(caller: _session.Actor, id: id);
            Assert.Greater(arg1: editedVersions.Count, arg2: initialRevisionCount,
                message: "The model edit must append a real saved source revision.");
            Assert.IsTrue(condition: editedVersions.Any(revision => revision.Source == createdSource),
                message: "The first source must remain in revision history.");
            Assert.IsTrue(condition: editedVersions.Any(revision => revision.Source == editedSource),
                message: "The edited source must appear in revision history.");
            _session.Receipt(status: "PASS",
                detail:
                "two actual Agent turns created and edited the same persistent mod; Lua Stage created to edited; version history retained");
        }

        private void AssertSavedSource(string id, string expected)
        {
            ILuaModSourceStore store =
                (ILuaModSourceStore)_session.ModsContainer.Resolve(type: typeof(ILuaModSourceStore));
            Assert.IsTrue(
                condition: store.TryLoad(id: id, source: out string persisted, manifest: out LuaModManifest manifest),
                message: "A live load/reload must save the owned source through the production mod source store.");
            Assert.AreEqual(expected: expected, actual: persisted);
            Assert.AreEqual(expected: id, actual: manifest.Id);
            Assert.IsTrue(condition: manifest.Active);
        }

        private static void AssertHasSuccessfulTool(LlmCompletionResult result, string name, string phase)
        {
            PublishedDemoLiveSession.AssertCompletion(result: result);
            Assert.IsTrue(condition: result.ExecutedToolCalls?.Any(call => call.Name == name && call.Success) == true,
                message: "The real model must invoke " + name + " during " + phase +
                         "; code in assistant text is insufficient.");
        }

        private void AssertCompletedManageActions(int baseline, string id, params string[] expectedActions)
        {
            IReadOnlyList<LlmToolCallRecord> history = CoreAi.GetToolCallHistorySnapshot();
            Assert.IsNotNull(anObject: history);
            Assert.GreaterOrEqual(arg1: history.Count, arg2: baseline,
                message: "The tool receipt window was lost; prior calls cannot prove this turn.");
            List<string> actions = new();
            foreach (LlmToolCallRecord record in history.Skip(count: baseline))
            {
                if (record == null || record.Status != "completed" ||
                    record.Info.TraceId != _session.RunId || record.Info.ToolName != "manage_mods")
                    continue;

                Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: record.Info.ArgumentsJson),
                    message: "The actual manage_mods receipt must retain its target/action for this acceptance gate.");
                JObject arguments = JObject.Parse(json: record.Info.ArgumentsJson);
                if ((string)arguments[propertyName: "mod_id"] == id)
                    actions.Add(item: (string)arguments[propertyName: "action"]);
            }

            foreach (string action in expectedActions)
                CollectionAssert.Contains(collection: actions, actual: action,
                    message: "Missing actual successful manage_mods action for the owned mod: " + action);
        }
    }
}
#endif
