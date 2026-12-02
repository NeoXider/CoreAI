# Lua as a Second Game Language

Lua scripts (LLM envelopes and long-lived mods) can read the world, change it, override gameplay
logic, and communicate with the game through events. The sandbox (`LuaCsSecureEnvironment`, see
[LUA_SANDBOX_SECURITY.md](LUA_SANDBOX_SECURITY.md)) is not weakened by this: only the binding surface
grows, and every group is gated by a capability level.

**Lua is an optional module and is off by default:** it ships in the `com.neoxider.coreaimods` package
and runs only in a scene that composes `CoreAiModsLifetimeScope`; the `COREAI_LUA` define (absent by
default) compiles in the Lua demos and test fixtures. See
[LUA_SANDBOX_SECURITY.md § Optional Module](LUA_SANDBOX_SECURITY.md#optional-module-coreai_lua).

**New to mods?** Start with [FIRST_MOD.md](FIRST_MOD.md) — "Your first Lua mod in 5 minutes". **Best practices and
anti-patterns:** [LUA_BEST_PRACTICES.md](LUA_BEST_PRACTICES.md). **Lua-CSharp: native vs
custom:** [LUA_NATIVE_APIS.md](LUA_NATIVE_APIS.md). **Access modes (Read ->
Full):** [LUA_ACCESS_MODES.md](LUA_ACCESS_MODES.md).

All bindings run on the Unity main thread.

## Capability Levels

`LuaCapabilities` (flags): `Read`, `Gameplay`, `WorldEdit`, `LogicOverride`, `Full`, `Ui`, `Ai`, `All`
(`All` = every tier except `Full` and `Ai`).

`LuaCsGameplayBindings` registers a function group only if its level is granted: a script
with `Read` physically has no world-editing functions in globals. By default (DI), `All` is granted (without `Full`).
The host grant is set on `CoreAiModsLifetimeScope`: **Enable Full Lua Access**
(`enableFullLuaAccess`) adds `Full` for `execute_lua`, `manage_mods` and rehydrated mods (see
[Host Configuration](#host-configuration-unity)).

Per-mod: `ILuaModRuntime.LoadMod(caller, id, code, caps)` scopes the mod to the intersection of its
caps and the host grant; a restricted mod **cannot** expand the host tier, and requesting `Full` on a
host without the Full grant yields only `unity_*` stubs that raise an error naming the missing grant.

Persistent mod `report()` output is muted by default. Hosts can expose
`ILuaModRuntime.SetModReportLoggingEnabled(caller, id, true)` for per-mod diagnostics when console
output is needed.

| Level           | Opens                                                                                                                                                                                                                                                                        |
|-----------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Read`          | `print`/`report`, the [Rbx API](RBX_API.md) globals (`game`, `workspace`, `Instance`, datatypes, `task`), version stores (`coreai_lua_*`/`coreai_data_*`), `coreai_world_exists/pos/find/list_prefabs/raycast`                                                               |
| `Gameplay`      | `time_*` (including `time_set_scale`), `input_*` (keyboard/mouse, read-only)                                                                                                                                                                                                 |
| `WorldEdit`     | `Instance.new` and every other [Rbx API](RBX_API.md) mutation; the classic `coreai_world_spawn`/`coreai_world_change`/`coreai_world_set_color`/`coreai_world_destroy` build functions, scenes, batches and transactions **only where the host opts in** (see the note below) |
| `LogicOverride` | `logic_define/reset/list`                                                                                                                                                                                                                                                    |
| `Full`          | `unity_find`, `unity_get/set_member`, `unity_call`, ... (reflection, opt-in)                                                                                                                                                                                                 |
| `Ui`            | `game:GetService("UxmlService")` screens from UXML and USS text and `Instance.new` of the Roblox GUI classes ([RUNTIME_UI.md](../../CoreAiUnity/Docs/RUNTIME_UI.md)); part of `All`, masked by a host with `All & ~Ui`                                                       |
| `Ai`            | `AIService` agents and `TextGenerator` ([NPC_AGENTS.md](NPC_AGENTS.md)), only when the host game sets `CoreAiLuaAiOptions.AllowAgentsFromLua` (off by default); not part of `All`                                                                                            |

Mod APIs (`hooks_on`/`hooks_every`, `store_set`/`store_get`, `events_emit`, `mods_export`/`mods_get`/`mods_call`/
`mods_list_exports`, `print`/`report`, `mod_id`) are **not gated by a capability tier** — every loaded mod gets them
regardless of its `LuaCapabilities`, since they are the mod-runtime surface itself rather than a game binding.
See [LUA_ACCESS_MODES.md](LUA_ACCESS_MODES.md).

> ### The classic `coreai_world_*` build API is opt-in
>
> The default shipping composition (`CoreAiModsInstaller`) sets `RegisterWorldEditBuildBindings =
> false`. In a game built on it, `coreai_world_spawn`, `coreai_world_change`,
> `coreai_world_set_color`, `coreai_world_destroy`, the batch/grid helpers and the transaction
> functions are **not registered**: each one is replaced by a stub that raises
> `LuaApiWithheldException` naming the withheld surface and pointing at the replacement. **Mods
> create world objects through the [Rbx API](RBX_API.md) — `Instance.new('Part')`.** The `WorldEdit`
> capability itself is still granted, because `Instance.new` requires it.
>
> The read-only queries in Stage 1 (`coreai_world_exists`, `coreai_world_pos`, `coreai_world_find`,
> `coreai_world_list_prefabs`, `coreai_world_raycast`) live at the `Read` tier and are **not** affected.
>
> Everything documented in Stage 4 below therefore applies only to a host that composes its own stack
> through `LuaCsModRuntimeFactory` with `LuaCsModStackOptions.RegisterWorldEditBuildBindings = true`
> (that option's default; the shipped installer sets it to `false`).

## Stage 1 - Reading the World (Query API)

`LuaCsWorldQueryBindings` exposes a slice of applied state; commands published by the same script
may not have applied yet:

```lua
if coreai_world_exists("Boss") then
  local p = coreai_world_pos("Boss")            -- {x=..., y=..., z=...} or nil
  local near = coreai_world_find("enemy")        -- names (case-insensitive contains), max 100
  local hit = coreai_world_raycast(p.x, p.y + 10, p.z, 0, -1, 0, 50)
  if hit then print(hit.name .. " at distance " .. hit.distance) end
end
local prefabs = coreai_world_list_prefabs()      -- keys from CoreAiPrefabRegistryAsset
```

## Stage 2 - Logic Slots (Changing Mechanics)

The game declares override points and calls `TryInvoke*` at the use site, falling back to the C# default
(`LuaCsLogicSlots`):

```csharp
slots.DeclareSlot("damage_formula");
// in combat:
double dmg = slots.TryInvokeNumber("damage_formula", out double v, atk, def) ? v : DefaultDamage(atk, def);
```

```lua
logic_define("damage_formula", function(atk, def) return atk * 1.5 - def end)
logic_list()      -- { {name="damage_formula", overridden=true}, ... }
logic_reset("damage_formula")
```

Fail-open: an override that throws or exceeds its budget (200 ms / 200k instructions) is removed
automatically, the game returns to the C# default, and the error is written to the log and `LastError`.

## Stage 3 - Persistent Mod Runtime

`ILuaModRuntime` (DI singleton backed by `LuaCsModRuntime`; `LuaModRuntimeTickDriver` ticks it every
frame). Every call takes the calling `ActorContext` first — resolve it from `IActorIdentityProvider`
(see [FIRST_MOD.md](FIRST_MOD.md) and `LuaModsDemoController`):

```csharp
modRuntime.LoadMod(host, "night_director", luaCode, LuaCapabilities.Read | LuaCapabilities.WorldEdit);
modRuntime.EmitEvent(host, "wave_started", "3");           // game -> mods (host actor only)
modRuntime.AddModEventEmittedListener(host, OnModEvent);   // mods -> game (host actor only)
modRuntime.ReloadMod(host, "night_director", newCode);   // cleans the previous run's startup objects
modRuntime.ReloadMod(host, "night_director", newCode, ModReloadMode.KeepObjects); // keeps them; returns a report
modRuntime.UnloadMod(host, "night_director");
```

A reload removes what the previous run's main chunk built before its first yield and the mod still owns
before the new chunk runs, unless `ModReloadMode.KeepObjects` is passed
([mod-system.md](../../../Docs/CoreAIMods/mod-system.md) §5c).

```lua
-- inside a mod (runs during LoadMod, registers hooks):
hooks_on("wave_started", function(evt, payload)
  local enemy = Instance.new("Part")           -- Rbx API: see RBX_API.md
  enemy.Name = "wave_" .. payload
  enemy.Position = Vector3.new(0, 0, 10)
  enemy.Parent = workspace
end)
hooks_every(2.0, function() ... end)   -- every 2 s; a timer fires at most once per frame
hooks_on("tick", function() ... end)   -- alias for hooks_every(0.05, ...): per-frame-ish callback
store_set("kills", "42")               -- persistent per-mod k/v (strings)
local v = store_get("kills")           -- "" when the key was never set
events_emit("director_ready", "")      -- to other mods and the game
print(mod_id())
```

`hooks_on("tick"/"update"/"frame", fn)` is not a real per-frame event — it is routed to a
`hooks_every(0.05, fn)` timer (20 Hz), since nothing emits those names as events. Prefer
`hooks_every` directly when you want an explicit interval; `hooks_every(0, fn)` runs once every frame (a negative, NaN
or infinite interval is treated as 0).

A `report("spawn...")` call is only a log line — it creates nothing. Where the classic build API is
enabled, `coreai_world_spawn` creates a visible object only for a prefab key/name in the host prefab
registry (check `coreai_world_list_prefabs()` first) or a built-in primitive key (`cube`, `sphere`,
`cylinder`, `capsule`, `plane`, `empty`) while world primitives are allowed. `Instance.new("Part")`
needs no prefab registry at all.

Budgets: every `hooks_on`/`hooks_every` handler call and every resume of the mod's main chunk gets
10 s / 50M instructions (Rbx signal handlers and `task` threads run under the per-resume budget
instead, see [RBX_API.md § Execution budget](RBX_API.md#execution-budget-and-scriptcontext));
<= 64 handlers and <= 16 timers per mod; event queue <= 256 (oldest evicted); 8 consecutive errors
quarantine the mod automatically (kept loaded with dispatch suspended; a reload clears the quarantine),
and so do 2 budget trips in a row, which also suspend the stored package until the mod is loaded or
reloaded by hand.
Storage: `FileLuaModStore` (`persistentDataPath/CoreAI/LuaMods`, <= 256 keys, value <= 64 KB).

Persistence boundary: in the Unity composition (`CoreAiModsInstaller`) mod sources are
auto-persisted to `FileLuaModSourceStore` and active mods are rehydrated on startup (see
[Persistence & Sharing](#persistence--sharing)); `FileLuaModStore` separately persists the per-mod
`store_set` / `store_get` string values. One-shot `execute_lua` rule-slot edits are not mods and are
not persisted that way: a host can keep them with `ILuaScriptVersionStore`, as the LiveMechanics demo
does for its own known slots.

## Stage 4 - Level Primitives and Transactions (opt-in hosts only)

> Everything in this section is part of the classic build API, which the default composition does
> **not** register. It applies only to a host whose own stack keeps
> `LuaCsModStackOptions.RegisterWorldEditBuildBindings = true`.
> On the default composition, build worlds with the [Rbx API](RBX_API.md) instead.

Batches do not hit the `execute_lua` rate limit: one call publishes up to 100 commands:

```lua
coreai_world_spawn_batch({
  {prefab="wall", name="w1", x=0, y=0, z=0},
  {prefab="wall", name="w2", x=2, y=0, z=0},
})
coreai_world_grid("floor_tile", "cell", 0, 0, 9, 9, 1, 0)  -- 10x10 max (<= 100 cells), names cell_ix_iz
coreai_world_spawn({
  prefab="turret",
  name="turret_1",
  x=0,
  y=0,
  z=4,
  ry=90,
  scaleX=2,
  scaleY=1,
  scaleZ=3,
  parent="tower"
})
coreai_world_change("turret_1", { x=2, ry=180, scale=1.5, parent="none" })
coreai_world_set_color("boss", "#ff3300")

coreai_world_begin()      -- buffer instead of publishing
coreai_world_grid("trap", "t", 0, 0, 4, 4, 1, 0)
coreai_world_rollback()   -- changed our mind: nothing published
coreai_world_begin()
coreai_world_spawn({ prefab="chest", name="reward", x=5, y=0, z=5 })
coreai_world_commit()     -- publish everything together
```

`coreai_world_spawn` requires `prefab` and `name`. Position, rotation (`rx/ry/rz`), scale, per-axis
scale (`scaleX/scaleY/scaleZ`), and `parent` are optional. `scale` is a uniform fallback; per-axis
scale is preferred when meters matter. `coreai_world_change(name, {...})` applies only the supplied
fields, so omitted axes and fields stay unchanged.

One transaction per bindings instance; buffer overflow (256) triggers an automatic rollback with an error.
There is no undo for already applied commands.

## Stage 5 - Events

The bus lives inside `LuaCsModRuntime`: `events_emit` is delivered to all other mods (on the next `Tick`)
and to the game's listeners; the game sends events to mods through `EmitEvent(caller, name, payload)`.
Game-side subscription is `AddModEventEmittedListener(caller, listener)` /
`RemoveModEventEmittedListener(caller, listener)` on the DI singleton `ILuaModRuntime`; both need an
unrestricted host actor (a MessagePipe adapter can be written in one line if needed).

## Cross-mod Exports

Besides events (fire-and-forget, broadcast), a mod can publish variables and functions for other
mods to read or call directly by id:

| Function                        | Effect                                                                                |
|---------------------------------|---------------------------------------------------------------------------------------|
| `mods_export(name, valueOrFn)`  | Publishes a value or function under `name` for other mods (<= 64 exports per mod)     |
| `mods_get(modId, name)`         | Reads another mod's exported value (throws if `name` is a function - use `mods_call`) |
| `mods_call(modId, fnName, ...)` | Calls another mod's exported function and returns its result                          |
| `mods_list_exports(modId)`      | Lists the export names a mod currently publishes                                      |

Values cross by copy, not by reference: `nil`/boolean/number/string/plain tables only, tables nest
at most 4 levels, and `mods_call` chains are capped at depth 8 — a mod can never mutate another
mod's live state through an export, and cross-mod call cycles fail with a clear error instead of a
stack overflow. Exports are dropped on `ReloadMod`/`UnloadMod`; a reloaded mod must call
`mods_export` again.

```lua
--[[@coreai
id: economy
description: Owns the gold total and exports a reader plus an add function.
]]
local gold = tonumber(store_get("gold")) or 0
mods_export("gold", function() return gold end)
mods_export("add_gold", function(amount)
  gold = gold + amount
  store_set("gold", tostring(gold))
  return gold
end)
```

```lua
--[[@coreai
id: shop
description: Reads and spends gold from the economy mod.
]]
hooks_on("item_bought", function(evt, price)
  local current = mods_call("economy", "gold")
  if current >= tonumber(price) then
    mods_call("economy", "add_gold", -tonumber(price))
    report("shop: purchase ok, gold now " .. mods_call("economy", "gold"))
  else
    report("shop: not enough gold")
  end
end)
```

Use `events_emit`/`hooks_on` when a mod just needs to announce something happened; use
`mods_export`/`mods_call` when a mod needs to read or drive another mod's state directly.

## Input (Gameplay tier)

Mods and scripts with the `Gameplay` capability can read the keyboard and mouse, so game logic (piece steering, click
handling, movement) can live entirely in Lua (`LuaCsInputRuntimeBindings`, read-only over `UnityEngine.Input`):

| Function                                        | Returns                                                 |
|-------------------------------------------------|---------------------------------------------------------|
| `input_key(name)`                               | `true` while the key is held                            |
| `input_key_down(name)` / `input_key_up(name)`   | `true` only on the press/release frame                  |
| `input_mouse_button(i)` / `input_mouse_down(i)` | mouse button held / pressed (0 left, 1 right, 2 middle) |
| `input_mouse_x()` / `input_mouse_y()`           | cursor position in screen pixels (origin bottom-left)   |
| `input_axis(name)`                              | `Input.GetAxis` value; `0` when the axis is undefined   |

Key names are `KeyCode` spellings, case-insensitive (`'a'`, `'space'`, `'return'`, `'leftarrow'`),
plus aliases `'left'/'right'/'up'/'down'` (arrows) and `'0'..'9'` (top-row digits). Frame-edge
checks are true for a single frame — a mod timer slower than the frame rate (including the 20 Hz
`hooks_on('tick')` alias) can miss them, so poll held state from `hooks_every` timers (20 Hz is plenty)
and read `input_key_down` only from a per-frame handler: `hooks_every(0, fn)` (a timer fires at most
once per frame) or a `RunService.Heartbeat` connection. `UserInputService.InputBegan` from the
[Rbx API](RBX_API.md) delivers key presses as events instead:

```lua
hooks_every(0.05, function()
  if input_key('a') then move(-1) end
  if input_key('d') then move(1) end
end)
```

## Persistence & Sharing

The Unity composition (`CoreAiModsInstaller`) already wires a file-backed source store, seeds the
bundled mods and rehydrates the active ones on startup. A bare `LuaCsModRuntime` constructed without
`sourceStore` keeps loaded mods only in memory; a custom host makes them durable and shareable by
wiring an `ILuaModSourceStore` into `LuaCsModRuntime` (constructor parameter `sourceStore`;
`autoPersistMods` defaults to `true`). The source store keeps a mod's **source plus its `LuaModManifest`** (`id`,
`name`,
`description`, `version`, `author`, `capabilities`, `active`, `entry`). This is separate from
`ILuaModStore` / `FileLuaModStore`, which persists per-mod `store_set`/`store_get` values, not the mod
itself.

A file-backed implementation (`FileLuaModSourceStore`) lays each package out under
`persistentDataPath/CoreAI/Mods/<id>/` as `manifest.json` + `main.lua`. When no store is wired the
runtime uses `NullLuaModSourceStore` (in-memory only).

```csharp
// Custom host: auto-save on load/reload, mark dormant on unload, auto-load active mods on startup.
LuaCsModRuntime modRuntime = new(gameplayBindings, store, log, sourceStore: fileSourceStore);
int restored = modRuntime.RehydrateFromStore(host, LuaCapabilities.All); // active mods reload
modRuntime.ForgetMod(host, "greeter");                                   // delete the stored package
```

- **Auto-persist.** Every successful `LoadMod` / `ReloadMod` saves the source + manifest; `UnloadMod`
  flips the stored manifest to `Active = false` (dormant, not deleted). All store calls are
  best-effort — a store failure is logged and never aborts the load.
- **Rehydrate.** `RehydrateFromStore(caller, hostGrant, allowFull = false)` re-loads every stored
  package whose manifest is `Active`, masking each mod's requested capabilities to `hostGrant` and
  stripping `Full` unless `allowFull` is set. Returns the count of mods reloaded. The caller must be an
  unrestricted host actor.
- **Export / import.** `ExportMod(caller, id)` returns a self-contained bundle
  `{"manifest":{...},"source":"..."}` (or `null` for an unknown id).
  `ImportMod(caller, bundleJson, hostGrant, allowFull = false)` loads it on another host with the same
  capability masking. `ForgetMod(caller, id)` permanently removes the stored package.
- **Security.** Persisted, rehydrated, imported, and copied mods are **never** granted `Full` unless the
  host explicitly opts in. A shared mod can only ever request capabilities; the host grant decides.

### Mod versioning (revision history + rollback)

Pass an `ILuaScriptVersionStore` into `LuaCsModRuntime` (constructor parameter `versionStore`; the Unity
installer wires the host's existing store automatically) to record a **revision per edit**, keyed by
`mod:<id>` so a mod's history shares the version store with one-shot `execute_lua` scripts without
colliding with a game-defined script slot. Each successful `LoadMod` / `ReloadMod` calls
`SeedOriginal` (establishing revision `0`) then `RecordSuccessfulExecution`, which appends a new revision **only when
the source actually changed** — a no-op reload does not grow the history. The persisted and
exported `LuaModManifest.Version` is the header's `version:` value (`0.0.0` when the header has no
`version:` line); only a header with an empty `version:` line gets the revision count instead (`"1"` for a
freshly seeded mod, `"3"` after three distinct edits). When no version store is wired the runtime uses
`NullLuaScriptVersionStore` (no history).

```csharp
LuaCsModRuntime modRuntime = new(gameplayBindings, store, log,
    sourceStore: fileSourceStore, versionStore: scriptVersions);
IReadOnlyList<LuaScriptRevision> history = modRuntime.ListModVersions(host, "greeter"); // 0 = original
modRuntime.TryRevertMod(host, "greeter", 0, out string restored);                        // roll back
```

`TryRevertMod(caller, id, revisionIndex, out restored)` rolls a loaded mod back by **reloading** it from the
chosen revision's source (a non-destructive revert: the reload appends the restored source as the new
current revision and re-persists). If the restored source fails to reload, the live mod is left
untouched, exactly like `ReloadMod`.

### Runtime handler-error feedback

Load/reload errors propagate synchronously to whoever triggered them, but a hook or timer that throws **later**, during
`Tick`, only notifies the `AddModHandlerErroredListener` listeners (and counts toward
the quarantine threshold — the mod stays loaded with dispatch suspended until a reload). The
runtime also buffers these Tick-time failures in a bounded ring (`MaxRetainedHandlerErrors`), readable
via `GetRecentHandlerErrors(caller, modId = null)` and clearable via
`ClearRecentHandlerErrors(caller, modId = null)` (host actor only), so
the agent can learn of them on a later turn through `manage_mods diagnostics` and repair the mod.

The `manage_mods` tool exposes the same flow to the agent: `export`, `import`, `forget`, `versions`,
`revert`, and `diagnostics` in addition to `load`, `reload`, `unload`, `list`, `get_source` (paged by
`from_line`) and `edit` (replace an exact piece of the source, then reload). See
[FIRST_MOD.md](FIRST_MOD.md) for a worked walkthrough.

## LLM Tools (Agent Role)

| Tool           | Purpose                                                                                                                                                                                                                                                      |
|----------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `execute_lua`  | One-shot Lua in the sandbox (same bindings and limits as the envelope pipeline)                                                                                                                                                                              |
| `manage_mods`  | `list`, `get_source` (pages of whole lines: `from_line`, `line_count`), `edit` (`old_text` -> `new_text`, `replace_all`, then a reload), `load`, `reload`, `unload`, `export`, `import`, `forget`, `versions`, `revert`, `diagnostics` for `LuaCsModRuntime` |
| `get_mod_logs` | Read-only: a mod's captured `print`/`warn`/error log, filterable by `mod_id`, `level`, `since_sequence`                                                                                                                                                      |

`manage_mods` does not let the model expand the capability tier; the host sets the tier when registering the tool.
When Full access is enabled on the host (**Enable Full Lua Access** on `CoreAiModsLifetimeScope`), mods loaded through
the
built-in Agent `manage_mods` tool and `execute_lua` chunks receive the same Full grant; otherwise they get
`LuaCapabilities.All` without Full.
`execute_lua` refuses empty or whitespace-only `code` with `Lua code is required`; nothing runs and no autosave is
taken.
Read-only introspection: `LuaModsLlmTool(..., allowModManagement: false)`.

## Full Mode (`unity_*`)

Opt-in through **Enable Full Lua Access** (`enableFullLuaAccess`) on `CoreAiModsLifetimeScope`. With that
grant, `execute_lua`, `manage_mods` and rehydrated mods run at `Full`, and a C# `LoadMod(..., caps | Full)`
receives it; without the grant, requesting `Full` yields only error stubs. Non-public members additionally
need **Enable Full Lua Private Access**.
Policy is **allow-all by default**; hosts can assign an `IFullLuaAccessBlacklistPolicy` (the scope's **Blacklist
Policy** field) to deny component types or specific members.

```lua
-- One-shot diagnostic: inspect first, then decide what mod/edit to make.
local matches = unity_find_by_component("Light", 10)
if #matches == 0 then return '{"found":false}' end
local sun = unity_describe_object(matches[1].id)
return '{"found":true,"name":"' .. sun.name .. '","path":"' .. sun.path .. '"}'
```

Scene discovery and hierarchy:

```lua
local all = unity_list_objects(100)                  -- {id,name,path,tag,layer,active,...}
local enemies = unity_find_all("Enemy", 50)          -- name/path contains, case-insensitive
local players = unity_find_by_tag("Player", 10)
local movers = unity_find_by_component("Mover", 20)
local desc = unity_describe_object(enemies[1].id)    -- transform, components, parent/children count
local children = unity_get_children(desc.id)
```

Transform and hierarchy edits:

```lua
local id = unity_find("MovingPlatform")
local t = unity_get_transform(id)
unity_set_position(id, t.position.x + 2, t.position.y, t.position.z)
unity_set_rotation_euler(unity_find("Directional Light"), 45, 90, 0)
unity_set_scale(id, 2, 1, 2)
unity_parent(id, unity_find("LevelRoot"), true)
```

Spawn, delete, hierarchy, colour, and common transform control are intentionally available without
Full through `WorldEdit`: use the [Rbx API](RBX_API.md) — `Instance.new('Part')`, property
assignment, `instance:Destroy()` — or, on a host that opts into the classic build bindings,
`coreai_world_spawn` / `coreai_world_change` / `coreai_world_set_color` / `coreai_world_destroy`
when object names and prefab keys are known. Full remains for diagnostics and reflection-only cases.

> **Persistence:** every object spawned via `world_command` (or the classic build bindings, on hosts
> that opt into them) is auto-saved to disk and
> re-created on the next session entry — including transform, parent, active state, and any colour set via
> `coreai_world_set_color`. Prefabs keep their original material when no explicit colour was set. The Hub
> **World** tab exposes reset / save-now controls. Full format and behaviour:
> [WORLD_COMMANDS.md](../../CoreAiUnity/Docs/WORLD_COMMANDS.md) §7 (World State Persistence).

Demo: `Assets/CoreAI.Demos/FullAccess/`. For production, targeted bindings are preferable (see
LUA_NATIVE_APIS.md).

## Host Configuration (Unity)

The Lua grant lives on `CoreAiModsLifetimeScope` (the child scope that installs the mod runtime):

| Field                        | Effect                                                                                                                                                        |
|------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `enableFullLuaAccess`        | Adds `Full` to the host grant used by `execute_lua`, `manage_mods` and rehydrated mods (read it back through `FullLuaAccessEnabled`)                          |
| `enableFullLuaPrivateAccess` | Lets Full-tier reflection access non-public members (`FullLuaPrivateAccessEnabled`)                                                                           |
| `allowedLuaScenes`           | Whitelist scene names for `coreai_world_load_scene` (empty = any scene from Build Settings; only relevant on hosts that opt into the classic build bindings)  |
| `blacklistPolicy`            | Optional `IFullLuaAccessBlacklistPolicy` asset that denies Full-tier types/members                                                                            |
| `robloxWorldHost`            | Optional scene `RbxWorldHost`: Rbx API parts materialize as GameObjects under it (empty = headless in-memory world)                                           |
| `characterMotorProvider`     | Optional `RbxCharacterMotorProviderBehaviour` (an `IRbxCharacterMotorProvider`) that drives `Humanoid` characters with the game's own controller              |
| `networkBridgeProvider`      | Optional `RbxNetworkBridgeProviderBehaviour` (for example the CoreAI Mirror package's `CoreAiMirrorNetworkBridgeProvider`); empty = offline in-process bridge |
| `coroutineResumeBudget`      | Per-resume instruction and wall-clock budget (see [LUA_SANDBOX_SECURITY.md](LUA_SANDBOX_SECURITY.md))                                                         |
| `storeId`                    | Isolates this scope's persisted mods in a `Stores/<storeId>/` subfolder                                                                                       |

The optional `CoreAiLuaWorldModule` child of `CoreAILifetimeScope` (legacy flat fields serialized on
`CoreAILifetimeScope` migrate into it) configures the native `world_command` executor, not the Lua
grant:

| Field                                          | Effect                                                                                                                                                                                                                                                                                                                                                                |
|------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `worldPrefabRegistry`                          | Prefab whitelist for `world_command` spawns; the Lua `coreai_world_list_prefabs` query reads the same registry                                                                                                                                                                                                                                                        |
| `allowedScenes`                                | Scene whitelist the world-command executor enforces for every `load_scene` command, the native `world_command` tool included (empty = any scene from Build Settings)                                                                                                                                                                                                  |
| `enableFullAccess` / `enableFullPrivateAccess` | Legacy values, hidden in the Inspector and without effect: they never granted `Full`. They stay serialized so old scenes load unchanged; the `FullAccessEnabled` / `FullPrivateAccessEnabled` accessors and `CoreAILifetimeScope.FullLuaAccessEnabled` are `[Obsolete]` — read `CoreAiModsLifetimeScope.FullLuaAccessEnabled` / `FullLuaPrivateAccessEnabled` instead |

## Extending the Game API

### Custom Lua Functions

The gameplay bindings are assembled inside `LuaCsModRuntimeFactory`. A host that builds its own stack
registers extra bindings through `LuaCsModStackOptions.AdditionalGameplayBindings`
(`Action<LuaCsApiRegistry, LuaCapabilities>`, invoked for each script's registry with the capability
set that script was loaded with — gate on it yourself); the Unity
`CoreAiModsLifetimeScope` does not expose that option yet. The binding pattern itself — typed
delegates on a `LuaCsApiRegistry` — is documented in
[LUA_NATIVE_APIS.md § Registering a Native API](LUA_NATIVE_APIS.md); examples:
[LUA_BEST_PRACTICES.md § Custom Functions](LUA_BEST_PRACTICES.md).

### Custom World Commands (Without Editing CoreAI)

`CoreAiWorldCommandExecutor.RegisterCustomHandler(ICoreAiCustomWorldCommandHandler)`: the action goes
into the same pipeline as LLM/Lua world commands. The method lives on the concrete executor, which the
default composition registers only as `ICoreAiWorldCommandExecutor` (wrapped in
`AuditedWorldCommandExecutor`); see LUA_BEST_PRACTICES.md for what that means for registration.

## Related Documents

- [LUA_BEST_PRACTICES.md](LUA_BEST_PRACTICES.md) - how to do it / how **not** to do it
- [LUA_SANDBOX_SECURITY.md](LUA_SANDBOX_SECURITY.md) - security and checklists
- [LUA_NATIVE_APIS.md](LUA_NATIVE_APIS.md) - native Lua-CSharp APIs
- [LUA_ACCESS_MODES.md](LUA_ACCESS_MODES.md) - access modes
- Demo: `Assets/CoreAI.Demos/README.md`
