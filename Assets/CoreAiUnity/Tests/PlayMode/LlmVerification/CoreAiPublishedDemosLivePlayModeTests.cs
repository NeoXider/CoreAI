#if UNITY_EDITOR && COREAI_LLM && COREAI_LUA
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.LuaCs;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;
using CoreAI.Infrastructure.World;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Mods.Rbx.Binding;
using CoreAI.Mods.Rbx.Instances;
using CoreAI.Mods.WorldPackages;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VContainer;
using VContainer.Unity;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>Explicit real-provider actions in every scene of the published seventeen-scene matrix.</summary>
    [Explicit(reason: "Requires explicit COREAI_TEST_BASE_URL / COREAI_TEST_MODEL and a real HTTP provider.")]
    [Category(name: "LiveLlm")]
    [Timeout(timeout: TestTimeoutMs)]
    public sealed class CoreAiPublishedDemosLivePlayModeTests
    {
        private const int TestTimeoutMs = 180_000;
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
        public IEnumerator Demo01_FullAccess_SelfTestTetrisAndLiveChat()
        {
            yield return Open(relativeScene: "FullAccess/FullAccessDemo");
            object driver = PublishedDemoLiveSession.FindComponent(typeName: "LuaPlatformExampleController");
            yield return _session.WaitUntil(
                () => PublishedDemoLiveSession.Read<bool>(target: driver, property: "IsReady"), seconds: 10f,
                label: "platform driver");
            _session.ReserveModId(id: "platform_selftest_a");
            _session.ReserveModId(id: "platform_selftest_b");
            _session.ReserveModId(id: "tetris3d");
            PublishedDemoLiveSession.Call(target: driver, method: "RunSelfTest");
            yield return _session.WaitUntil(() =>
                    !PublishedDemoLiveSession.Read<string>(target: driver, property: "SelfTestSummary")
                        .Contains(value: "running"), seconds: 12f,
                label: "platform self-test verdict");
            string verdict = PublishedDemoLiveSession.Read<string>(target: driver, property: "SelfTestSummary");
            StringAssert.Contains(expected: "PASS", actual: verdict);
            StringAssert.DoesNotContain(expected: "FAIL", actual: verdict);
            PublishedDemoLiveSession.Call(target: driver, method: "StartTetris");
            yield return _session.WaitUntil(() =>
                    PublishedDemoLiveSession.Read<bool>(target: driver, property: "IsTetrisRunning") &&
                    !string.IsNullOrWhiteSpace(
                        value: PublishedDemoLiveSession.Read<string>(target: driver, property: "TetrisHud")),
                seconds: 10f,
                label: "Tetris board and HUD");
            RbxInstance activePiece = _session.Workspace.GetDescendants()
                .FirstOrDefault(instance =>
                    instance.Name.EndsWith(value: "_a1", comparisonType: StringComparison.Ordinal));
            Assert.IsNotNull(anObject: activePiece);
            RbxInstance firstColumn = activePiece.Parent.GetChildren()
                .Single(instance => instance.Name.EndsWith(value: "_wf2", comparisonType: StringComparison.Ordinal));
            RbxInstance secondColumn = activePiece.Parent.GetChildren()
                .Single(instance => instance.Name.EndsWith(value: "_wf3", comparisonType: StringComparison.Ordinal));
            yield return _session.WaitUntil(() => _session.WorldHost.Binder.GetLivePositionStuds(id: activePiece.Id).Y >
                                                  _session.WorldHost.Binder.GetLivePositionStuds(id: firstColumn.Id).Y,
                seconds: 2f,
                label: "Tetris active piece is rendered above the floor");
            float beforeX = _session.WorldHost.Binder.GetLivePositionStuds(id: activePiece.Id).X;
            float leftmostX = _session.WorldHost.Binder.GetLivePositionStuds(id: firstColumn.Id).X;
            if (beforeX <= leftmostX + 0.05f)
            {
                // WHY: the real demo chooses a random spawn/target, including the left wall where another left move is invalid.
                float cellWidth = _session.WorldHost.Binder.GetLivePositionStuds(id: secondColumn.Id).X - leftmostX;
                PublishedDemoLiveSession.Call(target: driver, method: "TetrisMove", "1");
                yield return _session.WaitUntil(() =>
                        _session.WorldHost.Binder.GetLivePositionStuds(id: activePiece.Id).X >
                        beforeX + cellWidth * 0.5f, seconds: 2f,
                    label: "Tetris right input makes room for the left move");
                beforeX = _session.WorldHost.Binder.GetLivePositionStuds(id: activePiece.Id).X;
            }

            PublishedDemoLiveSession.Call(target: driver, method: "TetrisMove", "-1");
            yield return _session.WaitUntil(
                () => _session.WorldHost.Binder.GetLivePositionStuds(id: activePiece.Id).X < beforeX - 0.05f,
                seconds: 2f,
                label: "Tetris left input moves the rendered piece");
            PublishedDemoLiveSession.Call(target: driver, method: "TetrisMove", "1");
            yield return null;
            PublishedDemoLiveSession.Call(target: driver, method: "StopTetris");
            Assert.IsFalse(condition: PublishedDemoLiveSession.Read<bool>(target: driver, property: "IsTetrisRunning"));
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS", detail: verdict + "; Tetris loaded, nudged, and stopped");
        }

        [UnityTest]
        public IEnumerator Demo02_GameplayServices_TourContactGravityAndLiveHost()
        {
            yield return Open(relativeScene: "GameplayServices/GameplayServicesDemo");
            _session.ReserveModId(id: "gameplay-services-tour");
            PublishedDemoLiveSession.Click(caption: "Run tour");
            StringAssert.DoesNotContain(expected: "The tour failed:", actual: PublishedDemoLiveSession.ReadUiText(),
                message: "The actual tour controller reports a load failure before any world can appear.");
            yield return _session.WaitUntil(() => _session.Workspace.FindFirstChild(name: "Door") != null, seconds: 5f,
                label: "tour world");
            Assert.IsNotNull(anObject: _session.Workspace.FindFirstChild(name: "KillBrick"));
            RbxHumanoid humanoid = _session.Workspace.FindFirstChild(name: "Humanoid") as RbxHumanoid;
            Assert.IsNotNull(anObject: humanoid);
            LuaCsModStack stack = _session.ModsContainer.Resolve<LuaCsModStack>();
            double gravity = stack.GameplayBindings.RbxApi.WorldPhysics.Gravity;
            PublishedDemoLiveSession.Click(caption: "Toggle gravity");
            Assert.AreNotEqual(expected: gravity, actual: stack.GameplayBindings.RbxApi.WorldPhysics.Gravity);
            PublishedDemoLiveSession.Click(caption: "Toggle gravity");
            Assert.AreEqual(expected: gravity, actual: stack.GameplayBindings.RbxApi.WorldPhysics.Gravity,
                delta: 0.001d);
            PublishedDemoLiveSession.Click(caption: "Drop a block");
            yield return _session.WaitUntil(() => humanoid.Health <= 0d, seconds: 15f,
                label: "dropped block contact kills the tour Humanoid");
            _session.AssertModHealthy(id: "gameplay-services-tour");
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "tour built; physical contact changed Humanoid health; gravity restored");
        }

        [UnityTest]
        public IEnumerator Demo03_Hub_LiveChatStatisticsModsAndTranscript()
        {
            yield return Open(relativeScene: "Hub/CoreAiHubDemo");
            yield return _session.LiveChat();
            object hub = PublishedDemoLiveSession.FindComponent(typeName: "CoreAiHubWindow");
            foreach (string page in new[] { "coreai.hub.statistics", "coreai.hub.mods", "coreai.hub.chat" })
            {
                PublishedDemoLiveSession.Call(target: hub, method: "ActivatePage", page);
                yield return null;
                Assert.AreEqual(expected: page,
                    actual: PublishedDemoLiveSession.Read<string>(target: hub, property: "ActivePageId"));
            }

            Assert.IsNotNull(anObject: _session.Panel.ChatService);
            _session.Receipt(status: "PASS", detail: "live panel result; Statistics/Mods/Chat pages activate");
        }

        [UnityTest]
        public IEnumerator Demo04_LiveMechanics_OwnedRuleChangesRealBattleAndRestores()
        {
            yield return Open(relativeScene: "LiveMechanics/LiveMechanicsDemo");
            LuaCsLogicSlots slots = _session.ModsContainer.Resolve<LuaCsLogicSlots>();
            if (slots.IsOverridden(name: "damage_formula"))
                _session.Ignore(
                    reason: "An existing user mod owns damage_formula; replacing it would destroy that override.");

            string id = _session.NewModId(suffix: "rule");
            _session.Runtime.LoadMod(caller: _session.Actor, id: id,
                luaCode: "logic_define('damage_formula', function(atk, def) return 33 end)",
                capabilities: LuaCapabilities.Read | LuaCapabilities.LogicOverride, persistToStore: false);
            Assert.IsTrue(condition: slots.TryInvokeNumber(name: "damage_formula", value: out double damage, 25d, 10d));
            Assert.AreEqual(expected: 33d, actual: damage);
            yield return _session.WaitUntil(
                () => PublishedDemoLiveSession.ReadUiText().Contains(value: "33 (Lua rule)"), seconds: 6f,
                label: "battle uses the owned Lua rule");
            _session.Runtime.UnloadMod(caller: _session.Actor, id: id);
            Assert.IsFalse(condition: slots.IsOverridden(name: "damage_formula"));
            yield return _session.WaitUntil(() => PublishedDemoLiveSession.ReadUiText().Contains(value: "15 (C# rule)"),
                seconds: 6f,
                label: "battle returns to vanilla rule");
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS", detail: "real battle hit 33 under owned mod and returned to vanilla 15");
        }

        [UnityTest]
        public IEnumerator Demo05_ModsChat_ManagerDeactivatesAndActivatesOnlyOwnedMod()
        {
            yield return Open(relativeScene: "LiveMechanicsMods/LiveMechanicsModsChatDemo");
            string id = _session.NewModId(suffix: "manager");
            _session.Runtime.LoadMod(caller: _session.Actor, id: id,
                luaCode: "hooks_every(0.25, function() report('" + id + "') end)", capabilities: LuaCapabilities.Read);
            object manager =
                PublishedDemoLiveSession.FindComponent(typeName: "LiveMechanicsModsChatPersistenceController");
            PublishedDemoLiveSession.Write(target: manager, property: "PanelVisible", value: true);
            yield return _session.WaitUntil(
                () => PublishedDemoLiveSession.FindButton(caption: "Deactivate", rowId: id) != null, seconds: 5f,
                label: "owned mod manager row");
            PublishedDemoLiveSession.Click(caption: "Logs", rowId: id);
            Assert.IsTrue(condition: _session.Runtime.GetModReportLoggingEnabled(caller: _session.Actor, id: id));
            yield return _session.WaitUntil(
                () => _session.Runtime.GetRecentReports(caller: _session.Actor, modId: id).Count > 0, seconds: 5f,
                label: "owned timer report");
            PublishedDemoLiveSession.Click(caption: "Deactivate", rowId: id);
            Assert.IsFalse(condition: _session.Runtime.IsLoaded(caller: _session.Actor, id: id));
            yield return _session.WaitUntil(
                () => PublishedDemoLiveSession.FindButton(caption: "Activate", rowId: id) != null, seconds: 5f,
                label: "inactive owned row");
            PublishedDemoLiveSession.Click(caption: "Activate", rowId: id);
            Assert.IsTrue(condition: _session.Runtime.IsLoaded(caller: _session.Actor, id: id));
            _session.AssertModHealthy(id: id);
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "owned row Logs/Deactivate/Activate; real timer reports; live panel");
        }

        [UnityTest]
        public IEnumerator Demo06_WaveAutoBattler_RealTicksReachOwnedObserver()
        {
            yield return Open(relativeScene: "LiveMechanicsMods/WaveAutoBattlerModsDemo");
            object driver = PublishedDemoLiveSession.FindComponent(typeName: "WaveAutoBattlerModsDemoController");
            Assert.IsTrue(condition: PublishedDemoLiveSession.Read<bool>(target: driver, property: "IsReady"));
            string id = _session.NewModId(suffix: "wave");
            _session.Runtime.LoadMod(caller: _session.Actor, id: id,
                luaCode: "hooks_on('battle_tick', function(name, payload) report('" + id + " ' .. payload) end)",
                capabilities: LuaCapabilities.Read, persistToStore: false);
            _session.Runtime.SetModReportLoggingEnabled(caller: _session.Actor, id: id, enabled: true);
            yield return _session.WaitUntil(
                () => _session.Runtime.GetRecentReports(caller: _session.Actor, modId: id).Count >= 2, seconds: 8f,
                label: "two real battle ticks");
            Assert.Greater(arg1: PublishedDemoLiveSession.Read<int>(target: driver, property: "Wave"), arg2: 0);
            StringAssert.Contains(expected: ":",
                actual: _session.Runtime.GetRecentReports(caller: _session.Actor, modId: id)[index: 0].Message);
            _session.Runtime.UnloadMod(caller: _session.Actor, id: id);
            int reports = _session.Runtime.GetRecentReports(caller: _session.Actor, modId: id).Count;
            yield return _session.WaitSeconds(seconds: 0.5f);
            Assert.AreEqual(expected: reports,
                actual: _session.Runtime.GetRecentReports(caller: _session.Actor, modId: id).Count);
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "wave payloads observed; observer stops after unloading; live panel");
        }

        [UnityTest]
        public IEnumerator Demo07_LuaMods_ShippedEventAndOverrideUseActualButtons()
        {
            yield return Open(relativeScene: "LuaMods/LuaModsDemo");
            _session.ReserveModId(id: "wave_director");
            _session.ReserveModId(id: "damage_tuner");
            LuaCsLogicSlots slots = _session.ModsContainer.Resolve<LuaCsLogicSlots>();
            if (slots.IsOverridden(name: "damage_formula"))
                _session.Ignore(
                    reason: "An existing user rule owns damage_formula; the sample reset cannot run safely.");

            PublishedDemoLiveSession.Click(caption: "Load mod");
            Assert.IsTrue(condition: _session.Runtime.IsLoaded(caller: _session.Actor, id: "wave_director"));
            PublishedDemoLiveSession.Click(caption: "Emit 'wave_started'");
            yield return _session.WaitUntil(
                () => PublishedDemoLiveSession.ReadUiText().Contains(value: "wave_director ->"),
                seconds: 5f, label: "shipped event callback");
            _session.AssertModHealthy(id: "wave_director");
            PublishedDemoLiveSession.Click(caption: "Unload");
            Assert.IsFalse(condition: _session.Runtime.IsLoaded(caller: _session.Actor, id: "wave_director"));
            PublishedDemoLiveSession.Click(caption: "Load override mod");
            Assert.IsTrue(condition: slots.TryInvokeNumber(name: "damage_formula", value: out double damage, 25d, 10d));
            Assert.AreEqual(expected: 45d, actual: damage);
            PublishedDemoLiveSession.Click(caption: "Unload + reset slot");
            Assert.IsFalse(condition: slots.IsOverridden(name: "damage_formula"));
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS", detail: "shipped mod/event and damage 45; unload restores vanilla slot");
        }

        [UnityTest]
        public IEnumerator Demo08_MiniRpg_LiveChatAndManagerReturnToCamera()
        {
            yield return Open(relativeScene: "MiniRpg/MiniRpgModsDemo");
            yield return _session.LiveChat();
            object manager =
                PublishedDemoLiveSession.FindComponent(typeName: "LiveMechanicsModsChatPersistenceController");
            bool visible = PublishedDemoLiveSession.Read<bool>(target: manager, property: "PanelVisible");
            PublishedDemoLiveSession.Write(target: manager, property: "PanelVisible", value: !visible);
            yield return null;
            Assert.AreEqual(expected: !visible,
                actual: PublishedDemoLiveSession.Read<bool>(target: manager, property: "PanelVisible"));
            PublishedDemoLiveSession.Write(target: manager, property: "PanelVisible", value: visible);
            Assert.IsNotNull(anObject: Object.FindFirstObjectByType<Camera>());
            _session.Receipt(status: "PARTIAL",
                detail: "live panel and manager toggle passed; native walk/look input requires interactive QA");
            Assert.Ignore(
                message:
                "Live HTTP chat/manager passed; native walk/look input remains an interactive acceptance gate.");
        }

        [UnityTest]
        public IEnumerator Demo09_ModdableUnits_UniqueUnitsFightAndLiveHostResponds()
        {
            yield return Open(relativeScene: "ModdableUnits/ModdableUnitsDemo");
            object driver = PublishedDemoLiveSession.FindComponent(typeName: "ModdableUnitsDemoController");
            string ally = _session.RunId + "_ally";
            string enemy = _session.RunId + "_enemy";
            int before = (int)PublishedDemoLiveSession.Call(target: driver, method: "Count", "all");
            Assert.IsTrue(condition: (bool)PublishedDemoLiveSession.Call(target: driver, method: "Define", ally, "ally",
                100d, 50d, 1d, 2d,
                "#55ccff"));
            Assert.IsTrue(condition: (bool)PublishedDemoLiveSession.Call(target: driver, method: "Define", enemy,
                "enemy", 1d, 0d, 1d, 2d,
                "#ff9966"));
            Assert.AreNotEqual(expected: 0,
                actual: PublishedDemoLiveSession.Call(target: driver, method: "Spawn", ally, -0.5d, 0d));
            Assert.AreNotEqual(expected: 0,
                actual: PublishedDemoLiveSession.Call(target: driver, method: "Spawn", enemy, 0.5d, 0d));
            Assert.AreEqual(expected: before + 2,
                actual: PublishedDemoLiveSession.Call(target: driver, method: "Count", "all"));
            yield return _session.WaitUntil(
                () => (int)PublishedDemoLiveSession.Call(target: driver, method: "Count", "all") < before + 2,
                seconds: 8f,
                label: "owned enemy dies in actual combat");
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "unique public-controller archetypes spawned and fought; live panel");
        }

        [UnityTest]
        public IEnumerator Demo10_MultiplayerFoundation_ProofAndPrivateLiveActorChat()
        {
            yield return Open(relativeScene: "MultiplayerFoundation/MultiplayerFoundationDemo");
            object driver = PublishedDemoLiveSession.FindComponent(typeName: "MultiplayerFoundationDemoController");
            int initial = PublishedDemoLiveSession.Read<int>(target: driver, property: "ActorCount");
            PublishedDemoLiveSession.Call(target: driver, method: "SetActorCountAndRerun", initial + 1);
            Assert.IsTrue(condition: PublishedDemoLiveSession.Read<bool>(
                target: PublishedDemoLiveSession.Read<object>(target: driver, property: "Report"),
                property: "Passed"));
            PublishedDemoLiveSession.Call(target: driver, method: "SetActorCountAndRerun", initial);
            object report = PublishedDemoLiveSession.Read<object>(target: driver, property: "Report");
            Assert.IsTrue(condition: PublishedDemoLiveSession.Read<bool>(target: report, property: "Passed"));
            IList actors = ((IEnumerable)PublishedDemoLiveSession.Read<object>(target: report, property: "Actors"))
                .Cast<object>()
                .ToArray();
            CancellationTokenSource cancellation = _session.Requests.CreateCancellation();
            string marker = _session.RunId + "_actor_a";
            Task<LlmCompletionResult> turn = _session.Requests.Track(
                task: (Task<LlmCompletionResult>)PublishedDemoLiveSession.Call(
                    target: driver, method: "SendChatAsync", 0, "Reply briefly with " + marker, cancellation.Token));
            yield return _session.WaitTask(task: turn, seconds: 90f, label: "actor A live chat",
                cancellation: cancellation);
            PublishedDemoLiveSession.AssertCompletion(result: turn.Result);
            IEnumerable transcriptA =
                PublishedDemoLiveSession.Read<object>(target: actors[index: 0], property: "ChatTranscript") as
                    IEnumerable;
            IEnumerable transcriptB =
                PublishedDemoLiveSession.Read<object>(target: actors[index: 1], property: "ChatTranscript") as
                    IEnumerable;
            StringAssert.Contains(expected: marker,
                actual: string.Join(separator: " ", values: transcriptA.Cast<string>()));
            StringAssert.DoesNotContain(expected: marker,
                actual: string.Join(separator: " ", values: transcriptB.Cast<string>()));
            _session.Receipt(status: "PASS",
                detail:
                "actor count proof rerun; real actor A result; B transcript stays private; one-process proof only");
        }

        [UnityTest]
        public IEnumerator Demo11_OnlineAuthority_GrantRevokeAndLiveHost()
        {
            yield return Open(relativeScene: "OnlineAuthority/OnlineAuthorityDemo");
            RbxInstance statue = _session.WorldHost.Registry.WorldRoot.FindFirstChild(name: "Statue", recursive: true);
            Assert.IsNotNull(anObject: statue);
            long revision = _session.Revision(instance: statue);
            PublishedDemoLiveSession.Click(caption: "Guest: move statue");
            Assert.AreEqual(expected: revision, actual: _session.Revision(instance: statue));
            PublishedDemoLiveSession.Click(caption: "Host: grant");
            PublishedDemoLiveSession.Click(caption: "Guest: move statue");
            Assert.Greater(arg1: _session.Revision(instance: statue), arg2: revision);
            revision = _session.Revision(instance: statue);
            PublishedDemoLiveSession.Click(caption: "Host: revoke");
            PublishedDemoLiveSession.Click(caption: "Guest: move statue");
            Assert.AreEqual(expected: revision, actual: _session.Revision(instance: statue));
            PublishedDemoLiveSession.Click(caption: "Host: move statue");
            Assert.Greater(arg1: _session.Revision(instance: statue), arg2: revision);
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "guest refused/allowed/refused by revision; host still changes statue; one-process proof only");
        }

        [UnityTest]
        public IEnumerator Demo12_ProceduralMaterials_SelectionViewSweepAndLiveHost()
        {
            yield return Open(relativeScene: "ProceduralMaterials/ProceduralMaterialsShowcase");
            object driver = PublishedDemoLiveSession.FindComponent(typeName: "RbxProceduralMaterialsShowcase");
            int material = PublishedDemoLiveSession.Read<int>(target: driver, property: "SelectedMaterialIndex");
            int view = PublishedDemoLiveSession.Read<int>(target: driver, property: "SelectedViewIndex");
            bool sweep = PublishedDemoLiveSession.Read<bool>(target: driver, property: "SweepEnabled");
            PublishedDemoLiveSession.Call(target: driver, method: "AdvanceMaterial", 1);
            Assert.AreNotEqual(expected: material,
                actual: PublishedDemoLiveSession.Read<int>(target: driver, property: "SelectedMaterialIndex"));
            PublishedDemoLiveSession.Call(target: driver, method: "SelectView", (view + 1) % 5);
            Assert.AreNotEqual(expected: view,
                actual: PublishedDemoLiveSession.Read<int>(target: driver, property: "SelectedViewIndex"));
            PublishedDemoLiveSession.Call(target: driver, method: "SetSweepEnabled", !sweep);
            Assert.AreEqual(expected: !sweep,
                actual: PublishedDemoLiveSession.Read<bool>(target: driver, property: "SweepEnabled"));
            PublishedDemoLiveSession.Call(target: driver, method: "DumpMaterialApiEvidence");
            PublishedDemoLiveSession.Call(target: driver, method: "SelectMaterial", material);
            PublishedDemoLiveSession.Call(target: driver, method: "SelectView", view);
            PublishedDemoLiveSession.Call(target: driver, method: "SetSweepEnabled", sweep);
            yield return _session.LiveChat();
            _session.Receipt(status: "PARTIAL",
                detail: "material/view/sweep driver and live host passed; visual shader assessment requires captures");
            Assert.Ignore(
                message:
                "Material/view/sweep drivers and live HTTP passed; visual shader assessment requires reviewed captures.");
        }

        [UnityTest]
        public IEnumerator Demo13_QwenGenie_HttpWishExecutesGoldToolAndSpendsCharge()
        {
            yield return Open(relativeScene: "QwenDemo/QwenGenieDemo");
            yield return _session.UiModelTurn(caption: "Make a wish", role: "DemoGenie",
                input: "Grant three gold coins.", requiredTool: "grant_gold");
            StringAssert.Contains(expected: "wishes left (code-enforced limit): <b>2</b>",
                actual: PublishedDemoLiveSession.ReadUiText());
            Assert.IsNotNull(anObject: GameObject.Find(name: "GenieRoot"));
            Assert.Greater(arg1: _session.MaximumObservedEffectChildren, arg2: _session.InitialObservedEffectChildren,
                message: "The real gold tool must create effects during its turn.");
            PublishedDemoLiveSession.Click(caption: "Reset lamp (+3)");
            yield return null;
            StringAssert.Contains(expected: "wishes left (code-enforced limit): <b>3</b>",
                actual: PublishedDemoLiveSession.ReadUiText());
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "actual wish UI through HTTP; grant_gold receipt/effect; charge 3 to 2 and reset");
        }

        [UnityTest]
        public IEnumerator Demo14_QwenSpellcraft_HttpCastExecutesToolAndSpendsMana()
        {
            yield return Open(relativeScene: "QwenDemo/QwenSpellcraftDemo");
            yield return _session.UiModelTurn(caption: "Cast", role: "DemoMage", input: "A weak fire spell.",
                requiredTool: "cast_spell");
            string text = PublishedDemoLiveSession.ReadUiText();
            Match mana = Regex.Match(input: text, pattern: @"mana \(code-enforced guard\): <b>(\d+)/100</b>");
            Assert.IsTrue(condition: mana.Success, message: text);
            Assert.Less(arg1: _session.MinimumObservedMana, arg2: 100,
                message: "The actual spell must spend authoritative mana during its turn, before regeneration.");
            PublishedDemoLiveSession.Click(caption: "Refill mana");
            yield return null;
            StringAssert.Contains(expected: "mana (code-enforced guard): <b>100/100</b>",
                actual: PublishedDemoLiveSession.ReadUiText());
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "actual Cast UI through HTTP; cast_spell receipt; mana spent then refilled");
        }

        [UnityTest]
        public IEnumerator Demo15_Skills_RealModelCraftsAndAttacksThroughDemoAgent()
        {
            yield return Open(relativeScene: "Skills/SkillsDemo");
            yield return _session.UiModelTurn(caption: "Ask the Game Master", role: "DemoGameMaster",
                input: "Craft me an iron sword, then attack the training dummy", requiredTool: "call_skill_tool");
            string text = PublishedDemoLiveSession.ReadUiText();
            StringAssert.Contains(expected: "iron_ingot x2", actual: text);
            StringAssert.Contains(expected: "wood x4", actual: text);
            Match health = Regex.Match(input: text, pattern: @"Training dummy HP: (\d+)");
            Assert.IsTrue(condition: health.Success, message: text);
            Assert.Less(arg1: int.Parse(s: health.Groups[groupnum: 1].Value), arg2: 100);
            StringAssert.DoesNotContain(expected: "Crafted: -", actual: text);
            _session.Receipt(status: "PASS",
                detail: "real GameMaster consumed one iron/wood, crafted an item, and damaged dummy");
        }

        [UnityTest]
        public IEnumerator Demo16_WorldCommands_ActualSpawnDestroyAndLiveHost()
        {
            yield return Open(relativeScene: "WorldCommands/WorldCommandsDemo");
            PublishedDemoLiveSession.Click(caption: "Spawn enemy");
            yield return _session.WaitUntil(() => GameObject.Find(name: "cmd_enemy_1") != null, seconds: 5f,
                label: "world command actually spawns");
            PublishedDemoLiveSession.Click(caption: "Destroy last");
            yield return _session.WaitUntil(() => GameObject.Find(name: "cmd_enemy_1") == null, seconds: 5f,
                label: "world command actually destroys");
            yield return _session.LiveChat();
            _session.Receipt(status: "PASS",
                detail: "real scene command controls spawn and destroy their object; real host result");
        }

        [UnityTest]
        public IEnumerator Demo17_StandaloneChat_RealTypedResultAndReopen()
        {
            yield return _session.Open(scenePath: "Assets/CoreAiUnity/Scenes/CoreAiChatDemo.unity");
            yield return _session.LiveChat();
            CoreAiChatPanel panel = _session.Panel;
            Assert.IsNotNull(anObject: panel);
            panel.SetCollapsed(collapsed: true, persist: false);
            yield return null;
            panel.SetCollapsed(collapsed: false, persist: false);
            yield return null;
            Assert.IsFalse(condition: panel.IsBusy);
            Assert.IsNotNull(anObject: panel.ChatService);
            _session.Receipt(status: "PASS", detail: "actual SmartChat panel typed completion and collapse/reopen");
        }

        private IEnumerator Open(string relativeScene)
        {
            return _session.Open(scenePath: "Assets/CoreAI.Demos/" + relativeScene + ".unity");
        }
    }

    /// <summary>Owns one scene, reversible HTTP settings, scoped memory, requests, and explicitly reserved QA ids.</summary>
    internal sealed class PublishedDemoLiveSession
    {
        private readonly Dictionary<CoreAISettingsAsset, string> _settings = new();
        private readonly HashSet<CoreAISettingsAsset> _initiallyDirtySettings = new();
        private readonly Dictionary<string, byte[]> _assetBytes = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, string> _originalModSources = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, string> _originalManifests = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _ownedModIds = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _uiRoles = new(comparer: StringComparer.Ordinal);
        private readonly List<string> _errors = new();
        private readonly CoreAISettingsAsset _previousSettings;
        private IDisposable _installers;
        private readonly List<string> _ownedStorageRoots = new();
        private string _worldStoreRoot;
        private string _modStateRoot;
        private string _modSourceRoot;
        private bool _isolationApplied;
        private bool _modsStorageIsolated;
        private string _scenePath;
        private float _started;
        private bool _capturing;
        private bool _opened;
        private bool _reported;
        private static PublishedDemoLiveSession s_loadingSession;
        private static PublishedDemoLiveSession s_activeSession;
        private static ulong s_mirrorSceneId = 1_000_000;

        static PublishedDemoLiveSession()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode)
                {
                    s_loadingSession = null;
                    s_activeSession?.RestoreSettings();
                    s_activeSession = null;
                }
            };
        }

        internal PublishedDemoLiveSession(int timeoutMilliseconds)
        {
            Requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: timeoutMilliseconds);
            RunId = "qa_live_" + Guid.NewGuid().ToString(format: "N");
            _previousSettings = CoreAISettingsAsset.Instance;
            s_activeSession = this;
        }

        internal string RunId { get; }
        internal LiveTestRequestScope Requests { get; }
        internal CoreAILifetimeScope Scope { get; private set; }
        internal IObjectResolver ModsContainer { get; private set; }
        internal ILuaModRuntime Runtime { get; private set; }
        internal ActorContext Actor { get; private set; }
        internal RbxWorldHost WorldHost => Object.FindFirstObjectByType<RbxWorldHost>();
        internal RbxInstance Workspace => WorldHost?.Game?.FindFirstChildOfClass(className: "Workspace");

        internal CoreAiChatPanel Panel =>
            Object.FindFirstObjectByType<CoreAiChatPanel>(findObjectsInactive: FindObjectsInactive.Include);

        internal LlmCompletionResult LastCompletion { get; private set; }
        internal int MinimumObservedMana { get; private set; } = int.MaxValue;
        internal int InitialObservedEffectChildren { get; private set; }
        internal int MaximumObservedEffectChildren { get; private set; }

        internal IEnumerator Open(string scenePath)
        {
            _scenePath = scenePath;
            _started = Time.realtimeSinceStartup;
            string explicitBase = Environment.GetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvBaseUrl);
            string explicitModel = Environment.GetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvModel);
            if (string.IsNullOrWhiteSpace(value: explicitBase) || string.IsNullOrWhiteSpace(value: explicitModel))
                Ignore(
                    reason:
                    "Explicit COREAI_TEST_BASE_URL and COREAI_TEST_MODEL are required; no asset, local, native, or Offline fallback is allowed.");

            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();
            Assert.IsTrue(condition: config.IsComplete,
                message: PlayModeOpenAiTestConfig.BuildIgnoreReason(config: config));
            Assert.IsTrue(condition: Uri.TryCreate(uriString: config.BaseUrl, uriKind: UriKind.Absolute,
                                         result: out Uri endpoint) &&
                                     (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps),
                message: "An explicit HTTP provider endpoint is required.");
            Assert.IsTrue(condition: File.Exists(path: scenePath), message: "Published scene is missing: " + scenePath);
            SnapshotAndOverride(settings: CoreAISettingsAsset.Instance, config: config);
            foreach (string dependency in AssetDatabase.GetDependencies(pathName: scenePath, recursive: true))
                if (dependency.EndsWith(value: ".asset", comparisonType: StringComparison.OrdinalIgnoreCase))
                    SnapshotAndOverride(
                        settings: AssetDatabase.LoadAssetAtPath<CoreAISettingsAsset>(assetPath: dependency),
                        config: config);

            Assert.IsNotEmpty(collection: _settings,
                message: "The scene must resolve a CoreAI settings asset before its scope builds.");
            _worldStoreRoot = Path.GetFullPath(path: Path.Combine(path1: Application.temporaryCachePath,
                path2: "CoreAI.LiveQA", path3: RunId));
            Assert.IsFalse(condition: Directory.Exists(path: _worldStoreRoot),
                message: "The GUID-owned QA world-store directory already exists.");
            Directory.CreateDirectory(path: _worldStoreRoot);
            _ownedStorageRoots.Add(item: _worldStoreRoot);
            _modStateRoot = Path.Combine(path1: _worldStoreRoot, path2: "ModState");
            _modSourceRoot = Path.Combine(path1: _worldStoreRoot, path2: "ModPackages");
            _installers = LifetimeScope.Enqueue(installing: IsolateContainerStorage);
            Application.logMessageReceived += Capture;
            _capturing = true;
            s_loadingSession = this;
            _opened = true;
            EditorSceneManager.LoadSceneInPlayMode(path: scenePath,
                parameters: new LoadSceneParameters(mode: LoadSceneMode.Single));
            for (int frame = 0; frame < 5; frame++) yield return null;

            _installers.Dispose();
            _installers = null;
            s_loadingSession = null;
            Assert.IsTrue(condition: _isolationApplied,
                message:
                "File-store factories must be isolated before container construction; no live request may run after a missed installer.");
            Scope = Object.FindFirstObjectByType<CoreAILifetimeScope>();
            Assert.IsNotNull(anObject: Scope,
                message: "The published scene must contain its actual production CoreAI scope.");
            Assert.IsNotNull(anObject: Scope.Container);
            Assert.IsTrue(condition: Scope.Settings.UseHttpApi,
                message: "The actual scene scope must use the explicit HTTP backend.");
            Assert.AreEqual(expected: config.Model, actual: Scope.Settings.ModelName);
            Assert.AreEqual(expected: config.BaseUrl.TrimEnd(trimChar: '/'),
                actual: Scope.Settings.ApiBaseUrl.TrimEnd(trimChar: '/'));
            Actor = Scope.Container.Resolve<IActorIdentityProvider>()
                .GetActorContext(roleId: BuiltInAgentRoleIds.Agent);
            CoreAiModsLifetimeScope mods =
                Object.FindFirstObjectByType<CoreAiModsLifetimeScope>(findObjectsInactive: FindObjectsInactive.Include);
            if (mods != null)
            {
                Assert.IsTrue(condition: _modsStorageIsolated,
                    message: "Mod source/state and world backups must use only the owned storage root.");
                Assert.IsNotNull(anObject: mods.Container);
                ModsContainer = mods.Container;
                Runtime = ModsContainer.Resolve<ILuaModRuntime>();
                IRbxWorldPackageStore packageStore = ModsContainer.Resolve<IRbxWorldPackageStore>();
                Assert.IsInstanceOf<FileRbxWorldPackageStore>(actual: packageStore);
                Assert.Throws<InvalidOperationException>(() => mods.SetWorldPackageStore(store: packageStore),
                    message: "A host must not retarget the already composed package store.");
                Assert.AreSame(expected: packageStore, actual: ModsContainer.Resolve<IRbxWorldPackageStore>());
                foreach (LuaModInfo info in Runtime.ListMods(caller: Actor))
                {
                    Assert.IsTrue(condition: Runtime.TryGetModSource(caller: Actor, id: info.Id,
                        source: out string source));
                    _originalModSources.Add(key: info.Id, value: source);
                }

                ILuaModSourceStore sourceStore = ModsContainer.Resolve<ILuaModSourceStore>();
                foreach (LuaModManifest manifest in sourceStore.List())
                {
                    Assert.IsTrue(condition: sourceStore.TryLoad(id: manifest.Id, source: out string source,
                        manifest: out LuaModManifest current));
                    _originalManifests.Add(key: manifest.Id, value: source + "\n" + JsonUtility.ToJson(obj: current));
                }

                AssertOwnedStorageCanAdmitAndRoundTrip();
            }

            Receipt(status: "STARTED",
                detail: "production scene scope; HTTP model=" + config.Model + "; endpoint=" + endpoint.Host +
                        "; original file-store types and facades rooted under " + _worldStoreRoot);
        }

        internal IEnumerator LiveChat()
        {
            AssertHttpRole(role: BuiltInAgentRoleIds.SmartChat);
            AssertHttpRole(role: BuiltInAgentRoleIds.Agent);
            object hub = TryFindComponent(typeName: "CoreAiHubWindow");
            if (hub != null)
            {
                Call(target: hub, method: "SetCollapsed", false);
                Call(target: hub, method: "ActivatePage", "coreai.hub.chat");
                yield return null;
            }

            CoreAiChatPanel panel = Panel;
            if (panel != null)
            {
                panel.SetCollapsed(collapsed: false, persist: false);
                yield return WaitUntil(() => panel.ChatService != null, seconds: 8f, label: "actual demo chat service");
                CancellationTokenSource cancellation = Requests.CreateCancellation();
                CancellationTokenSource deadline = Requests.CreateCancellation();
                deadline.CancelAfter(delay: TimeSpan.FromSeconds(value: Requests.Cap(desiredSeconds: 90f)));
                Task<CoreAiChatExternalSubmitResult> turn = Requests.Track(
                    task: panel.SubmitMessageFromExternalResultAsync(
                        messageText: "Reply briefly with READY " + RunId + ". Do not call tools or change the world.",
                        options: new CoreAiChatExternalSubmitOptions { DeadlineCancellationToken = deadline.Token },
                        cancellationToken: cancellation.Token));
                yield return WaitTask(task: turn, seconds: 95f, label: "published demo panel real completion",
                    cancellation: cancellation);
                Assert.IsTrue(condition: turn.Result.Admitted,
                    message: "The actual panel rejected the turn: " + turn.Result.Rejection);
                LastCompletion = turn.Result.Completion;
                AssertCompletion(result: LastCompletion);
                Assert.IsFalse(condition: panel.IsBusy,
                    message: "The actual panel must return to idle after its terminal result.");
            }
            else
            {
                yield return Turn(role: BuiltInAgentRoleIds.SmartChat,
                    prompt: "Reply briefly with READY " + RunId + ". Do not call tools or change the world.",
                    timeoutSeconds: 90f, maxOutputTokens: 128);
            }

            Receipt(status: "MODEL",
                detail: "typed nonempty successful completion; model=" + LastCompletion.Model + "; tools=" +
                        (LastCompletion.ExecutedToolCalls?.Count ?? 0));
        }

        internal IEnumerator Turn(string role, string prompt, float timeoutSeconds, int maxOutputTokens = 1024,
            string[] tools = null)
        {
            AssertHttpRole(role: role);
            IAiOrchestrationService orchestrator = Scope.Container.Resolve<IAiOrchestrationService>();
            IAiTaskResultService typed = orchestrator as IAiTaskResultService;
            Assert.IsNotNull(anObject: typed,
                message: "The real scene orchestration path must expose truthful completion results.");
            Assert.IsTrue(condition: typed.SupportsTaskResults);
            CancellationTokenSource cancellation = Requests.CreateCancellation();
            cancellation.CancelAfter(delay: TimeSpan.FromSeconds(value: Requests.Cap(desiredSeconds: timeoutSeconds)));
            Task<LlmCompletionResult> turn = Requests.Track(task: typed.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = role,
                Hint = prompt,
                TraceId = RunId,
                SourceTag = RunId,
                CancellationScope = RunId,
                LuaScriptVersionKey = RunId,
                AllowedToolNames = tools,
                MaxOutputTokens = maxOutputTokens,
                MaxToolCallRoundtrips = 8
            }, cancellationToken: cancellation.Token));
            yield return WaitTask(task: turn, seconds: timeoutSeconds + 2f, label: "actual scene role " + role,
                cancellation: cancellation);
            LastCompletion = turn.Result;
            AssertCompletion(result: LastCompletion);
        }

        internal IEnumerator UiModelTurn(string caption, string role, string input, string requiredTool)
        {
            AssertHttpRole(role: role);
            Component button = null;
            yield return WaitUntil(
                () => (button = FindButton(caption: caption)) != null &&
                      Read<bool>(target: button, property: "interactable"),
                seconds: 10f, label: "actual " + caption + " readiness");
            Component owner = button.GetComponentsInParent<MonoBehaviour>()
                .SingleOrDefault(candidate => candidate != null && candidate.GetType().Name == "CoreAiDemoPanel");
            Assert.IsNotNull(anObject: owner, message: "The action button must belong to the actual demo panel.");
            Component field = owner.GetComponentsInChildren<MonoBehaviour>()
                .SingleOrDefault(candidate =>
                    candidate != null && candidate.GetType().FullName == "TMPro.TMP_InputField");
            Assert.IsNotNull(anObject: field, message: "The demo must expose its actual text input.");
            Write(target: field, property: "text", value: input);
            yield return null;
            Assert.AreEqual(expected: input, actual: Read<string>(target: field, property: "text"),
                message: "The real demo input must retain the submitted description.");
            int baseline = CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0;
            _uiRoles.Add(item: role);
            InitialObservedEffectChildren = GameObject.Find(name: "GenieRoot")?.transform.childCount ?? 0;
            MaximumObservedEffectChildren = InitialObservedEffectChildren;
            Assert.IsTrue(condition: Read<bool>(target: button, property: "interactable"),
                message: "The actual demo action must remain ready after entering its description.");
            Call(target: Read<object>(target: button, property: "onClick"), method: "Invoke");
            yield return WaitUntil(() => !Read<bool>(target: button, property: "interactable") ||
                                         (CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0) > baseline,
                seconds: 10f, label: "actual " + caption + " UI admits the real model turn");
            yield return null;
            yield return WaitUntil(() =>
            {
                Match mana = Regex.Match(input: ReadUiText(),
                    pattern: @"mana \(code-enforced guard\): <b>(\d+)/100</b>");
                if (mana.Success)
                    MinimumObservedMana = Math.Min(val1: MinimumObservedMana,
                        val2: int.Parse(s: mana.Groups[groupnum: 1].Value));
                MaximumObservedEffectChildren = Math.Max(val1: MaximumObservedEffectChildren,
                    val2: GameObject.Find(name: "GenieRoot")?.transform.childCount ?? 0);
                return Read<bool>(target: button, property: "interactable");
            }, seconds: 100f, label: "actual " + caption + " real model turn");
            // WHY end on the re-enabled action and not on a new tool receipt: a turn that ends in a provider
            // error (401, 429, empty reply) re-enables the button without a receipt, and waiting for one
            // turned a 137 ms failure into an opaque 100-second timeout. The short grace covers a receipt
            // recorded in the frame after the button re-enables.
            float receiptGrace = Time.realtimeSinceStartup + 2f;
            while ((CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0) <= baseline &&
                   Time.realtimeSinceStartup < receiptGrace) yield return null;

            string text = ReadUiText();
            StringAssert.DoesNotContain(expected: "✘", actual: text,
                message: "The actual demo reports a failed model/tool turn: " + text);
            IReadOnlyList<LlmToolCallRecord> history = CoreAi.GetToolCallHistorySnapshot();
            List<LlmToolCallRecord> own = history.Skip(count: baseline).Where(record => record != null).ToList();
            Assert.IsTrue(
                condition: own.Any(record => record.Info.ToolName == requiredTool && record.Status == "completed"),
                message: "The actual demo agent must execute " + requiredTool + "; a textual promise is insufficient.");
            Assert.IsFalse(
                condition: own.Any(record =>
                    record.Status == "failed" || record.Status == "cancelled" || record.Status == "error"),
                message: "The demo model turn produced a failed tool receipt.");
            StringAssert.DoesNotContain(expected: "(empty response", actual: text);
            Receipt(status: "MODEL_ACTION", detail: caption + "; actual tool=" + requiredTool + "; calls=" + own.Count);
        }

        internal string NewModId(string suffix)
        {
            string id = RunId + "_" + suffix;
            ReserveModId(id: id);
            return id;
        }

        internal void ReserveModId(string id)
        {
            Assert.IsNotNull(anObject: Runtime, message: "This scene needs the actual mods composition.");
            ILuaModSourceStore sourceStore = ModsContainer.Resolve<ILuaModSourceStore>();
            if (Runtime.IsLoaded(caller: Actor, id: id) || sourceStore.TryLoad(id: id, source: out _, manifest: out _))
                Ignore(reason: "The sample id '" + id +
                               "' already exists; QA must preserve its loaded source and saved package.");

            _ownedModIds.Add(item: id);
        }

        internal void AssertModHealthy(string id)
        {
            LuaModInfo info = Runtime.ListMods(caller: Actor).FirstOrDefault(mod => mod.Id == id);
            Assert.IsNotNull(anObject: info, message: "Expected loaded QA mod: " + id);
            Assert.IsFalse(condition: info.Quarantined, message: "The owned QA mod was quarantined.");
            Assert.AreEqual(expected: 0, actual: info.ErrorCount,
                message: "The owned QA mod produced handler failures.");
            Assert.IsEmpty(collection: Runtime.GetRecentHandlerErrors(caller: Actor, modId: id));
        }

        private void AssertOwnedStorageCanAdmitAndRoundTrip()
        {
            string id = RunId + "_storage_probe";
            FileLuaModSourceStore sources = ModsContainer.Resolve<FileLuaModSourceStore>();
            ILuaModSourceAdmission admission = sources;
            Assert.IsTrue(condition: admission.CanAdmit(modId: id, refusal: out string refusal),
                message: "A fresh owned source root must admit a mod before a live request: " + refusal);
            ILuaModStore state = ModsContainer.Resolve<ILuaModStore>();
            Assert.IsInstanceOf<FileLuaModStore>(actual: state);
            try
            {
                state.Set(modId: id, key: "qa_probe", value: RunId);
                Assert.AreEqual(expected: RunId, actual: state.Get(modId: id, key: "qa_probe"),
                    message: "The real file-backed key/value store must round-trip before a paid model turn.");
            }
            finally
            {
                state.Clear(modId: id);
            }

            Receipt(status: "STORAGE_PREFLIGHT",
                detail: "fresh source admission and real file-backed owned key/value roundtrip passed");
        }

        internal long Revision(RbxInstance instance)
        {
            Assert.IsTrue(
                condition: WorldHost.Registry.TryGetRecord(id: instance.Id, record: out InstanceRecord record));
            return record.Revision;
        }

        internal IEnumerator WaitTask(Task task, float seconds, string label, CancellationTokenSource cancellation)
        {
            return PlayModeTestAwait.WaitTask(task: task, timeoutSeconds: Requests.Cap(desiredSeconds: seconds),
                operationName: label, cancellationOnTimeout: cancellation);
        }

        internal IEnumerator WaitUntil(Func<bool> predicate, float seconds, string label)
        {
            return PlayModeTestAwait.WaitUntil(predicate: predicate,
                timeoutSeconds: Requests.Cap(desiredSeconds: seconds), operationName: label);
        }

        internal IEnumerator WaitSeconds(float seconds)
        {
            float end = Time.realtimeSinceStartup + Requests.Cap(desiredSeconds: seconds);
            while (Time.realtimeSinceStartup < end) yield return null;
        }

        internal void Receipt(string status, string detail)
        {
            if (status == "PASS" || status == "PARTIAL" || status == "IGNORED") _reported = true;

            TestContext.WriteLine(value: "LIVE_DEMO_RECEIPT status=" + status + " scene=" + _scenePath +
                                         " run=" + RunId + " seconds=" +
                                         (Time.realtimeSinceStartup - _started).ToString(format: "0.00") + " detail=" +
                                         detail);
        }

        internal void Ignore(string reason)
        {
            Receipt(status: "IGNORED", detail: reason);
            Assert.Ignore(message: reason);
        }

        internal IEnumerator Close()
        {
            List<string> cleanupErrors = new();
            try
            {
                _installers?.Dispose();
                _installers = null;
                s_loadingSession = null;
                Panel?.StopAgent();
                if (Scope != null && Scope.Container != null)
                {
                    IAiOrchestrationService orchestrator = Scope.Container.Resolve<IAiOrchestrationService>();
                    foreach (string role in _uiRoles) orchestrator.CancelTasks(cancellationScope: role);

                    orchestrator.CancelTasks(cancellationScope: RunId);
                }

                yield return Requests.CancelAllAndDrain();
                if (Runtime != null)
                {
                    foreach (string id in _ownedModIds)
                        try
                        {
                            Runtime.ForgetMod(caller: Actor, id: id);
                            ModsContainer.Resolve<ILuaModSourceStore>().Delete(id: id);
                            ModsContainer.Resolve<ILuaModStore>().Clear(modId: id);
                        }
                        catch (Exception exception)
                        {
                            cleanupErrors.Add(item: "Owned mod cleanup " + id + ": " + exception.Message);
                        }

                    foreach (KeyValuePair<string, string> saved in _originalModSources)
                        if (!Runtime.TryGetModSource(caller: Actor, id: saved.Key, source: out string source) ||
                            source != saved.Value)
                            cleanupErrors.Add(item: "A pre-existing loaded mod changed: " + saved.Key);

                    ILuaModSourceStore sourceStore = ModsContainer.Resolve<ILuaModSourceStore>();
                    foreach (KeyValuePair<string, string> saved in _originalManifests)
                        if (!sourceStore.TryLoad(id: saved.Key, source: out string source,
                                manifest: out LuaModManifest manifest) ||
                            source + "\n" + JsonUtility.ToJson(obj: manifest) != saved.Value)
                            cleanupErrors.Add(item: "A pre-existing saved mod changed: " + saved.Key);
                }

                if (_opened) yield return PlayModeSceneSandbox.UnloadToEmptyScene();

                RestoreSettings();
                foreach (string directory in _ownedStorageRoots)
                    try
                    {
                        string absolute = Path.GetFullPath(path: directory);
                        bool owned = absolute == _worldStoreRoot || absolute == _modStateRoot ||
                                     absolute == _modSourceRoot;
                        Assert.IsTrue(
                            condition: owned && absolute != Path.GetPathRoot(path: absolute) &&
                                       !string.IsNullOrEmpty(value: Path.GetFileName(path: absolute)),
                            message: "Cleanup may remove only a reserved GUID-owned QA directory.");
                        if (Directory.Exists(path: absolute))
                        {
                            Assert.IsFalse(
                                condition: (File.GetAttributes(path: absolute) & FileAttributes.ReparsePoint) != 0,
                                message: "Cleanup refuses a redirected QA directory.");
                            Directory.Delete(path: absolute, recursive: true);
                        }
                    }
                    catch (Exception exception)
                    {
                        cleanupErrors.Add(item: "Owned directory cleanup: " + exception.Message);
                    }

                foreach (KeyValuePair<string, byte[]> original in _assetBytes)
                    if (!File.Exists(path: original.Key) ||
                        !original.Value.SequenceEqual(second: File.ReadAllBytes(path: original.Key)))
                        cleanupErrors.Add(item: "A shared settings asset changed on disk: " + original.Key);

                if (_capturing)
                {
                    Application.logMessageReceived -= Capture;
                    _capturing = false;
                }

                if (s_activeSession == this) s_activeSession = null;
            }
            finally
            {
                RestoreSettings();
                s_loadingSession = null;
                if (_capturing)
                {
                    Application.logMessageReceived -= Capture;
                    _capturing = false;
                }

                if (s_activeSession == this) s_activeSession = null;
            }

            if (!_reported)
                Receipt(status: "INCOMPLETE",
                    detail: "test did not reach its acceptance receipt; inspect the NUnit failure and earlier phases");

            Assert.IsEmpty(collection: cleanupErrors, message: string.Join(separator: "\n", values: cleanupErrors));
            Assert.IsEmpty(collection: _errors,
                message: "Unexpected scene/provider/runtime errors:\n" + string.Join(separator: "\n", values: _errors));
        }

        internal void RestoreSettings()
        {
            foreach (KeyValuePair<CoreAISettingsAsset, string> snapshot in _settings)
                if (snapshot.Key != null)
                {
                    EditorJsonUtility.FromJsonOverwrite(json: snapshot.Value, objectToOverwrite: snapshot.Key);
                    if (_initiallyDirtySettings.Contains(item: snapshot.Key))
                        EditorUtility.SetDirty(target: snapshot.Key);
                    else
                        EditorUtility.ClearDirty(target: snapshot.Key);
                }

            CoreAISettingsAsset.SetInstance(settings: _previousSettings);
            CoreAISettings.Instance = _previousSettings;
        }

        private void AssertHttpRole(string role)
        {
            ILlmClientRegistry registry = Scope.Container.Resolve<ILlmClientRegistry>();
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi,
                actual: registry.ResolveExecutionModeForRole(roleId: role),
                message:
                "The actual role route must use the explicit HTTP client; local/native/Offline routes are prohibited in this live fixture: " +
                role);
        }

        internal static void AssertCompletion(LlmCompletionResult result)
        {
            Assert.IsNotNull(anObject: result, message: "The production path returned no typed completion.");
            Assert.IsTrue(condition: result.Ok,
                message: "Real provider turn failed: " + result.ErrorCode + " " + result.Error);
            Assert.AreEqual(expected: LlmErrorCode.None, actual: result.ErrorCode);
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: result.Content),
                message: "The real model returned no visible answer.");
            foreach (LlmToolCallTrace call in result.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>())
                Assert.IsTrue(condition: call.Success,
                    message: "A real tool call failed: " + call.Name + " " + call.Detail);
        }

        internal static object FindComponent(string typeName)
        {
            object component = TryFindComponent(typeName: typeName);
            Assert.IsNotNull(anObject: component, message: "Missing actual published scene component: " + typeName);
            return component;
        }

        internal static object TryFindComponent(string typeName)
        {
            return Object.FindObjectsByType<MonoBehaviour>(findObjectsInactive: FindObjectsInactive.Include,
                    sortMode: FindObjectsSortMode.None)
                .FirstOrDefault(component => component != null && component.GetType().Name == typeName);
        }

        internal static object Call(object target, string method, params object[] arguments)
        {
            Assert.IsNotNull(anObject: target);
            MethodInfo member = target.GetType().GetMethods(bindingAttr: BindingFlags.Instance | BindingFlags.Public)
                .SingleOrDefault(candidate =>
                    candidate.Name == method && candidate.GetParameters().Length == arguments.Length);
            Assert.IsNotNull(anObject: member,
                message: "Missing public runtime driver: " + target.GetType().Name + "." + method);
            try
            {
                return member.Invoke(obj: target, parameters: arguments);
            }
            catch (TargetInvocationException exception)
            {
                throw exception.InnerException ?? exception;
            }
        }

        internal static T Read<T>(object target, string property)
        {
            Assert.IsNotNull(anObject: target);
            PropertyInfo member = target.GetType()
                .GetProperty(name: property, bindingAttr: BindingFlags.Instance | BindingFlags.Public);
            Assert.IsNotNull(anObject: member,
                message: "Missing public runtime state: " + target.GetType().Name + "." + property);
            return (T)member.GetValue(obj: target);
        }

        internal static void Write(object target, string property, object value)
        {
            PropertyInfo member = target.GetType()
                .GetProperty(name: property, bindingAttr: BindingFlags.Instance | BindingFlags.Public);
            Assert.IsNotNull(anObject: member,
                message: "Missing public runtime input: " + target.GetType().Name + "." + property);
            member.SetValue(obj: target, value: value);
        }

        internal static Component FindButton(string caption, string rowId = null)
        {
            foreach (MonoBehaviour component in Object.FindObjectsByType<MonoBehaviour>(
                         sortMode: FindObjectsSortMode.None))
            {
                if (component == null || component.GetType().FullName != "UnityEngine.UI.Button") continue;

                string label = ReadUiText(root: component.transform);
                if (label != caption &&
                    !component.name.Equals(value: "Button_" + caption, comparisonType: StringComparison.Ordinal))
                    continue;

                if (rowId == null || ReadUiText(root: component.transform.parent).Contains(value: rowId))
                    return component;
            }

            return null;
        }

        internal static void Click(string caption, string rowId = null)
        {
            Component button = FindButton(caption: caption, rowId: rowId);
            Assert.IsNotNull(anObject: button, message: "Missing real scene button: " + caption + " row=" + rowId);
            Assert.IsTrue(condition: Read<bool>(target: button, property: "interactable"),
                message: "Scene button is disabled: " + caption);
            Call(target: Read<object>(target: button, property: "onClick"), method: "Invoke");
        }

        internal static string ReadUiText(Transform root = null)
        {
            MonoBehaviour[] components = root == null
                ? Object.FindObjectsByType<MonoBehaviour>(sortMode: FindObjectsSortMode.None)
                : root.GetComponentsInChildren<MonoBehaviour>();
            List<string> text = new();
            foreach (MonoBehaviour component in components)
                if (component != null && component.GetType().FullName == "TMPro.TextMeshProUGUI")
                    text.Add(item: Read<string>(target: component, property: "text"));

            return string.Join(separator: "\n", values: text);
        }

        private void SnapshotAndOverride(CoreAISettingsAsset settings, PlayModeOpenAiTestConfig.ResolvedConfig config)
        {
            if (settings == null || _settings.ContainsKey(key: settings)) return;

            if (EditorUtility.IsDirty(target: settings)) _initiallyDirtySettings.Add(item: settings);
            _settings.Add(key: settings, value: EditorJsonUtility.ToJson(obj: settings));
            string path = AssetDatabase.GetAssetPath(assetObject: settings);
            if (!string.IsNullOrEmpty(value: path) && File.Exists(path: path))
                _assetBytes[key: path] = File.ReadAllBytes(path: path);

            settings.ConfigureHttpApi(baseUrl: config.BaseUrl, key: config.ApiKey, model: config.Model, temperature: 0f,
                timeoutSeconds: 120, maxTokens: 1024, overrideTemperature: true);
            settings.ConfigureFallbackBackend(enabled: false, secondaryBaseUrl: "", secondaryModel: "");
            settings.SetOrchestratorTimeoutSeconds(seconds: 130f);
            settings.SetMaxToolCallRoundtrips(value: 8);
            CoreAISettingsOptions options = settings.ToOptions();
            options.EnableStreaming = config.Streaming;
            options.MaxLlmRequestRetries = 0;
            options.MaxContextOverflowRetries = 0;
            options.LogToolCallArguments = true;
            settings.ApplyOptions(options: options);
            if (!string.IsNullOrWhiteSpace(value: config.ExtraBodyJson))
                foreach (JProperty property in JObject.Parse(json: config.ExtraBodyJson).Properties())
                    settings.SetProviderBodyParameter(key: property.Name, value: property.Value.DeepClone());

            EditorUtility.ClearDirty(target: settings);
        }

        private void IsolateContainerStorage(IContainerBuilder builder)
        {
            Component origin = builder.ApplicationOrigin as Component;
            if (origin == null || origin.gameObject.scene.path != _scenePath) return;

            Dictionary<Type, Func<IObjectResolver, object>> replacements = new();
            HashSet<Type> required = new();
            if (origin is CoreAILifetimeScope core)
            {
                builder.RegisterInstance<ILlmEndpointRegistryStore>(instance: new FileLlmEndpointRegistryStore(
                    path: Path.Combine(path1: _worldStoreRoot, path2: "llm-endpoints.json")));
                replacements.Add(key: typeof(FileLuaScriptVersionStore), resolver =>
                    new FileLuaScriptVersionStore(logger: resolver.Resolve<IGameLogger>(),
                        jsonFilePath: Path.Combine(path1: _worldStoreRoot, path2: "lua-versions.json")));
                replacements.Add(key: typeof(FileDataOverlayVersionStore), resolver =>
                    new FileDataOverlayVersionStore(logger: resolver.Resolve<IGameLogger>(),
                        jsonFilePath: Path.Combine(path1: _worldStoreRoot, path2: "overlays.json")));
                replacements.Add(key: typeof(AuditLogWriter), resolver =>
                    new AuditLogWriter(folder: Path.Combine(path1: _worldStoreRoot, path2: "Audit"),
                        options: new AuditLogWriterOptions()));
#if !UNITY_WEBGL
                replacements.Add(typeof(ITokenCalibrationStore), resolver =>
                    new FileTokenCalibrationStore(Path.Combine(_worldStoreRoot, "token-calibration.json"), null));
#endif
                required.UnionWith(other: replacements.Keys);
                replacements.Add(key: typeof(FileSkillStore), resolver =>
                    new FileSkillStore(rootDirectory: Path.Combine(path1: _worldStoreRoot, path2: "Skills"),
                        log: resolver.Resolve<ILog>()));
                replacements.Add(key: typeof(WorldStateManager), resolver => new WorldStateManager(
                    logger: resolver.Resolve<IGameLogger>(), prefabRegistry: resolver.Resolve<ICoreAiPrefabRegistry>(),
                    allowPrimitives: resolver.ResolveOrDefault<ICoreAISettings>()?.AllowWorldPrimitives ?? true,
                    saveFilePath: Path.Combine(path1: _worldStoreRoot, path2: "world_state.json")));
                required.Add(item: typeof(WorldStateManager));
                if (core.ConfiguredAgentMemoryPersistenceMode == AgentMemoryPersistenceMode.Persistent)
                {
                    replacements.Add(key: typeof(FileAgentMemoryStore), resolver =>
                        new FileAgentMemoryStore(log: resolver.Resolve<ILog>(),
                            rootDirectory: Path.Combine(path1: _worldStoreRoot, path2: "AgentMemory"),
                            maxChatHistoryMessages: core.ConfiguredChatHistoryMessageCap,
                            maxTranscriptEntries: core.ConfiguredTranscriptEntryCap));
                    replacements.Add(key: typeof(FileConversationSummaryStore), resolver =>
                        new FileConversationSummaryStore(
                            rootDirectory: Path.Combine(path1: _worldStoreRoot, path2: "Summaries"),
                            log: resolver.Resolve<ILog>(),
                            afterWrite: CoreAiWebGlPersistence.Sync,
                            token => CoreAiWebGlPersistence.SyncAsync(cancellationToken: token).AsTask()));
                    required.Add(item: typeof(FileAgentMemoryStore));
                    required.Add(item: typeof(FileConversationSummaryStore));
                }
            }
            else if (origin is CoreAiModsLifetimeScope)
            {
                // WHY: the root already contains the GUID; a second Stores/SHA256 namespace can exceed Windows' source-path limit.
                replacements.Add(key: typeof(FileLuaModStore), resolver =>
                    new FileLuaModStore(rootDirectory: _modStateRoot));
                replacements.Add(key: typeof(FileLuaModSourceStore), resolver =>
                    new FileLuaModSourceStore(rootDirectory: _modSourceRoot));
                replacements.Add(key: typeof(FileRbxWorldPackageStore), resolver =>
                    new FileRbxWorldPackageStore(
                        rootDirectory: Path.Combine(path1: _worldStoreRoot, path2: "WorldPackages"),
                        startupNamespace: RunId));
                required.UnionWith(other: replacements.Keys);
            }
            else
            {
                return;
            }

            HashSet<Type> replaced = ReplaceStorageRegistrations(builder: builder, replacements: replacements);
            if (replaced.Contains(item: typeof(WorldStateManager)))
                builder.RegisterBuildCallback(resolver => Assert.AreEqual(
                    expected: Path.GetFullPath(path: Path.Combine(path1: _worldStoreRoot, path2: "world_state.json")),
                    actual: resolver.Resolve<WorldStateManager>().SaveFilePath,
                    message:
                    "The real world snapshot manager must use the owned path before its entry point initializes."));
            foreach (Type type in required)
                Assert.IsTrue(condition: replaced.Contains(item: type),
                    message: "The real scene's storage factory was not isolated before any service could resolve: " +
                             type.FullName);
            if (origin is CoreAILifetimeScope)
                _isolationApplied = true;
            else
                _modsStorageIsolated = true;
            Receipt(status: "ISOLATED",
                detail: origin.GetType().Name + "; exact original builder slots replaced=" + replaced.Count);
        }

        internal static HashSet<Type> ReplaceStorageRegistrations(
            IContainerBuilder builder, IReadOnlyDictionary<Type, Func<IObjectResolver, object>> replacements)
        {
            HashSet<Type> replaced = new();
            int count = builder.Count;
            for (int index = 0; index < count; index++)
            {
                Registration original = builder[index: index].Build();
                if (replacements.TryGetValue(key: original.ImplementationType,
                        value: out Func<IObjectResolver, object> factory))
                {
                    Assert.IsTrue(condition: replaced.Add(item: original.ImplementationType),
                        message: "Unexpected duplicate production storage factory: " + original.ImplementationType);
                    builder[index: index] = new StorageRegistrationBuilder(original: original, factory: factory);
                }
            }

            Assert.AreEqual(expected: count, actual: builder.Count,
                message: "Storage isolation must replace registrations rather than append duplicate singleton types.");
            return replaced;
        }

        private sealed class StorageRegistrationBuilder : RegistrationBuilder
        {
            private readonly Registration _original;
            private readonly Func<IObjectResolver, object> _factory;

            internal StorageRegistrationBuilder(Registration original, Func<IObjectResolver, object> factory)
                : base(implementationType: original.ImplementationType, lifetime: original.Lifetime)
            {
                _original = original;
                _factory = factory;
            }

            public override Registration Build()
            {
                return new Registration(implementationType: _original.ImplementationType, lifetime: _original.Lifetime,
                    interfaceTypes: _original.InterfaceTypes, provider: new StorageInstanceProvider(factory: _factory),
                    key: _original.Key);
            }
        }

        private sealed class StorageInstanceProvider : IInstanceProvider
        {
            private readonly Func<IObjectResolver, object> _factory;

            internal StorageInstanceProvider(Func<IObjectResolver, object> factory)
            {
                _factory = factory;
            }

            public object SpawnInstance(IObjectResolver resolver)
            {
                return _factory(arg: resolver);
            }
        }

        [PostProcessScene(callbackOrder: -50)]
        private static void PatchGeneratedMirrorSceneMetadata()
        {
            PublishedDemoLiveSession session = s_loadingSession;
            if (session == null || !EditorApplication.isPlaying || BuildPipeline.isBuildingPlayer) return;

            Type identityType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType(name: "Mirror.NetworkIdentity", throwOnError: false))
                .FirstOrDefault(type => type != null);
            FieldInfo sceneId = identityType?.GetField(name: "sceneId",
                bindingAttr: BindingFlags.Public | BindingFlags.Instance);
            if (sceneId != null)
            {
                string yaml = File.ReadAllText(path: session._scenePath);
                foreach (Component identity in Resources.FindObjectsOfTypeAll(type: identityType).Cast<Component>())
                {
                    if (identity.gameObject.scene.path != session._scenePath ||
                        (ulong)sceneId.GetValue(obj: identity) != 0) continue;
                    MonoScript script = MonoScript.FromMonoBehaviour(behaviour: (MonoBehaviour)identity);
                    string guid = AssetDatabase.AssetPathToGUID(path: AssetDatabase.GetAssetPath(assetObject: script));
                    Assert.IsFalse(condition: yaml.Contains(value: "guid: " + guid),
                        message: "A baked Mirror identity has sceneId zero; repair the authored scene.");
                    sceneId.SetValue(obj: identity, value: ++s_mirrorSceneId);
                    session.Receipt(status: "COMPATIBILITY",
                        detail: "optional Mirror generated identity received transient scene metadata: " +
                                identity.name);
                }
            }
        }

        private void Capture(string condition, string stackTrace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Assert || type == LogType.Exception)
                _errors.Add(item: type + ": " + condition + "\n" + stackTrace);
        }
    }

    /// <summary>Registration isolation keeps the original file store and never invokes the replaced default factory.</summary>
    public sealed class PublishedDemoStorageRegistrationPlayModeTests
    {
        [Test]
        public void ExactSlotReplacement_PreservesFileStoreContractAndSingleton_WithoutOpeningDefaultStore()
        {
            string root =
                Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(), path2: "CoreAI.LiveQA",
                    path3: Guid.NewGuid().ToString(format: "N")));
            Assert.IsFalse(condition: Directory.Exists(path: root),
                message: "The test may own only a previously absent GUID directory.");
            int defaultFactoryCalls = 0;
            ContainerBuilder builder = new();
            builder.Register<FileLuaModSourceStore>(resolver =>
            {
                defaultFactoryCalls++;
                throw new InvalidOperationException(message: "The original default storage factory must never run.");
            }, lifetime: Lifetime.Singleton).AsSelf().As<ILuaModSourceStore>();
            Registration original = builder[index: 0].Build();
            Dictionary<Type, Func<IObjectResolver, object>> replacements = new()
            {
                [key: typeof(FileLuaModSourceStore)] = resolver => new FileLuaModSourceStore(rootDirectory: root)
            };
            HashSet<Type> replaced =
                PublishedDemoLiveSession.ReplaceStorageRegistrations(builder: builder, replacements: replacements);
            Registration isolated = builder[index: 0].Build();
            CollectionAssert.AreEquivalent(expected: original.InterfaceTypes, actual: isolated.InterfaceTypes);
            Assert.AreEqual(expected: original.ImplementationType, actual: isolated.ImplementationType);
            Assert.AreEqual(expected: original.Lifetime, actual: isolated.Lifetime);
            Assert.AreEqual(expected: original.Key, actual: isolated.Key);
            Assert.AreEqual(expected: 1, actual: replaced.Count);
            Assert.AreEqual(expected: 0, actual: defaultFactoryCalls,
                message: "Describing and replacing a factory must not construct the old store.");
            IObjectResolver container = builder.Build();
            try
            {
                ILuaModSourceStore store = container.Resolve<ILuaModSourceStore>();
                Assert.IsInstanceOf<FileLuaModSourceStore>(actual: store);
                Assert.AreSame(expected: store, actual: container.Resolve<FileLuaModSourceStore>());
                Assert.AreSame(expected: store, actual: container.Resolve<ILuaModSourceStore>());
                store.Save(id: "qa_owned", source: "return 7", manifest: new LuaModManifest { Id = "qa_owned" });
                Assert.IsTrue(condition: store.TryLoad(id: "qa_owned", source: out string source,
                    manifest: out LuaModManifest manifest));
                Assert.AreEqual(expected: "return 7", actual: source);
                Assert.AreEqual(expected: "qa_owned", actual: manifest.Id);
                Assert.IsTrue(condition: Directory.EnumerateFiles(path: root, searchPattern: "*",
                    searchOption: SearchOption.AllDirectories).Any());
                Assert.AreEqual(expected: 0, actual: defaultFactoryCalls);
            }
            finally
            {
                container.Dispose();
                string expectedBase =
                    Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(), path2: "CoreAI.LiveQA")) +
                    Path.DirectorySeparatorChar;
                Assert.IsTrue(condition: root.StartsWith(value: expectedBase,
                    comparisonType: StringComparison.Ordinal));
                if (Directory.Exists(path: root))
                {
                    Assert.IsFalse(condition: (File.GetAttributes(path: root) & FileAttributes.ReparsePoint) != 0,
                        message: "The test refuses recursive cleanup of a redirected directory.");
                    Directory.Delete(path: root, recursive: true);
                }
            }
        }
    }
}
#endif
