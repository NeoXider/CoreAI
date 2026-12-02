# Your First Lua Mod in 5 Minutes

This is a hands-on quickstart for writing, loading, persisting, and sharing a Lua mod in CoreAI.
To create world objects — parts, folders, cameras, clicks — read [RBX_API.md](RBX_API.md): that
Roblox-style surface is what a mod builds with. For the mod runtime itself (every binding, the
capability tiers, transactions, Full mode) read [LUA_GAME_API.md](LUA_GAME_API.md). For the security
model read [LUA_SANDBOX_SECURITY.md](LUA_SANDBOX_SECURITY.md).

> Lua is an optional module and is off by default. It ships in the `com.neoxider.coreaimods`
> package and runs only in a scene that composes `CoreAiModsLifetimeScope`; the `COREAI_LUA`
> scripting define (absent by default) compiles in the Lua demo scenes and the Lua test fixtures. See
> [LUA_SANDBOX_SECURITY.md § Optional Module](LUA_SANDBOX_SECURITY.md#optional-module-coreai_lua).

## What a mod is

A **mod** is a long-lived Lua script with a stable id. Unlike a one-shot `execute_lua` snippet, a mod
stays loaded: it registers event hooks and timers once (when it loads) and then reacts to game events
for as long as it is active. CoreAI runs every loaded mod inside the same sandbox as the rest of Lua,
so a mod can only call the functions its **capability tier** grants it — nothing more.

A mod has two halves:

- its **source** (the Lua code), and
- a small **manifest** (`id`, `name`, `description`, `version`, `author`, `category`, `tags`,
  `capabilities`, `active`, `entry`) that travels with the source so the mod can be persisted and
  shared. `name`, `version`, `description`, `author`, `category` and `tags` are read from the
  `--[[@coreai ... ]]` header at the top of the source; `capabilities` records the tier the host
  actually granted.

## A minimal mod (copy-paste)

```lua
--[[@coreai
id: greeter
name: Greeter
description: Logs a line when a wave starts and counts how many it has seen.
]]
hooks_on("wave_started", function(evt, payload)
  local seen = (tonumber(store_get("waves")) or 0) + 1
  store_set("waves", tostring(seen))
  print("greeter: wave " .. payload .. " started (wave #" .. seen .. ")")
end)

hooks_every(5.0, function()
  print("greeter: still running, " .. (tonumber(store_get("waves")) or 0) .. " waves so far")
end)
```

`store_get` returns `""` (not `nil`) for a key that was never set, so convert with `tonumber(...) or 0`.

That mod calls no capability-gated game bindings at all: `print` (routed to the mod's log/report
pipeline), `hooks_on`, `hooks_every`, and `store_*` are part of the mod-runtime surface and are
available to **every** loaded mod regardless of capability tier (even a mod loaded with no
capabilities at all) — see the table below.

`hooks_on("tick", fn)` is a convenience alias for `hooks_every(0.05, fn)` (a per-frame-ish callback at
20 Hz) — useful for reading `input_*` state (`Gameplay` tier) every tick instead of writing your own
timer. When a mod needs to react to another mod rather than poll it, `events_emit`/`hooks_on` and
`mods_export`/`mods_call` cover two different needs: events are fire-and-forget broadcasts, exports
let a mod read or call another mod's state directly by id — see
[LUA_GAME_API.md § Cross-mod Exports](LUA_GAME_API.md#cross-mod-exports).

## Capability tiers (short version)

Each mod is loaded at a capability tier; if a tier is not granted, those functions are absent from
the mod's globals. The `unity_*` names of the `Full` tier are the exception: without `Full` each one
is a stub that raises an error naming the missing grant.

| Tier            | What it unlocks                                                                                                                                                                                                                                                                                                                                                                                                    |
|-----------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Read`          | the [Rbx API](RBX_API.md) globals (`game`, `workspace`, `Instance`, datatypes, `task`), world queries (`coreai_world_exists/pos/find/list_prefabs/raycast`), version stores (`coreai_lua_*`/`coreai_data_*`)                                                                                                                                                                                                       |
| `Gameplay`      | `time_*` (time scale, etc.), `input_*` (keyboard/mouse, read-only)                                                                                                                                                                                                                                                                                                                                                 |
| `WorldEdit`     | `Instance.new` and every other Rbx API mutation — how a mod creates world objects. The classic `coreai_world_spawn`/`coreai_world_change`/`coreai_world_destroy` build functions are **disabled in the default composition** (each name is a stub that errors and points at the Rbx API); only a host that composes its own stack with `LuaCsModStackOptions.RegisterWorldEditBuildBindings = true` registers them |
| `LogicOverride` | `logic_define/reset/list`                                                                                                                                                                                                                                                                                                                                                                                          |
| `Full`          | reflection (`unity_*`) — **opt-in, off by default**                                                                                                                                                                                                                                                                                                                                                                |
| `Ui`            | screens from UXML and USS text (`game:GetService("UxmlService")`) and the Roblox GUI classes (`ScreenGui`, `Frame`, `TextLabel`, ...); part of `All`                                                                                                                                                                                                                                                               |
| `Ai`            | `AIService` agents and `TextGenerator`, only when the host game turns AI from Lua on ([NPC_AGENTS.md](NPC_AGENTS.md)); **not part of `All`**                                                                                                                                                                                                                                                                       |

`LuaCapabilities.All` is every tier **except** `Full` and `Ai`. Full is granted only when the host explicitly
enables it (see the security note at the end).

The mod APIs — `hooks_on`/`hooks_every`, `store_set`/`store_get`, `print`/`report`, `events_emit`,
`mods_export`/`mods_get`/`mods_call`/`mods_list_exports`, `mod_id` — aren't in this table:
they belong to the mod runtime itself, not to a capability-gated game binding group, so any loaded
mod has them regardless of tier.

## Three ways to load a mod

### (a) Via the agent — `manage_mods load`

Ask the Agent in chat to create a mod, or call the tool directly. The `manage_mods` tool
accepts these actions: `list`, `get_source`, `edit`, `load`, `reload`, `unload`, `export`, `import`, `forget`,
`versions`, `revert`, `diagnostics`. To change a mod that already runs, the agent reads it with `get_source`
(in pages of whole lines: `from_line`, and the `next_from_line` each page names) and changes it with `edit`
(`old_text` copied exactly from the source, `new_text`), which reloads it; `reload` with the whole source
replaces a mod outright. See [mod-system.md](../../../Docs/CoreAIMods/mod-system.md) §4.1.

```json
{ "action": "load", "mod_id": "greeter", "code": "--[[@coreai\nid: greeter\n]]\nhooks_on(\"wave_started\", function(evt, payload) print(payload) end)" }
```

A mod loaded this way is **auto-persisted**: its source and manifest are written to the source store,
so it **survives a restart** (see "How persistence works"). The agent can never raise the capability
tier — the host fixes the tier when it registers the tool.

### (b) In C# — `ILuaModRuntime.LoadMod`

Every management call takes the calling actor (`ActorContext`) as its first argument. Resolve the
runtime and the actor from the `CoreAiModsLifetimeScope` container, the way
`Assets/CoreAI.Demos/LuaMods/Scripts/LuaModsDemoController.cs` does:

```csharp
// using CoreAI.Ai; using CoreAI.Authority; using VContainer;
ILuaModRuntime modRuntime = modsContainer.Resolve<ILuaModRuntime>();
ActorContext host = modsContainer.Resolve<IActorIdentityProvider>()
    .GetActorContext(BuiltInAgentRoleIds.Agent);

modRuntime.LoadMod(
    host,
    "greeter",
    luaSource,
    LuaCapabilities.Read | LuaCapabilities.LogicOverride);
// Drive game -> mod events:
modRuntime.EmitEvent(host, "wave_started", "3");
// Observe mod -> game events (unsubscribe with RemoveModEventEmittedListener):
modRuntime.AddModEventEmittedListener(host, OnModEvent);

void OnModEvent(string modId, string eventName, string payload) { /* ... */ }
```

`EmitEvent` and the listener methods require an unrestricted host actor; the default Unity
composition issues one for the local player. `LoadMod` auto-persists by default (its
`persistToStore` parameter defaults to `true`). Pass a restricted capability set; a mod can never
widen the host tier.

### (c) Assign a `.lua` TextAsset to a demo controller

`.lua` files are first-class `TextAsset`s in CoreAI — the `LuaScriptedImporter` imports any `*.lua`
asset (and `LuauScriptedImporter` any `*.luau` asset), so you can author a mod with a real extension (editor
recognition, drag-and-drop) without renaming it to `.lua.txt`. `myLuaAsset.text` returns the
source.

Author `greeter.lua` under `Assets/`, then drag it onto a demo controller's `TextAsset` field; the
controller passes `asset.text` to `LoadMod` (the LuaMods demo does it from its **Load mod** button).

## How persistence works

When a host wires a **source store** (`ILuaModSourceStore`), every successful `LoadMod` / `ReloadMod`
auto-saves the mod's source plus its manifest, and `UnloadMod` marks the stored package dormant (`Active = false`)
without deleting the source. A file-backed store (`FileLuaModSourceStore`) lays the
package out as:

```
<persistentDataPath>/CoreAI/Mods/<id>/
    manifest.json   -- id, name, description, version, author, category, tags, capabilities, active, entry, ...
    main.lua        -- the mod source (entry-point file)
```

The default Unity composition (`CoreAiModsLifetimeScope` → `CoreAiModsInstaller`) wires a
`FileLuaModSourceStore` (under a `Stores/<storeId>/` subfolder when the scope sets a **Store Id**) and, on
startup, first seeds the bundled mods and then rehydrates the store for you: every stored package whose
manifest is `Active` is re-loaded automatically, with its requested capabilities masked down to the
host grant (and stripped of `Full` unless the host explicitly allows it). So a mod you loaded once via
chat is back the next time you press Play — no manual reload, and a host must not add its own
autoload on top. A host that builds its own `LuaCsModRuntime` calls
`RehydrateFromStore(host, hostGrant, allowFull)` itself; it requires an unrestricted host actor.

A bare `LuaCsModRuntime` constructed without a `sourceStore` falls back to `NullLuaModSourceStore`:
everything still works, but mods live only in memory. `RehydrateFromStore` then returns `0`.

Note: this is separate from per-mod **`store_set`/`store_get`** key/value data, which is persisted by
`FileLuaModStore` (`persistentDataPath/CoreAI/LuaMods`). The source store persists the *mod itself*;
the mod store persists the *mod's runtime variables*.

## Sharing a mod between players

Two ways:

1. **Export / import a bundle.** `manage_mods export` (or `ILuaModRuntime.ExportMod(host, id)`)
   returns a single JSON bundle of the shape `{"manifest":{...},"source":"..."}`. Send that string to
   another player; they run `manage_mods import` with it (or
   `ILuaModRuntime.ImportMod(host, bundleJson, hostGrant)`) and the mod loads on their machine. Use
   `manage_mods forget` (`ILuaModRuntime.ForgetMod(host, id)`) to permanently delete a stored package.

   ```json
   { "action": "export", "mod_id": "greeter" }
   ```
   ```json
   { "action": "import", "bundle": "{\"manifest\":{\"id\":\"greeter\",...},\"source\":\"...\"}" }
   ```

2. **Copy the mod folder.** Because the file-backed store is just
   `persistentDataPath/CoreAI/Mods/<id>/{manifest.json,main.lua}`, you can copy that folder to another
   player's matching path; it rehydrates on their next start.

On import or rehydrate the requested capabilities are always intersected with the host grant, so a
shared mod can never auto-acquire a tier the receiving host does not allow.

## A Full-mode mod (and why Full is off by default)

Most mods never need `Full`. When you genuinely need reflection (`unity_*`) — for diagnostics or to
reach a component CoreAI does not expose through `coreai_world_*` — a Full mod looks like this:

```lua
--[[@coreai
id: light_dimmer
name: Light Dimmer
description: Halves the directional light intensity once on load (Full mode).
]]
local id = unity_find("Directional Light")
if id ~= 0 then -- unity_find returns 0 on a miss, and 0 is truthy in Lua
  local intensity = unity_get_member(id, "Light", "intensity")
  unity_set_member(id, "Light", "intensity", intensity * 0.5)
  print("light_dimmer: dimmed the sun")
end
```

**Security note — Full is OFF by default for persisted and shared mods.** A persisted, rehydrated,
imported, or copied mod can never silently escalate to `Full`: on rehydrate and import the requested
capabilities are masked to the host grant and then stripped of `Full` unless the host explicitly
passes `allowFull: true` (the Unity composition does so on startup rehydrate only when Full is
enabled on the host; `manage_mods import` never does). Full reflection is only granted when the host turns on **Enable
Full Lua
Access** on `CoreAiModsLifetimeScope`; a `LoadMod(..., caps | LuaCapabilities.Full)` call receives
`Full` only on such a host, because the requested tier is always intersected with the host grant.
This keeps a shared bundle from arriving with reflection powers the receiving game never intended to
grant.

## Next steps

- [LUA_GAME_API.md](LUA_GAME_API.md) — full binding reference, transactions, events, Full mode.
- [LUA_BEST_PRACTICES.md](LUA_BEST_PRACTICES.md) — do's and don'ts.
- [LUA_ACCESS_MODES.md](LUA_ACCESS_MODES.md) — capability tiers in depth.
- [LUA_SANDBOX_SECURITY.md](LUA_SANDBOX_SECURITY.md) — the sandbox boundary and host checklist.
