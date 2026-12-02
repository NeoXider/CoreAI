# 📖 CoreAI usage examples

Practical CoreAI examples from simple to advanced scenarios.

---

## Contents

- [Choosing tools: `WithAction` vs custom `ILlmTool`](#choosing-tools-withaction-vs-custom-illmtool)
- [Example 1: Spawning an enemy via AI](#example-1-spawning-an-enemy-via-ai)
- [Example 2: Weapon crafting (Crafting role + Agent)](#example-2-weapon-crafting-crafting-role--agent)
- [Example 3: The model repairs its own Lua](#example-3-the-model-repairs-its-own-lua)
- [Example 4: NPC merchant with inventory](#example-4-npc-merchant-with-inventory)
- [Example 5: Adaptive difficulty](#example-5-adaptive-difficulty)
- [Example 6: Custom storyteller agent](#example-6-custom-storyteller-agent)
- [Example 7: NPC with memory and events](#example-7-npc-with-memory-and-events)

---

## Choosing tools: `WithAction` vs custom `ILlmTool`

**Default path:** use **`AgentBuilder.WithAction`** (and **`WithEventTool`** when you want a decoupled `CoreAiEvents`
bus). Behind the scenes, **Microsoft.Extensions.AI** derives the JSON parameter schema from your delegate signature, so
you almost never write raw JSON Schema by hand.

**Escape hatch:** write a tool class (usually a `LlmToolBase` subclass) that **implements `IAIFunctionLlmTool`** (or
`IAIFunctionsLlmTool` for several functions) when you need bespoke schemas, shared tools across hosts, or logic that
cannot be expressed as a single `Delegate`. A class that implements only `ILlmTool` is skipped when the request is built
and never reaches the model. Template and checklist: **[TOOL_AUTHORING_GUIDE.md](TOOL_AUTHORING_GUIDE.md)**.

Example 7 below uses **`WithAction`** for synchronous game callbacks;
**[AGENT_BUILDER.md](../../CoreAI/Docs/AGENT_BUILDER.md)** contrasts all three approaches in detail.

The samples call the static `CoreAi` facade (namespace `CoreAI`), which finds the scene's `CoreAILifetimeScope`; a plain
`MonoBehaviour` needs no dependency injection (an `[Inject]` field on a scene `MonoBehaviour` stays `null` unless its
GameObject is in the scope's **Auto Inject Game Objects** list). Built agents need no `ApplyToPolicy` call: `Build()`
registers the role when CoreAI is running and the first ask registers it otherwise.

---

## Example 1: Spawning an enemy via AI

### Scenario

Creator AI reads game state and decides a new enemy should spawn for balance. Creator is CoreAI's example role, not a
built-in one: register it once with `ExampleAgentRoles.Apply(CoreAIAgent.Policy)` (the Roguelite Arena does), or a
request for `"Creator"` fails with "Unknown agent role 'Creator': nothing registers it. ...".

### Flow

```
Creator AI → World Command Tool → PrefabRegistry → GameObject.Instantiate
```

### Launch code

```csharp
using CoreAI;
using CoreAI.Ai;
using UnityEngine;

// Somewhere in your GameManager:
public class WaveManager : MonoBehaviour
{
    public async void OnWaveComplete(int waveNumber)
    {
        // Ask Creator to build the next wave (the example Creator lists the world_command profile)
        await CoreAi.OrchestrateAsync(new AiTaskRequest
        {
            RoleId = "Creator",
            Hint = $"Wave {waveNumber} complete. Player HP: 80%, DPS: 150. " +
                   "Create the next wave. Spawn 2-3 enemies using world_command tool. " +
                   "Available prefabs: Enemy, EliteBoss, Archer, Healer.",
            Priority = 10
        });
    }
}
```

### What the AI does

**Creator’s system prompt** includes balance instructions. The model reads the hint and calls tools:

```json
// Step 1: Creator calls world_command to spawn
{"name": "world_command", "arguments": {
    "action": "spawn",
    "prefabKey": "Archer",
    "targetName": "archer_w4_1",
    "x": -15, "y": 0, "z": 20
}}

// Step 2: Another enemy
{"name": "world_command", "arguments": {
    "action": "spawn",
    "prefabKey": "EliteBoss",
    "targetName": "boss_w4",
    "x": 0, "y": 0, "z": 30
}}

// Step 3: Saves to memory what it did
{"name": "memory", "arguments": {
    "action": "append",
    "content": "Wave 4: spawned 1 Archer + 1 EliteBoss (player was strong, DPS=150)"
}}
```

### Result in Unity (with **Log Tool Calls** on)

```
[ToolCall] traceId=… role=Creator tool=world_command status=OK dur=…ms
[ToolCall] traceId=… role=Creator tool=world_command status=OK dur=…ms
[ToolCall] traceId=… role=Creator tool=memory status=OK dur=…ms
```

Two new enemies appear on the scene.

### Required setup

```
CoreAiPrefabRegistryAsset:
  ├─ Key: "Enemy"      → Prefab: EnemyPrefab
  ├─ Key: "EliteBoss"  → Prefab: EliteBossPrefab
  ├─ Key: "Archer"     → Prefab: ArcherPrefab
  └─ Key: "Healer"     → Prefab: HealerPrefab

CoreAILifetimeScope → Add Lua / World Commands Module → CoreAiLuaWorldModule → prefab registry → your asset
```

---

## Example 2: Weapon crafting (Crafting role + Agent)

### Scenario

The player crafts a weapon from two ingredients. The game's own `Crafting` role decides the outcome; the Agent
creates the item via Lua. `Crafting` is not built in (the built-in roles are Agent, Analyzer, AINpc, PlainChat and
SmartChat): the game defines it once, and a request for it before that fails with "Unknown agent role 'Crafting':
nothing registers it. ...". `create_item` and `add_effect` are **your game's** Lua functions, not built-ins: the default Agent API is
`report`, `add`, the read-only `coreai_world_find` / `coreai_world_pos` / `coreai_world_exists` queries and the Rbx API.
Custom functions are registered on `LuaCsApiRegistry` through `ILuaCsGameRuntimeBindings` or
`LuaCsModStackOptions.AdditionalGameplayBindings`
(see [DEVELOPER_GUIDE §6](DEVELOPER_GUIDE.md#6-lua-for-the-agent)); the default `RegisterCoreAiMods`
composition does not take custom bindings, so either build your own Lua stack or expose the two operations as C# tools
with `AgentBuilder.WithAction` (Example 7).

### Flow

```
Player: "Craft Iron + Fire Crystal"
  ↓
Crafting → recipe analysis → JSON result
  ↓
Agent → execute_lua → create_item() + add_effect()
  ↓
Player gets "Flame Sword" (damage 45, fire 15)
```

### Defining the Crafting role

```csharp
// Once, when CoreAI is running (Build() registers the role):
new AgentBuilder("Crafting")
    .WithSystemPrompt("You are the crafting agent: numeric outcomes within designer limits. " +
                      "Answer with a small JSON object with numeric fields. No code.")
    .WithMode(AgentMode.ToolsAndChat)
    .WithMemory(MemoryToolAction.Append)
    .WithTemperature(0.0f)
    .Build();

// Optional: check that every answer is a JSON object with a number (one retry on failure).
// Register it where you configure the scope's container:
container.Resolve<CompositeRoleStructuredResponsePolicy>()
    .RegisterPolicy("Crafting", new NumericJsonResponsePolicy("Crafting"));
```

### Launch code

```csharp
public class CraftingSystem : MonoBehaviour
{
    public async void OnCraftRequest(string ingredient1, string ingredient2)
    {
        // Step 1: the Crafting role decides the craft outcome
        string mechanicResult = await CoreAi.OrchestrateAsync(new AiTaskRequest
        {
            RoleId = "Crafting",
            Hint = $"Craft recipe: {ingredient1} + {ingredient2}. " +
                   "Determine the result item, its damage, and special effects. " +
                   "Save the result to memory.",
            Priority = 8
        });

        // Step 2: Agent creates the item via Lua
        await CoreAi.OrchestrateAsync(new AiTaskRequest
        {
            RoleId = "Agent",
            Hint = $"Create the crafted item based on the recipe: {ingredient1} + {ingredient2}. " +
                   "Use execute_lua to call: " +
                   "create_item(name, base_damage) and add_effect(effect_name, value). " +
                   "Then report the result.",
            Priority = 7
        });
    }
}
```

### What the Crafting role does

```json
// The Crafting role analyzes and saves to memory:
{"name": "memory", "arguments": {
    "action": "append",
    "content": "Craft#1: Iron + Fire Crystal → Flame Sword | damage:45, fire_damage:15, weight:medium"
}}
```

Then answers with the JSON object the numeric check expects:

```json
{"item": "Flame Sword", "damage": 45, "fire_damage": 15}
```

### What Agent does

```json
{"name": "execute_lua", "arguments": {
    "code": "-- Create Flame Sword from Iron + Fire Crystal\nlocal item = create_item('Flame Sword', 45)\nadd_effect('fire_damage', 15)\nreport('Crafted: Flame Sword, damage=45, fire=15')"
}}
```

### Result (with **Log Tool Calls** on)

```
[ToolCall] traceId=… role=Crafting tool=memory status=OK dur=…ms
[ToolCall] traceId=… role=Agent tool=execute_lua status=OK dur=…ms
[Lua report] Crafted: Flame Sword, damage=45, fire=15
```

---

## Example 3: The model repairs its own Lua

### Scenario

Agent generates Lua that contains an error. The `execute_lua` tool returns the error as the tool result, so the
model can fix the code and call the tool again — all inside one turn.

### Flow

```
Roundtrip 1: LLM → execute_lua → ❌ error returned to the model
Roundtrip 2: LLM (reads the error) → execute_lua → ❌ error returned
Roundtrip 3: LLM (reads the error) → execute_lua → ✅ Success!
```

### How it works (inside the system)

```
═══════════ ROUNDTRIP 1 ═══════════

LLM → execute_lua:
  local reward = calculate_reward(player_level)  -- ❌ nil function!
  report("Reward: " .. reward)

Tool result:
  attempt to call a nil value (global 'calculate_reward')

═══════════ ROUNDTRIP 2 ═══════════

The model reads that result and writes new code:
  local reward = 50 * 3  -- use only allowed math
  report("Reward: " .. reward

Tool result:
  syntax error (missing closing parenthesis)

═══════════ ROUNDTRIP 3 ═══════════

LLM → execute_lua:
  local reward = 50 * 3
  report("Reward: " .. reward)  -- ✅ Fixed!

Tool result: success ✅
```

The built-in Agent prompt lists the available globals (`report`, the `coreai_world_find` / `coreai_world_pos` /
`coreai_world_exists` queries, the Rbx API via `read_skill('Rbx API')`). If your game adds Lua functions, list them in
the prompt too so the model does not invent functions.

### Unity console logs (with **Log Tool Calls** / **Log Results** on)

```
LLM > traceId=xyz789 role=Agent backend=…
[ToolCall] traceId=xyz789 role=Agent tool=execute_lua status=FAIL dur=…ms result=…attempt to call a nil value…
[ToolCall] traceId=xyz789 role=Agent tool=execute_lua status=FAIL dur=…ms result=…
[ToolCall] traceId=xyz789 role=Agent tool=execute_lua status=OK dur=…ms
[Lua report] Reward: 150
LLM < traceId=xyz789 role=Agent backend=… wallMs=… | …
```

### Configuration

On the `CoreAISettings` asset, **Advanced Settings → General → Retry limits**:

| Field                                          | Default | Meaning                                                                           |
|------------------------------------------------|---------|-----------------------------------------------------------------------------------|
| **Tool Call Retries** (`maxToolCallRetries`)   | 3       | Consecutive all-failed tool batches before the loop stops with a summary turn.    |
| **Lua Repair Retries** (`maxLuaRepairRetries`) | 3       | Repair generations on the opt-in envelope path (`LuaCsAiEnvelopeProcessor`) only. |

Set `maxToolCallRetries` on the `CoreAISettingsAsset` in **Advanced Settings -> General -> Tool Call Retries**.
For the global tool-roundtrip cap, set **Max Tool Call Roundtrips** or call `settings.SetMaxToolCallRoundtrips(value)`.
Portable hosts configure the injected `ICoreAISettings`; these clients do not read static overrides.

---

## Example 4: NPC merchant with inventory

### Scenario

The player talks to an NPC merchant. The NPC queries inventory and answers with stock in mind. `Merchant` is the
game's own role, defined here with `AgentBuilder`; CoreAI has no built-in merchant.

### Code

```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using UnityEngine;

public sealed class MyInventoryProvider : InventoryTool.IInventoryProvider
{
    public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new List<InventoryTool.InventoryItem>
        {
            new() { Name = "Iron Sword", Type = "weapon", Quantity = 3, Price = 50 },
            new() { Name = "Steel Axe", Type = "weapon", Quantity = 1, Price = 100 },
            new() { Name = "Health Potion", Type = "consumable", Quantity = 10, Price = 25 },
            new() { Name = "Flame Blade", Type = "weapon", Quantity = 1, Price = 250 }
        });
    }
}

public class MerchantSetup : MonoBehaviour
{
    private AgentConfig _merchant;

    void Start()
    {
        // Create inventory (or resolve via DI)
        MyInventoryProvider inventory = new MyInventoryProvider();

        // Merchant agent
        _merchant = new AgentBuilder("Merchant")
            .WithSystemPrompt(
                "You are Grok, a grumpy but lovable blacksmith. " +
                "When a customer asks about weapons, ALWAYS call get_inventory first. " +
                "Describe items with personality. Haggle on prices. " +
                "Remember what customers bought using the memory tool.")
            .WithTool(new InventoryLlmTool(inventory))
            .WithMemory()
            .WithChatHistory()
            .WithMode(AgentMode.ToolsAndChat)
            .Build();
    }

    // Wire to your dialogue UI:
    public async void OnPlayerSays(string text)
    {
        string reply = await _merchant.AskAsync(text);
        Debug.Log("Merchant: " + reply);
    }
}
```

`get_inventory` returns
`{"Success":true,"Error":null,"Items":[{"Name":"Iron Sword","Type":"weapon","Quantity":3,"Price":50},…]}`.

### Dialogue

```
🎮 Player: "What do you have?"

🤖 Merchant internally:
   1. {"name": "get_inventory", "arguments": {}}
   2. Receives: [{name: "Iron Sword", price: 50, qty: 3}, ...]
   3. Builds reply

💬 Merchant: "Ha! A customer! Listen up:
   • Iron Sword — 50 coins (3 in stock, solid iron!)
   • Steel Axe — 100 coins (last one! For serious chopper types)
   • Health Potion — 25 coins (10 in stock, stay healthy)
   • Flame Blade — 250 coins (FIRE! Literally!)
   So, buying anything?"

🎮 Player: "Flame Blade is too expensive, lower the price!"

💬 Merchant: "250?! Too pricey?! This blade was forged in the volcano’s heart!
   Fine, I like you… 220 coins. Final offer!"
```

---

## Example 5: Adaptive difficulty

### Scenario

Analyzer studies player behavior and recommends Creator adjust difficulty.

### Code

Register the example Creator first (`ExampleAgentRoles.Apply(CoreAIAgent.Policy)`). `game_config` is not attached to
any role by default: give it to Creator with `GameConfigPolicy.CreateLlmTool(store, "Creator")` as shown in
[GAME_CONFIG_GUIDE.md](GAME_CONFIG_GUIDE.md).

```csharp
using CoreAI;
using CoreAI.Ai;
using Newtonsoft.Json;
using UnityEngine;

public class AdaptiveDifficultySystem : MonoBehaviour
{
    // Called every 60 seconds
    public async void AnalyzeAndAdapt()
    {
        // Collect metrics
        var metrics = new
        {
            playerDPS = 250,
            playerHP = "95%",
            deathCount = 0,
            wavesSurvived = 12,
            playtime = "15 min",
            itemsIgnored = new[] { "Shield", "Armor", "Healing" }
        };

        // Step 1: Analyzer runs
        await CoreAi.OrchestrateAsync(new AiTaskRequest
        {
            RoleId = "Analyzer",
            Hint = $"Analyze player: {JsonConvert.SerializeObject(metrics)}",
            Priority = 3  // Low priority, background
        });

        // Step 2: Creator reacts to analysis
        await CoreAi.OrchestrateAsync(new AiTaskRequest
        {
            RoleId = "Creator",
            Hint = "The Analyzer detected the player is too dominant. " +
                   "Increase difficulty: spawn tougher enemies, reduce loot, " +
                   "add surprise mechanics. Use world_command and game_config tools.",
            Priority = 8
        });
    }
}
```

### What Analyzer does

```json
{"name": "memory", "arguments": {
    "action": "append",
    "content": "Analysis #5: Player DOMINANT. DPS=250, HP=95%, 0 deaths in 12 waves. Style: aggressive glass-cannon. Ignores defensive items. Recommendation: INCREASE difficulty, add ranged enemies, reduce healing drops."
}}
```

### What Creator does

```json
// 1. Updates game config
{"name": "game_config", "arguments": {
    "action": "update",
    "content": "{\"difficulty_multiplier\": 1.8, \"heal_drop_rate\": 0.3, \"enemy_ranged_ratio\": 0.6}"
}}

// 2. Spawns a surprise
{"name": "world_command", "arguments": {
    "action": "spawn",
    "prefabKey": "Archer",
    "targetName": "sniper_1",
    "x": 30, "y": 5, "z": 30
}}

// 3. Saves the decision
{"name": "memory", "arguments": {
    "action": "append",
    "content": "Decision: increased difficulty x1.8, reduced heals, added sniper at elevation"
}}
```

---

## Example 6: Custom storyteller agent

### Scenario

Build a storyteller agent that describes in-game events in fantasy chronicle style.

### Code

```csharp
AgentConfig storyteller = new AgentBuilder("Storyteller")
    .WithSystemPrompt(
        "You are an ancient chronicler narrating the hero's journey. " +
        "Describe events in epic fantasy prose. Use metaphors and vivid imagery. " +
        "Keep responses under 3 sentences. " +
        "Reference earlier events from the conversation.")
    .WithChatHistory()               // Conversation context: earlier events
    .WithMode(AgentMode.ChatOnly)    // Text only, no tools
    .WithTemperature(0.7f)           // More creative (sent only while temperature overriding is on)
    .Build();

// Usage:
storyteller.AskWithCallback("The player defeated the dragon boss",
    (narration) => ShowCinematicText(narration));
```

> The callback is marshaled to the caller's `SynchronizationContext` when one exists (for example, the Unity main
> thread); when called from a thread without a `SynchronizationContext`, the callback may run on a background thread and
> must not touch `UnityEngine` APIs.

### Result

```
📜 "And so the blade sang its crimson song — the ancient wyrm,
   whose wings had darkened skies for a thousand moons, fell at
   last beneath the hero's unwavering resolve. The earth itself
   trembled in solemn witness to this deed eternal."
```

---

## Example 7: NPC with memory and events

### Scenario

Build a guard who remembers the player, can raise the alarm, and open the gates.

### Code

```csharp
using System;
using CoreAI;
using CoreAI.Ai;
using UnityEngine;

public class GuardSetup : MonoBehaviour
{
    [SerializeField] private GameObject _gate;
    [SerializeField] private AudioSource _alarmAudio;

    private AgentConfig _guard;

    void Start()
    {
        _guard = new AgentBuilder("CityGuard")
            .WithSystemPrompt(
                "You are Captain Aldric, the head of the city guard. " +
                "You are suspicious of strangers but respect warriors. " +
                "If someone is suspicious, call 'raise_alarm'. " +
                "If someone shows the king's seal, call 'open_gate'. " +
                "Remember everyone you meet using memory tool.")

            // Custom actions via WithAction (Unity compiles C# 9: wrap the lambda in a delegate type)
            .WithAction("raise_alarm", "Raise the city alarm for intruders",
                new Action(() => {
                    _alarmAudio.Play();
                    Debug.Log("🚨 ALARM RAISED!");
                }))

            .WithAction("open_gate", "Open the city gate for authorized visitors",
                new Action(() => {
                    _gate.GetComponent<Animator>().SetTrigger("Open");
                    Debug.Log("🚪 Gate opened!");
                }))

            // Event via EventTool (decoupled via CoreAiEvents)
            .WithEventTool("report_crime", "Report a crime to the patrol system")

            .WithMemory()
            .WithChatHistory()
            .WithMode(AgentMode.ToolsAndChat)
            .Build();
    }

    // Wire to your dialogue UI:
    public void OnPlayerSays(string text)
    {
        _guard.AskWithCallback(text, reply => Debug.Log("Guard: " + reply));
    }
}
```

`report_crime` publishes to the `CoreAiEvents` bus; subscribe there to react to it elsewhere in your game.

### Dialogues

```
🎮 Player: "Open the gates, I am the king's envoy."

🤖 Guard (internal):
  1. Checks memory → no record of this player
  2. Decision: no proof, do not open

💬 Guard: "An envoy, you say? Every second vagabond claims that.
   Show the royal seal!"

🎮 Player: "Here is the seal." (shows item)

🤖 Guard (internal):
  1. {"name": "memory", "arguments": {"action": "write", "content": "Player showed king's seal. Authorized."}}
  2. {"name": "open_gate", "arguments": {}}

💬 Guard: "Hmm, genuine… Pardon the suspicion, my lord.
   The gates are open. Welcome to the city!"

🚪 *gates open* ✅
```

```
🎮 (Another player): "I… uh… I'm an envoy too!"

🤖 Guard (internal):
  1. {"name": "raise_alarm", "arguments": {}}
  2. {"name": "report_crime", "arguments": {}}

💬 Guard: "GUARDS! An impostor at the gates! Seize him!"

🚨 *alarm sounds* ✅
```

---

## 📋 Example matrix

| Example                                                          | Roles                         | Tools                                    | Difficulty |
|------------------------------------------------------------------|-------------------------------|------------------------------------------|:----------:|
| [Enemy spawn](#example-1-spawning-an-enemy-via-ai)               | Creator (example role)        | world_command, memory                    |     ⭐     |
| [Weapon craft](#example-2-weapon-crafting-crafting-role--agent)  | Crafting (custom) + Agent     | memory, execute_lua                      |    ⭐⭐    |
| [Lua self-repair](#example-3-the-model-repairs-its-own-lua)      | Agent                         | execute_lua (model retries on the error) |    ⭐⭐    |
| [Merchant](#example-4-npc-merchant-with-inventory)               | Merchant (custom)             | get_inventory, memory                    |     ⭐     |
| [Adaptive difficulty](#example-5-adaptive-difficulty)            | Analyzer + Creator (example)  | memory, game_config, world_command       |   ⭐⭐⭐   |
| [Storyteller](#example-6-custom-storyteller-agent)               | Storyteller (custom)          | (none — ChatOnly)                        |     ⭐     |
| [Guard](#example-7-npc-with-memory-and-events)                   | Guard (custom)                | WithAction, WithEventTool, memory        |    ⭐⭐    |

---

> 📖 **Related docs:**
> - [AGENT_BUILDER.md](../../CoreAI/Docs/AGENT_BUILDER.md) — full guide to building agents
> - [TOOL_CALL_SPEC.md](TOOL_CALL_SPEC.md) — tool specification
> - [JSON_COMMAND_FORMAT.md](JSON_COMMAND_FORMAT.md) — JSON command format
> - [QUICK_START_FULL.md](QUICK_START_FULL.md) — quick start
