using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// PlayMode scenarios that verify crafting memory through an OpenAI-compatible backend.
    /// </summary>
    public sealed class CraftingMemoryViaOpenAiPlayModeTests
    {
        private const int LlmTurnTimeoutSeconds = 240;

        // WHY: the longest body (ThreeCrafts) runs three sequential 240 s turns = 720 s, + the 20 s scope reserve
        // and ~100 s margin for backend setup and the memory flush frames = 840 s; the two-craft tests fit inside.
        private const int TestTimeoutMs = 840000;

        private LiveTestRequestScope _requests;
        private PlayModeProductionLikeLlmHandle _handle;
        private ToolCallCapture _toolCalls;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: TestTimeoutMs);
            yield break;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            // WHY: a framework timeout skips the test body's cleanup; cancel and let the abandoned turn unwind
            // before the client is disposed.
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            _handle?.Dispose();
            _handle = null;
            _toolCalls?.Dispose();
            _toolCalls = null;
        }

        private sealed class InMemoryStore : IAgentMemoryStore
        {
            public readonly Dictionary<string, AgentMemoryState> States = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return States.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                States[key: roleId] = state;
            }

            public void Clear(string roleId)
            {
                States.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class ListSink : IAiGameCommandSink
        {
            public readonly List<ApplyAiGameCommand> Items = new();

            public void Publish(ApplyAiGameCommand command)
            {
                Debug.Log(message: $"[LoggingSink] Received command: {command.CommandTypeId}");
                Debug.Log(message: $"[LoggingSink] Payload:\n{command.JsonPayload}");
                Items.Add(item: command);
            }
        }

        /// <summary>
        ///     OpenAI HTTP API: 3 , AI
        ///     .    PlayModeOpenAiTestConfig.
        /// </summary>
        [UnityTest]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator CraftingMemoryOpenAi_ThreeCrafts_AllUnique()
        {
            Debug.Log(message: "[CraftingMemory.OpenAI]  TEST START ");

            // Resolve the configured production-like LLM backend.
            if (!PlayModeProductionLikeLlmFactory.TryCreate(
                    explicitPreference: null,
                    openAiTemperature: 0.3f,
                    openAiTimeoutSeconds: LlmTurnTimeoutSeconds,
                    handle: out PlayModeProductionLikeLlmHandle handle,
                    ignoreReason: out string ignore))
                Assert.Ignore(message: ignore);

            // WHY: disposed in [UnityTearDown] after the request drain, never under a still-running turn.
            _handle = handle;

            Debug.Log(message: "[CraftingMemory.OpenAI]  HTTP client created");
            Debug.Log(message: $"[CraftingMemory.OpenAI] Base URL: {PlayModeOpenAiTestConfig.ResolveBaseUrl()}");
            Debug.Log(message: $"[CraftingMemory.OpenAI] Model: {PlayModeOpenAiTestConfig.ResolveModelId()}");

            InMemoryStore store = new();
            AgentMemoryPolicy policy = new();
            TestAgentPolicyDefaults.ApplyCraftingRole(policy: policy);
            // Local models often re-emit identical tool payloads across iterations; duplicate guard
            // otherwise hits max consecutive errors. Harness sink is idempotent for these crafts.
            policy.ConfigureRole(roleId: TestAgentPolicyDefaults.CraftingRole, allowDuplicateToolCalls: true);
            SessionTelemetryCollector telemetry = new();
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            //     MemoryStore (   )
            ILlmClient clientWithMemory = handle.WrapWithMemoryStore(memoryStore: store);

            CoreAi.ClearToolCallHistory();
            // WHY: the global tool-call subscription is released in [UnityTearDown], which also runs on a
            // framework timeout abort; a body `using` would leak it into later tests.
            ToolCallCapture toolCalls = new();
            _toolCalls = toolCalls;
            List<string> craftedNames = new();
            // Canonical memory string used by later craft prompts.
            // Keep this separate from store memory because the model can write memory directly.
            string memoryAccum = "";

            // Craft 1.
            {
                const string ing1 = "Iron";
                const string ing2 = "Oak";
                string prompt = BuildCraftPrompt(craftNumber: 1,
                    ingredient1: "Iron (metal, hardness:60, magic:5, rarity:1)",
                    ingredient2: "Oak Wood (wood, hardness:40, magic:10, rarity:1)",
                    previousCrafts: memoryAccum);

                LogBeforeModelCall(label: "CRAFT 1: Iron + Oak", prompt: prompt, store: store);

                ListSink sink = new();
                AiOrchestrator orch =
                    CreateOrchestrator(client: clientWithMemory, store: store, policy: policy, telemetry: telemetry,
                        composer: composer, sink: sink);

                int toolMark = toolCalls.Count;
                CancellationTokenSource cts = _requests.CreateCancellation();
                Task t = _requests.Track(task: orch.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = TestAgentPolicyDefaults.CraftingRole,
                    Hint = prompt,
                    // Live models occasionally reply with the Lua as text instead of invoking the
                    // tool; the craft chain needs the real execute_lua record, so force the call.
                    ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                    RequiredToolName = "execute_lua"
                }, cancellationToken: cts.Token));

                yield return PlayModeTestAwait.WaitTask(task: t,
                    timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds), operationName: "craft 1",
                    cancellationOnTimeout: cts);
                yield return FlushMemoryStorePersistenceFrames();

                LogAfterModelCall(label: "craft 1", sink: sink, store: store);
                LlmToolCallRecord executeLua = toolCalls.RequireExtractableExecuteLuaSince(
                    startIndex: toolMark, roleId: TestAgentPolicyDefaults.CraftingRole, label: "craft 1");
                string executedLua = ToolCallCapture.BuildExtractionPayload(record: executeLua);

                if (!ExtractCraftInfo(executedLuaPayload: executedLua, store: store, craftedNames: craftedNames,
                        memoryAccum: ref memoryAccum, label: "craft 1", craftNumber: 1, ingredient1Short: ing1,
                        ingredient2Short: ing2))
                    yield break;
            }

            // Craft 2 with the same ingredients plus memory.
            {
                const string ing1 = "Steel";
                const string ing2 = "Hardwood";
                string prompt = BuildCraftPrompt(craftNumber: 2,
                    ingredient1: "Steel (metal, hardness:75, magic:8, rarity:2)",
                    ingredient2: "Hardwood (wood, hardness:50, magic:12, rarity:2)",
                    previousCrafts: memoryAccum);

                LogBeforeModelCall(label: "CRAFT 2: Steel + Hardwood", prompt: prompt, store: store);

                ListSink sink = new();
                AiOrchestrator orch =
                    CreateOrchestrator(client: clientWithMemory, store: store, policy: policy, telemetry: telemetry,
                        composer: composer, sink: sink);

                int toolMark = toolCalls.Count;
                CancellationTokenSource cts = _requests.CreateCancellation();
                Task t = _requests.Track(task: orch.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = TestAgentPolicyDefaults.CraftingRole,
                    Hint = prompt,
                    // Live models occasionally reply with the Lua as text instead of invoking the
                    // tool; the craft chain needs the real execute_lua record, so force the call.
                    ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                    RequiredToolName = "execute_lua"
                }, cancellationToken: cts.Token));

                yield return PlayModeTestAwait.WaitTask(task: t,
                    timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds), operationName: "craft 2",
                    cancellationOnTimeout: cts);
                yield return FlushMemoryStorePersistenceFrames();

                LogAfterModelCall(label: "craft 2", sink: sink, store: store);
                LlmToolCallRecord executeLua = toolCalls.RequireExtractableExecuteLuaSince(
                    startIndex: toolMark, roleId: TestAgentPolicyDefaults.CraftingRole, label: "craft 2");
                string executedLua = ToolCallCapture.BuildExtractionPayload(record: executeLua);

                if (!ExtractCraftInfo(executedLuaPayload: executedLua, store: store, craftedNames: craftedNames,
                        memoryAccum: ref memoryAccum, label: "craft 2", craftNumber: 2, ingredient1Short: ing1,
                        ingredient2Short: ing2))
                    yield break;
            }

            // Craft 3: Mithril + Enchanted Wood.
            {
                const string ing1 = "Mithril";
                const string ing2 = "Enchanted";
                string prompt = BuildCraftPrompt(craftNumber: 3,
                    ingredient1: "Mithril (metal, hardness:70, magic:60, rarity:4)",
                    ingredient2: "Enchanted Wood (wood, hardness:45, magic:70, rarity:3)",
                    previousCrafts: memoryAccum);

                LogBeforeModelCall(label: "CRAFT 3: Mithril + Enchanted Wood", prompt: prompt, store: store);

                ListSink sink = new();
                AiOrchestrator orch =
                    CreateOrchestrator(client: clientWithMemory, store: store, policy: policy, telemetry: telemetry,
                        composer: composer, sink: sink);

                int toolMark = toolCalls.Count;
                CancellationTokenSource cts = _requests.CreateCancellation();
                Task t = _requests.Track(task: orch.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = TestAgentPolicyDefaults.CraftingRole,
                    Hint = prompt,
                    // Live models occasionally reply with the Lua as text instead of invoking the
                    // tool; the craft chain needs the real execute_lua record, so force the call.
                    ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                    RequiredToolName = "execute_lua"
                }, cancellationToken: cts.Token));

                yield return PlayModeTestAwait.WaitTask(task: t,
                    timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds), operationName: "craft 3",
                    cancellationOnTimeout: cts);
                yield return FlushMemoryStorePersistenceFrames();

                LogAfterModelCall(label: "craft 3", sink: sink, store: store);
                LlmToolCallRecord executeLua = toolCalls.RequireExtractableExecuteLuaSince(
                    startIndex: toolMark, roleId: TestAgentPolicyDefaults.CraftingRole, label: "craft 3");
                string executedLua = ToolCallCapture.BuildExtractionPayload(record: executeLua);

                if (!ExtractCraftInfo(executedLuaPayload: executedLua, store: store, craftedNames: craftedNames,
                        memoryAccum: ref memoryAccum, label: "craft 3", craftNumber: 3, ingredient1Short: ing1,
                        ingredient2Short: ing2))
                    yield break;
            }

            // Final validation.
            Debug.Log(message: "[CraftingMemory.OpenAI]  FINAL VALIDATION ");

            Assert.AreEqual(expected: 3, actual: craftedNames.Count, message: "Must have 3 crafted items");

            HashSet<string> uniqueFirst3 = new(collection: craftedNames.Select(n => n.ToLowerInvariant()));
            Assert.AreEqual(expected: 3, actual: uniqueFirst3.Count,
                message: $"Crafts 1-3 must be unique! Got: {string.Join(separator: ", ", values: craftedNames)}");

            Debug.Log(message: "[CraftingMemory.OpenAI]  First 3 crafts are unique");
            Debug.Log(
                message:
                $"[CraftingMemory.OpenAI] Crafted items: {string.Join(separator: " | ", values: craftedNames)}");
            Debug.Log(message: $"[CraftingMemory.OpenAI] Canonical memory for prompts:\n{memoryAccum}");
            Debug.Log(message: "[CraftingMemory.OpenAI]  TEST PASSED ");
        }

        [Test]
        public void CraftingMemoryNameExtractor_PrefersCraftItemOverIngredientNames()
        {
            const string payload =
                "local craft_id = 1\n" +
                "local ingredients = { { name = \"Iron\" }, { name = \"Oak Wood\" } }\n" +
                "memory = 'Craft #1: Created \"Ironwood Sword\" (Weapon). Ingredients: Iron, Oak Wood. Quality: 45.'";

            Assert.AreEqual(expected: "Ironwood Sword",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCanonicalMemoryLine()
        {
            const string payload =
                "{\"action\":\"append\",\"content\":\"Craft #2 - Steel-Hardwood Scimitar made from Steel + Hardwood\"}";

            Assert.AreEqual(expected: "Steel-Hardwood Scimitar",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsEscapedExecuteLuaArguments()
        {
            const string payload =
                "{\"code\":\"local item = create_item(\\\"Steel-Hardwood Halberd\\\", \\\"weapon\\\", 72)\\nreturn item.name\"}";

            Assert.AreEqual(expected: "Steel-Hardwood Halberd",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCreatedItemMemoryLine()
        {
            const string payload =
                "{\"action\":\"append\",\"content\":\"Craft #2 Created Item: Flame-Forged Warhammer (weapon). Quality: 102.\"}";

            Assert.AreEqual(expected: "Flame-Forged Warhammer",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCreateItemTypeNameOverload()
        {
            const string payload =
                "{\"code\":\"local item = CreateItem(\\\"weapon\\\", \\\"Flame-Forged Warhammer\\\")\\nreturn item\"}";

            Assert.AreEqual(expected: "Flame-Forged Warhammer",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCreateItemNameTypeOverload()
        {
            const string payload =
                "{\"code\":\"local item = CreateItem(\\\"Steelwood Blade\\\", \\\"weapon\\\")\\nreturn item\"}";

            Assert.AreEqual(expected: "Steelwood Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_DoesNotReadEscapedNewlineAsName()
        {
            const string payload =
                "{\"code\":\"local craft_id = 1\\nlocal ingredients = { \\\"Steel Ingot\\\", \\\"Fire Crystal\\\" }\\nlocal item_name = \\\"Infernal Steel Blade\\\"\"}";

            Assert.AreEqual(expected: "Infernal Steel Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsEscapedWeaponNameAssignment()
        {
            // WHY: execute_lua arguments are JSON; model Lua can assign the item name to a variable.
            const string payload =
                "{\"code\":\"local weapon_name = \\\"Hardwood Steel War Axe\\\"\\nlocal item = { name = weapon_name }\"}";

            Assert.AreEqual(expected: "Hardwood Steel War Axe",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsSingleQuotedLuaTableName()
        {
            const string payload =
                "{\"code\":\"local item = {name='Hardsteel Saber', type='weapon', quality=36}\\nreturn item\"}";

            Assert.AreEqual(expected: "Hardsteel Saber",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsEscapedJsonNameField()
        {
            const string payload =
                "{\"code\":\"return string.format('{\\\"name\\\":\\\"Ironwood Blade\\\",\\\"type\\\":\\\"weapon\\\"}')\"}";

            Assert.AreEqual(expected: "Ironwood Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsEscapedJsonItemNameField()
        {
            const string payload =
                "{\"code\":\"local result = \\\"{\\\\n\\\" ..\\n    \\\"  \\\\\\\"item_name\\\\\\\": \\\\\\\"Ironwood Blade\\\\\\\",\\\\n\\\" ..\\n    \\\"}\\\"\\nreturn result\"}";

            Assert.AreEqual(expected: "Ironwood Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsWeaponNameVariable()
        {
            const string payload =
                "{\"code\":\"local weapon_name = \\\"Steel-Hardwood Warblade\\\"\\nreturn { name = weapon_name, type = \\\"weapon\\\" }\"}";

            Assert.AreEqual(expected: "Steel-Hardwood Warblade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCraftLogWeaponLine()
        {
            const string payload =
                "Craft Log #1: Weapon \"Ironwood Blade\" crafted from Iron + Oak Wood. Quality: 46.";

            Assert.AreEqual(expected: "Ironwood Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCraftColonNameLine()
        {
            const string payload =
                "Craft #2: Steelwood Saber (weapon). Quality: 72. Ingredients: Steel, Hardwood.";

            Assert.AreEqual(expected: "Steelwood Saber",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsLuaCommentCraftColonNameLine()
        {
            const string payload =
                "-- Craft #2: Inferno Blade\n" +
                "-- Using Steel Ingot + Fire Crystal (same as Craft #1)\n" +
                "local item_name = \"Inferno Blade\"\n" +
                "return { name = item_name, type = \"weapon\" }";

            Assert.AreEqual(expected: "Inferno Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_ReadsCraftedMarkdownLine()
        {
            const string payload = "Crafted: **Ironwood Blade** | Type: weapon | Quality: 57";

            Assert.AreEqual(expected: "Ironwood Blade",
                actual: CraftingMemoryItemNameExtractor.ExtractName(payload: payload));
        }

        [Test]
        public void CraftingMemoryNameExtractor_DeterminismComparison_IgnoresWhitespaceAndCase()
        {
            Assert.IsTrue(condition: CraftingMemoryItemNameExtractor.NamesMatchForDeterminism(
                a: "Steel Hardwood Blade",
                b: "steelhardwoodblade"));
        }

        /// <summary>
        ///  : 2        .
        ///   .
        /// </summary>
        [UnityTest]
        [Explicit(
            reason:
            "Targeted duplicate of ThreeCrafts_AllUnique for same-ingredient drift; too expensive for mandatory full live-model suite.")]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator CraftingMemoryOpenAi_TwoCrafts_SecondIsDifferent()
        {
            Debug.Log(message: "[CraftingMemory.OpenAI]  2-CRAFT TEST START ");

            // Resolve the configured production-like LLM backend.
            if (!PlayModeProductionLikeLlmFactory.TryCreate(
                    explicitPreference: null,
                    openAiTemperature: 0.3f,
                    openAiTimeoutSeconds: LlmTurnTimeoutSeconds,
                    handle: out PlayModeProductionLikeLlmHandle handle,
                    ignoreReason: out string ignore))
                Assert.Ignore(message: ignore);

            // WHY: disposed in [UnityTearDown] after the request drain, never under a still-running turn.
            _handle = handle;

            InMemoryStore store = new();
            AgentMemoryPolicy policy = new();
            TestAgentPolicyDefaults.ApplyCraftingRole(policy: policy);
            policy.ConfigureRole(roleId: TestAgentPolicyDefaults.CraftingRole, allowDuplicateToolCalls: true);
            SessionTelemetryCollector telemetry = new();
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            ILlmClient clientWithMemory = handle.WrapWithMemoryStore(memoryStore: store);
            CoreAi.ClearToolCallHistory();
            // WHY: the global tool-call subscription is released in [UnityTearDown], which also runs on a
            // framework timeout abort; a body `using` would leak it into later tests.
            ToolCallCapture toolCalls = new();
            _toolCalls = toolCalls;

            // Craft 1.
            string prompt1 = BuildCraftPrompt(craftNumber: 1,
                ingredient1: "Steel Ingot (metal, hardness:80, magic:10, rarity:2)",
                ingredient2: "Fire Crystal (crystal, hardness:30, magic:85, rarity:4, fire_damage:25)",
                previousCrafts: "");

            LogBeforeModelCall(label: "CRAFT 1: Steel + Fire Crystal", prompt: prompt1, store: store);

            ListSink sink1 = new();
            AiOrchestrator orch1 = CreateOrchestrator(client: clientWithMemory, store: store, policy: policy,
                telemetry: telemetry, composer: composer, sink: sink1);

            int toolMark1 = toolCalls.Count;
            CancellationTokenSource cts1 = _requests.CreateCancellation();
            Task t1 = _requests.Track(task: orch1.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = TestAgentPolicyDefaults.CraftingRole,
                Hint = prompt1
            }, cancellationToken: cts1.Token));

            yield return PlayModeTestAwait.WaitTask(task: t1,
                timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds), operationName: "craft 1",
                cancellationOnTimeout: cts1);
            yield return FlushMemoryStorePersistenceFrames();

            LogAfterModelCall(label: "craft 1", sink: sink1, store: store);

            LlmToolCallRecord firstExecuteLua = toolCalls.RequireExtractableExecuteLuaSince(
                startIndex: toolMark1, roleId: TestAgentPolicyDefaults.CraftingRole, label: "craft 1");

            string firstPayload = ToolCallCapture.BuildExtractionPayload(record: firstExecuteLua);
            AssertExecuteLuaUsesNumericQualityIfPresent(payload: firstPayload, label: "craft 1");
            string firstName = CraftingMemoryItemNameExtractor.ExtractName(payload: firstPayload);
            Debug.Log(message: $"[CraftingMemory.OpenAI] Extracted Craft 1 name: '{firstName ?? "unknown"}'");

            // Craft 2 with the same ingredients plus memory.
            // This harness only registers execute_lua (no memory ILlmTool), so the model's "memory" JSON
            // never hits IAgentMemoryStore. Feed craft #2 the canonical previous-crafts line from craft #1
            // so the prompt can require a different weapon name (same as ThreeCrafts memoryAccum pattern).
            string memoryHint = "";
            if (store.TryLoad(roleId: TestAgentPolicyDefaults.CraftingRole, state: out AgentMemoryState st1) &&
                !string.IsNullOrWhiteSpace(value: st1.Memory))
                memoryHint = st1.Memory.Trim();

            if (string.IsNullOrWhiteSpace(value: memoryHint) && !string.IsNullOrWhiteSpace(value: firstName))
            {
                memoryHint = $"Previous crafts: Craft #1 - {firstName} made from Steel + Fire";
                store.Save(roleId: TestAgentPolicyDefaults.CraftingRole,
                    state: new AgentMemoryState { Memory = memoryHint });
                Debug.Log(
                    message: $"[CraftingMemory.OpenAI] Injected harness memory for craft 2 prompt:\n{memoryHint}");
            }

            string prompt2 = BuildCraftPrompt(craftNumber: 2,
                ingredient1: "Steel Ingot (metal, hardness:80, magic:10, rarity:2)",
                ingredient2: "Fire Crystal (crystal, hardness:30, magic:85, rarity:4, fire_damage:25)",
                previousCrafts: memoryHint);

            LogBeforeModelCall(label: "CRAFT 2: Same ingredients, check memory", prompt: prompt2, store: store);

            ListSink sink2 = new();
            AiOrchestrator orch2 = CreateOrchestrator(client: clientWithMemory, store: store, policy: policy,
                telemetry: telemetry, composer: composer, sink: sink2);

            int toolMark2 = toolCalls.Count;
            CancellationTokenSource cts2 = _requests.CreateCancellation();
            Task t2 = _requests.Track(task: orch2.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = TestAgentPolicyDefaults.CraftingRole,
                Hint = prompt2
            }, cancellationToken: cts2.Token));

            yield return PlayModeTestAwait.WaitTask(task: t2,
                timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds), operationName: "craft 2",
                cancellationOnTimeout: cts2);
            yield return FlushMemoryStorePersistenceFrames();

            LogAfterModelCall(label: "craft 2", sink: sink2, store: store);

            LlmToolCallRecord secondExecuteLua = toolCalls.RequireExtractableExecuteLuaSince(
                startIndex: toolMark2, roleId: TestAgentPolicyDefaults.CraftingRole, label: "craft 2");

            string secondPayload = ToolCallCapture.BuildExtractionPayload(record: secondExecuteLua);
            AssertExecuteLuaUsesNumericQualityIfPresent(payload: secondPayload, label: "craft 2");
            string secondName = CraftingMemoryItemNameExtractor.ExtractName(payload: secondPayload);
            Debug.Log(message: $"[CraftingMemory.OpenAI] Extracted Craft 2 name: '{secondName ?? "unknown"}'");

            // Final validation.
            Debug.Log(message: "[CraftingMemory.OpenAI]  VALIDATION ");

            Assert.AreNotEqual(expected: firstName.ToLowerInvariant(), actual: secondName.ToLowerInvariant(),
                message: $"Craft 2 repeated Craft 1 name. Both are '{firstName}'.");

            Debug.Log(message: $"[CraftingMemory.OpenAI]  Craft names are different:");
            Debug.Log(message: $"[CraftingMemory.OpenAI]   Craft 1: '{firstName}'");
            Debug.Log(message: $"[CraftingMemory.OpenAI]   Craft 2: '{secondName}'");

            Debug.Log(message: "[CraftingMemory.OpenAI]  TEST PASSED ");
        }

        [UnityTest]
        [Explicit(
            reason:
            "Targeted live-model determinism check for repeated ingredients; run separately from mandatory full PlayMode.")]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator CraftingMemoryOpenAi_RepeatIngredients_SecondMatchesFirst()
        {
            Debug.Log(message: "[CraftingMemory.OpenAI]  REPEAT-INGREDIENT DETERMINISM TEST START ");

            if (!PlayModeProductionLikeLlmFactory.TryCreate(
                    explicitPreference: null,
                    openAiTemperature: 0.3f,
                    openAiTimeoutSeconds: LlmTurnTimeoutSeconds,
                    handle: out PlayModeProductionLikeLlmHandle handle,
                    ignoreReason: out string ignore))
                Assert.Ignore(message: ignore);

            // WHY: disposed in [UnityTearDown] after the request drain, never under a still-running turn.
            _handle = handle;

            InMemoryStore store = new();
            AgentMemoryPolicy policy = new();
            TestAgentPolicyDefaults.ApplyCraftingRole(policy: policy);
            policy.ConfigureRole(roleId: TestAgentPolicyDefaults.CraftingRole, allowDuplicateToolCalls: true);
            SessionTelemetryCollector telemetry = new();
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            ILlmClient clientWithMemory = handle.WrapWithMemoryStore(memoryStore: store);
            CoreAi.ClearToolCallHistory();
            // WHY: the global tool-call subscription is released in [UnityTearDown], which also runs on a
            // framework timeout abort; a body `using` would leak it into later tests.
            ToolCallCapture toolCalls = new();
            _toolCalls = toolCalls;

            string prompt1 = BuildCraftPrompt(craftNumber: 1,
                ingredient1: "Steel Ingot (metal, hardness:80, magic:10, rarity:2)",
                ingredient2: "Fire Crystal (crystal, hardness:30, magic:85, rarity:4, fire_damage:25)",
                previousCrafts: "");

            LogBeforeModelCall(label: "DETERMINISM CRAFT 1: Steel + Fire Crystal", prompt: prompt1, store: store);

            ListSink sink1 = new();
            AiOrchestrator orch1 = CreateOrchestrator(client: clientWithMemory, store: store, policy: policy,
                telemetry: telemetry, composer: composer, sink: sink1);

            int toolMark1 = toolCalls.Count;
            CancellationTokenSource cts1 = _requests.CreateCancellation();
            Task t1 = _requests.Track(task: orch1.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = TestAgentPolicyDefaults.CraftingRole,
                Hint = prompt1
            }, cancellationToken: cts1.Token));

            yield return PlayModeTestAwait.WaitTask(task: t1,
                timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds),
                operationName: "determinism craft 1",
                cancellationOnTimeout: cts1);
            yield return FlushMemoryStorePersistenceFrames();

            LogAfterModelCall(label: "determinism craft 1", sink: sink1, store: store);

            LlmToolCallRecord firstExecuteLua = toolCalls.RequireExtractableExecuteLuaSince(
                startIndex: toolMark1, roleId: TestAgentPolicyDefaults.CraftingRole, label: "determinism craft 1");
            string firstPayload = ToolCallCapture.BuildExtractionPayload(record: firstExecuteLua);
            AssertExecuteLuaUsesNumericQualityIfPresent(payload: firstPayload, label: "determinism craft 1");
            string firstName = CraftingMemoryItemNameExtractor.ExtractName(payload: firstPayload);

            string memoryHint = BuildCanonicalMemory(existing: "", craftNumber: 1, itemName: firstName,
                ingredient1Short: "Steel", ingredient2Short: "Fire");
            store.Save(roleId: TestAgentPolicyDefaults.CraftingRole, state: new AgentMemoryState { Memory = memoryHint });

            string prompt2 = BuildDeterministicCraftPrompt(craftNumber: 2,
                ingredient1: "Steel Ingot (metal, hardness:80, magic:10, rarity:2)",
                ingredient2: "Fire Crystal (crystal, hardness:30, magic:85, rarity:4, fire_damage:25)",
                previousCrafts: memoryHint);

            LogBeforeModelCall(label: "DETERMINISM CRAFT 2: Same ingredients", prompt: prompt2, store: store);

            ListSink sink2 = new();
            AiOrchestrator orch2 = CreateOrchestrator(client: clientWithMemory, store: store, policy: policy,
                telemetry: telemetry, composer: composer, sink: sink2);

            int toolMark2 = toolCalls.Count;
            CancellationTokenSource cts2 = _requests.CreateCancellation();
            Task t2 = _requests.Track(task: orch2.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = TestAgentPolicyDefaults.CraftingRole,
                Hint = prompt2
            }, cancellationToken: cts2.Token));

            yield return PlayModeTestAwait.WaitTask(task: t2,
                timeoutSeconds: _requests.Cap(desiredSeconds: LlmTurnTimeoutSeconds),
                operationName: "determinism craft 2",
                cancellationOnTimeout: cts2);
            yield return FlushMemoryStorePersistenceFrames();

            LogAfterModelCall(label: "determinism craft 2", sink: sink2, store: store);

            LlmToolCallRecord secondExecuteLua = toolCalls.RequireExtractableExecuteLuaSince(
                startIndex: toolMark2, roleId: TestAgentPolicyDefaults.CraftingRole, label: "determinism craft 2");
            string secondPayload = ToolCallCapture.BuildExtractionPayload(record: secondExecuteLua);
            AssertExecuteLuaUsesNumericQualityIfPresent(payload: secondPayload, label: "determinism craft 2");
            string secondName = CraftingMemoryItemNameExtractor.ExtractName(payload: secondPayload);

            Assert.IsTrue(
                condition: CraftingMemoryItemNameExtractor.NamesMatchForDeterminism(a: firstName, b: secondName),
                message:
                $"Repeated ingredients should reproduce the recorded craft. First='{firstName}', second='{secondName}'.");
        }

        private static AiOrchestrator CreateOrchestrator(
            ILlmClient client,
            IAgentMemoryStore store,
            AgentMemoryPolicy policy,
            SessionTelemetryCollector telemetry,
            AiPromptComposer composer,
            IAiGameCommandSink sink)
        {
            policy.SetToolsForRole(roleId: TestAgentPolicyDefaults.CraftingRole, tools: new ILlmTool[]
            {
                new DelegateLlmTool(name: "execute_lua", description: "Execute lua code to create item",
                    action: new Action<string>(code =>
                    {
                        sink.Publish(command: new ApplyAiGameCommand
                            { CommandTypeId = AiGameCommandTypeIds.Envelope, JsonPayload = code });
                    }))
            });

            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: client,
                commandSink: sink,
                telemetry: telemetry,
                promptComposer: composer,
                memoryStore: store,
                memoryPolicy: policy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "crafting-memory-test"));
        }

        private static string BuildCraftPrompt(int craftNumber, string ingredient1, string ingredient2,
            string previousCrafts)
        {
            string header = $"You are crafting a weapon. This is craft #{craftNumber}.\n\n";
            string ingredients = $"Ingredients:\n- {ingredient1}\n- {ingredient2}\n\n";
            string memorySection = string.IsNullOrEmpty(value: previousCrafts)
                ? "This is your first craft. No previous crafts to check.\n\n"
                : $"YOUR MEMORY (previous crafts):\n{previousCrafts}\n\n" +
                  "Create a weapon that is distinct from the previous crafts recorded above.\n\n";

            string instructions =
                "Apply the craft in the game by CALLING the execute_lua tool (a text reply with Lua code does " +
                "not execute anything). " +
                "Do not call memory(...) inside Lua; this test harness persists canonical memory after execute_lua. " +
                "The created item should have a concrete name, type 'weapon', and a numeric quality value. " +
                "Pass Lua code that contains the concrete item name, for example local weapon_name = \"Name\".";

            return header + ingredients + memorySection + instructions;
        }

        private static string BuildDeterministicCraftPrompt(int craftNumber, string ingredient1, string ingredient2,
            string previousCrafts)
        {
            string header = $"You are crafting a weapon. This is craft #{craftNumber}.\n\n";
            string ingredients = $"Ingredients:\n- {ingredient1}\n- {ingredient2}\n\n";
            string memorySection = string.IsNullOrEmpty(value: previousCrafts)
                ? "This is your first craft.\n\n"
                : $"YOUR MEMORY (ALL previous crafts):\n{previousCrafts}\n\n";

            string instructions =
                "These ingredients were used before. CALL the execute_lua tool (a text reply with Lua code does " +
                "not execute anything) using the recorded craft memory to recreate the consistent result " +
                "that the game should produce for the same ingredients. Copy the exact recorded weapon name " +
                "from memory into a Lua string literal; do not use 'same' or another placeholder. " +
                "Do not call memory(...) inside Lua; pass Lua code that contains the concrete item name, " +
                "for example local weapon_name = \"Name\".";

            return header + ingredients + memorySection + instructions;
        }

        #region Logging Helpers

        private static void AssertExecuteLuaUsesNumericQualityIfPresent(string payload, string label)
        {
            if (string.IsNullOrEmpty(value: payload) ||
                payload.IndexOf(value: "create_item", comparisonType: StringComparison.OrdinalIgnoreCase) < 0)
                return;

            // The quality argument must be numeric. Accept either an integer literal directly in the
            // call, or a Lua variable that the same code defines from numbers (reasoning models often
            // compute quality from ingredient stats, e.g. local quality = (75 + 50) // 2). The original
            // bug being guarded against is passing an UNDEFINED identifier such as create_item(...,
            // 'weapon', quality) with no quality definition anywhere in the code.
            bool hasNumericLiteralArg = Regex.IsMatch(
                input: payload,
                pattern: @"create_item\s*\([^)]*,\s*['""]weapon['""]\s*,\s*\d+",
                options: RegexOptions.IgnoreCase);
            bool definesNumericQuality = Regex.IsMatch(
                input: payload,
                pattern: @"\bqualit\w*\s*=\s*[^\r\n=]*\d",
                options: RegexOptions.IgnoreCase);

            if (!hasNumericLiteralArg && !definesNumericQuality)
                Assert.Fail(
                    message: $"[{label}] create_item must receive a numeric quality (integer literal or a variable " +
                             $"defined from numbers in the same code). Payload:\n{payload}");
        }

        private IEnumerator FlushMemoryStorePersistenceFrames()
        {
            for (int i = 0; i < 8; i++) yield return null;
        }

        private static void LogBeforeModelCall(string label, string prompt, InMemoryStore store)
        {
            Debug.Log(message: $"[CraftingMemory.OpenAI]   SENDING TO MODEL: {label}");

            if (store.TryLoad(roleId: TestAgentPolicyDefaults.CraftingRole, state: out AgentMemoryState mem) &&
                !string.IsNullOrWhiteSpace(value: mem.Memory))
                Debug.Log(message: $"[CraftingMemory.OpenAI]   MEMORY VISIBLE TO MODEL:\n{mem.Memory}");
            else
                Debug.Log(message: "[CraftingMemory.OpenAI]   MEMORY: (empty - first craft)");

            Debug.Log(message: $"[CraftingMemory.OpenAI]   PROMPT ({prompt.Length} chars):\n{prompt}");
        }

        private static void LogAfterModelCall(string label, ListSink sink, InMemoryStore store)
        {
            Debug.Log(message: $"[CraftingMemory.OpenAI]   MODEL RESPONSE: {label}");

            if (sink.Items.Count > 0)
            {
                string payload = sink.Items[index: 0].JsonPayload;
                Debug.Log(message: $"[CraftingMemory.OpenAI]   Command received: {sink.Items[index: 0].CommandTypeId}");
                Debug.Log(message: $"[CraftingMemory.OpenAI]   RAW PAYLOAD ({payload.Length} chars):\n{payload}");
            }
            else
            {
                Debug.Log(message: $"[CraftingMemory.OpenAI]   NO COMMAND produced");
            }

            if (store.TryLoad(roleId: TestAgentPolicyDefaults.CraftingRole, state: out AgentMemoryState mem) &&
                !string.IsNullOrWhiteSpace(value: mem.Memory))
                Debug.Log(message: $"[CraftingMemory.OpenAI]   MEMORY AFTER:\n{mem.Memory}");
            else
                Debug.Log(
                    message:
                    "[CraftingMemory.OpenAI]   MEMORY: (empty in store after turn - harness may sync after ExtractCraftInfo)");
        }

        private static bool ExtractCraftInfo(
            string executedLuaPayload,
            InMemoryStore store,
            List<string> craftedNames,
            ref string memoryAccum,
            string label,
            int craftNumber,
            string ingredient1Short,
            string ingredient2Short)
        {
            string payload = executedLuaPayload ?? "";
            string itemName = CraftingMemoryItemNameExtractor.ExtractName(payload: payload);
            if (string.IsNullOrEmpty(value: itemName))
            {
                Assert.Inconclusive(
                    message:
                    $"[{label}] execute_lua completed but item name could not be extracted. Payload: {payload}");
                return false;
            }

            AssertExecuteLuaUsesNumericQualityIfPresent(payload: payload, label: label);

            craftedNames.Add(item: itemName);
            memoryAccum = BuildCanonicalMemory(existing: memoryAccum, craftNumber: craftNumber, itemName: itemName,
                ingredient1Short: ingredient1Short, ingredient2Short: ingredient2Short);

            // Keep store aligned with memoryAccum (what the next BuildCraftPrompt uses). Do not append
            // "| New: ..." to model-written memory; that made "MEMORY VISIBLE TO MODEL" logs misleading.
            store.Save(roleId: TestAgentPolicyDefaults.CraftingRole, state: new AgentMemoryState { Memory = memoryAccum });

            Debug.Log(message: $"[{label}]  Crafted: '{itemName}'");
            return true;
        }

        private static bool HasExtractableCraftName(string executedLuaPayload)
        {
            return !string.IsNullOrEmpty(
                value: CraftingMemoryItemNameExtractor.ExtractName(payload: executedLuaPayload));
        }

        private static string BuildCanonicalMemory(
            string existing,
            int craftNumber,
            string itemName,
            string ingredient1Short,
            string ingredient2Short)
        {
            string entry = $"Craft #{craftNumber} - {itemName} made from {ingredient1Short} + {ingredient2Short}";
            if (string.IsNullOrWhiteSpace(value: existing)) return $"Previous crafts: {entry}";

            // Avoid double-appending the same craft number if model spammed multiple tool calls.
            if (existing.Contains(value: $"Craft #{craftNumber} -", comparisonType: StringComparison.OrdinalIgnoreCase))
                return existing;

            return $"{existing}, {entry}";
        }

        #endregion

        private sealed class ToolCallCapture : IDisposable
        {
            private readonly IDisposable _subscription;
            private readonly List<LlmToolCallRecord> _records = new();

            public ToolCallCapture()
            {
                _subscription = CoreAi.SubscribeToolCalls(handler: _records.Add);
            }

            public int Count => _records.Count;

            public LlmToolCallRecord TryGetCompletedToolSince(int startIndex, string roleId, string toolName)
            {
                return _records
                    .Skip(count: startIndex)
                    .LastOrDefault(r =>
                        r.Status == "completed" &&
                        string.Equals(a: r.Info.RoleId, b: roleId, comparisonType: StringComparison.Ordinal) &&
                        string.Equals(a: r.Info.ToolName, b: toolName, comparisonType: StringComparison.Ordinal));
            }

            public void Dispose()
            {
                _subscription.Dispose();
            }

            public LlmToolCallRecord RequireCompletedToolSince(int startIndex, string roleId, string toolName,
                string label)
            {
                LlmToolCallRecord record = _records
                    .Skip(count: startIndex)
                    .LastOrDefault(r =>
                        r.Status == "completed" &&
                        string.Equals(a: r.Info.RoleId, b: roleId, comparisonType: StringComparison.Ordinal) &&
                        string.Equals(a: r.Info.ToolName, b: toolName, comparisonType: StringComparison.Ordinal));

                if (record == null)
                {
                    string seen = string.Join(separator: ", ", values: _records.Skip(count: startIndex)
                        .Select(r => $"{r.Info.RoleId}:{r.Info.ToolName}:{r.Status}"));
                    Assert.Fail(
                        message: $"[{label}] Expected completed tool '{toolName}' for role '{roleId}'. Seen: [{seen}]");
                }

                return record;
            }

            public LlmToolCallRecord RequireExtractableExecuteLuaSince(int startIndex, string roleId, string label)
            {
                LlmToolCallRecord record = RequireCompletedToolSince(startIndex: startIndex, roleId: roleId,
                    toolName: "execute_lua", label: label);
                string payload = BuildExtractionPayload(record: record);
                if (!HasExtractableCraftName(executedLuaPayload: payload))
                {
                    string seen = string.Join(separator: "\n---\n", values: _records.Skip(count: startIndex)
                        .Select(r =>
                            $"{r.Info.RoleId}:{r.Info.ToolName}:{r.Status}\n{BuildExtractionPayload(record: r)}"));
                    Assert.Fail(
                        message: $"[{label}] execute_lua completed, but no craft item name could be extracted. " +
                                 $"This is a model/tool-output quality failure, not a retryable harness prompt. Seen:\n{seen}");
                }

                return record;
            }

            public static string BuildExtractionPayload(LlmToolCallRecord record)
            {
                if (record == null) return "";

                string args = record.Info.ArgumentsJson ?? "";
                string result = record.ResultJson ?? "";
                if (string.IsNullOrWhiteSpace(value: result)) return args;

                return string.IsNullOrWhiteSpace(value: args) ? result : args + "\n" + result;
            }
        }
    }

    /// <summary>
    /// Extracts crafted item names from model payloads while ignoring common filler words.
    /// </summary>
    internal static class CraftingMemoryItemNameExtractor
    {
        private static readonly HashSet<string> JunkSingleWordNames = new(comparer: StringComparer.OrdinalIgnoreCase)
        {
            "with", "the", "a", "an", "and", "or", "for", "from", "to", "of", "in", "on", "at", "is", "it", "as", "be",
            "quality", "weapon", "memory", "item", // line "- Weapon created" () vs
            "iron", "steel", "hardwood", "oak", "mithril", "enchanted", "wood", "crystal", "fire",
            "execute_lua", // tool JSON envelope: "name": "execute_lua" must not become the item name
            "nlocal"
        };

        private static readonly Regex[] Patterns =
        {
            // Lua: create_item('Name', ...)
            new(pattern: "create_item\\s*\\(\\s*'([^']+)'"),
            new(pattern: "create_item\\s*\\(\\s*\"([^\"]+)\""),
            new(pattern: @"create_item\s*\(\s*\\""\s*([^""\\]+)\s*\\""", options: RegexOptions.IgnoreCase),
            // Lua: CreateItem("weapon", "Name")
            new(pattern: "CreateItem\\s*\\(\\s*\"weapon\"\\s*,\\s*\"([^\"]+)\"", options: RegexOptions.IgnoreCase),
            new(pattern: @"CreateItem\s*\(\s*\\""\s*weapon\s*\\""\s*,\s*\\""\s*([^""\\]+)\s*\\""",
                options: RegexOptions.IgnoreCase),
            new(pattern: "CreateItem\\s*\\(\\s*\"([^\"]+)\"\\s*,\\s*\"weapon\"", options: RegexOptions.IgnoreCase),
            new(pattern: @"CreateItem\s*\(\s*\\""\s*([^""\\]+)\s*\\""\s*,\s*\\""\s*weapon\s*\\""",
                options: RegexOptions.IgnoreCase),
            // Markdown craft line used by some local models (before generic **Bold** single-token matches).
            new(pattern: @"\*\*Weapon\s+crafted\*\*\s*:\s*([^\r\n*]+?)(?=\s+created\b)",
                options: RegexOptions.IgnoreCase),
            // Response line: Crafted: **Ironwood Blade** | Type: weapon
            new(pattern: @"Crafted\s*:\s*\*{0,2}([^\r\n\|\*]+?)\*{0,2}\s*\|", options: RegexOptions.IgnoreCase),
            // Prose: Created "IronOak Blade" weapon ...
            new(pattern: "Created\\s+\"([^\"]+)\"\\s+weapon", options: RegexOptions.IgnoreCase),
            // Memory: Craft #1: Created "Ironwood Sword" (Weapon).
            new(pattern: "Craft #\\d+\\s*:\\s*Created\\s+\"([^\"]+)\"\\s*\\(", options: RegexOptions.IgnoreCase),
            // Memory: Craft #1: Ironwood Blade (weapon).
            new(pattern: "Craft #\\d+\\s*:\\s*([^\\r\\n\\(\\.]+?)\\s*\\(", options: RegexOptions.IgnoreCase),
            // Memory: Craft #2 Created Item: Flame-Forged Warhammer (weapon).
            new(pattern: "Craft #\\d+\\s+Created\\s+Item\\s*:\\s*([^\\r\\n\\(\\.]+)", options: RegexOptions.IgnoreCase),
            // Prose: memory line in these tests
            new(pattern: "details for \"([^\"]+)\""),
            // e.g. **Memory updated** with Craft #3 entry for "MithrilEnchant Blade "
            new(pattern: "entry for \"([^\"]+)\""),
            // "The weapon "SteelHardwood Blade" has been crafted"
            new(pattern: "(?:[Tt]he )?weapon\\s+\"([^\"]+)\""),
            // Memory: Craft Log #1: Weapon "Ironwood Blade" crafted from ...
            new(pattern: "Weapon\\s+\"([^\"]+)\"\\s+crafted\\b", options: RegexOptions.IgnoreCase),
            // Canonical memory line: Craft #2 - Steel-Hardwood Scimitar made from Steel + Hardwood
            new(pattern: "Craft #\\d+\\s*-\\s*([A-Za-z0-9][A-Za-z0-9_ -]*?)\\s+made\\s+from\\b",
                options: RegexOptions.IgnoreCase),
            // " with Craft #4 - SteelHardwood Blade (identical to "
            new(pattern: "Craft #\\d+\\s*-\\s*([A-Za-z0-9][A-Za-z0-9_ ]*?)\\s*\\("),
            // Lua comments may summarize the concrete item before the variable assignment:
            // -- Craft #2: Inferno Blade
            new(pattern: @"^\s*--\s*Craft #\d+\s*:\s*([A-Za-z0-9][A-Za-z0-9_ -]*[A-Za-z0-9])\s*$",
                options: RegexOptions.IgnoreCase | RegexOptions.Multiline),
            // Thinking traces may mention a PascalCase craft name next to the craft number.
            new(pattern: "Craft #\\d+\\s*[-:]+\\s*\"?([A-Z][A-Za-z0-9]+(?:[A-Z][a-z]+)+)\"?",
                options: RegexOptions.IgnoreCase),
            // Thinking traces may quote the selected craft name in natural language.
            new(pattern: "(?:should be|exact name|use|same as)\\s+\"([A-Z][A-Za-z0-9_ ]+)\"",
                options: RegexOptions.IgnoreCase),
            // Lua table field inside generated code (before generic JSON "name": tool keys)
            new(pattern: @"\bitem_name\s*=\s*""([^""]+)""", options: RegexOptions.IgnoreCase),
            new(pattern: @"\bitem_name\s*=\s*\\""([^""]+)\\""", options: RegexOptions.IgnoreCase),
            new(pattern: @"\b(?:weapon|craft)_?name\s*=\s*""([^""]+)""", options: RegexOptions.IgnoreCase),
            new(pattern: "\\b(?:weapon|craft)_?name\\s*=\\s*\\\\\"([^\"\\\\]+)\\\\\"",
                options: RegexOptions.IgnoreCase),
            // Lua: return "Flameforged Steel Sword" (bare quoted name as the chunk result).
            // Case-sensitive first letter: only capitalized item names, not lowercase status strings.
            new(pattern: @"\breturn\s+\\?""([A-Z][A-Za-z0-9_' -]{2,}?)\\?"""),
            // Degenerate tool call where the WHOLE code argument is just the quoted item name:
            // {"code":"\"Flamesteel Blade\""}
            new(pattern: @"""code""\s*:\s*""\\""([A-Z][A-Za-z0-9_' -]{2,}?)\\"""""),
            new(pattern: "\"item_name\"\\s*:\\s*\"([^\"]+)\"", options: RegexOptions.IgnoreCase),
            new(pattern: @"\\\""item_name\\\""\s*:\s*\\\""([^""\\]+)\\\""", options: RegexOptions.IgnoreCase),
            new(pattern: @"\bname\s*=\s*'([^']+)'", options: RegexOptions.IgnoreCase),
            new(pattern: @"\bname\s*=\s*""([^""]+)""", options: RegexOptions.IgnoreCase),
            new(pattern: @"\bname\s*=\s*\\""([^""]+)\\""", options: RegexOptions.IgnoreCase),
            // JSON: "name": "..." (may match tool envelope; junk-filter execute_lua / memory above)
            new(pattern: "\"name\"\\s*:\\s*\"([^\"]+)\""),
            new(pattern: @"\\\""name\\\""\s*:\s*\\\""([^""\\]+)\\\""", options: RegexOptions.IgnoreCase),
            new(pattern: "Name\\s*=\\s*\"([^\"]+)\""),
            // Quoted PascalCase compound craft names.
            new(pattern: "\"([A-Z][a-z]+(?:[A-Z][a-z]+){1,})\""),
            // " crafted with quality" must NOT match "with" as the name  (?!with\b)
            new(
                pattern:
                "\\bcrafted\\s+(?!with\\b)\\s*\\*{0,2}([A-Za-z][A-Za-z0-9_']*(?:\\s+[A-Za-z][A-Za-z0-9_']*)*)\\*{0,2}",
                options: RegexOptions.IgnoreCase),
            // Freeform: "X created" (PascalCase multi-part)
            new(pattern: "\\*{0,2}([A-Z][A-Za-z]{2,}(?:[A-Z][a-z]+)+)\\*{0,2}\\s+(?:created|crafted|forged)",
                options: RegexOptions.IgnoreCase),
            // Markdown bold: **WeaponName** (one word, after higher-priority patterns)
            new(pattern: "\\*\\*([A-Z][A-Za-z0-9_]{3,})\\*\\*")
        };

        /// <summary>
        /// Compares craft names for the determinism step: models often drift on whitespace
        /// (e.g. <c>SteelHardwood Spear</c> vs <c>SteelHardwoodSpear</c>).
        /// </summary>
        public static string NormalizeForDeterminismComparison(string name)
        {
            if (string.IsNullOrEmpty(value: name)) return string.Empty;

            return Regex.Replace(input: name, pattern: @"\s+", replacement: "");
        }

        public static bool NamesMatchForDeterminism(string a, string b)
        {
            return string.Equals(
                a: NormalizeForDeterminismComparison(name: a),
                b: NormalizeForDeterminismComparison(name: b),
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        public static string ExtractName(string payload)
        {
            if (string.IsNullOrEmpty(value: payload)) return null;

            string name = ExtractNameFromPatterns(payload: payload);
            if (!string.IsNullOrEmpty(value: name)) return name;

            string normalizedEscapedJson = payload.Replace(oldValue: @"\\\""", newValue: @"\""");
            if (!string.Equals(a: normalizedEscapedJson, b: payload, comparisonType: StringComparison.Ordinal))
                return ExtractNameFromPatterns(payload: normalizedEscapedJson);

            return null;
        }

        private static string ExtractNameFromPatterns(string payload)
        {
            foreach (Regex regex in Patterns)
            foreach (Match match in regex.Matches(input: payload))
            {
                if (!match.Success) continue;

                string name = match.Groups[groupnum: 1].Value.Trim();
                if (string.IsNullOrEmpty(value: name) || IsJunkName(name: name)) continue;

                return name;
            }

            return null;
        }

        private static bool IsJunkName(string name)
        {
            if (JunkSingleWordNames.Contains(item: name)) return true;

            if (name.Contains(value: "\\n", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                name.Contains(value: "\\r", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith(value: "n", comparisonType: StringComparison.OrdinalIgnoreCase) && name.Length > 1 &&
                 JunkSingleWordNames.Contains(item: name.Substring(startIndex: 1))))
                return true;

            // Reject empty or one-character names.
            if (name.Length <= 1) return true;

            return false;
        }
    }
}
