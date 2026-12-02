# World Commands - controlling the world from Lua and LLM tools

**Goal:** let the Agent role, the example Creator role, and custom agents safely change the Unity world at runtime: spawn
objects, apply partial changes, enable/disable objects, switch scenes, play animations/audio, and inspect object names.

Lua and LLM tools do not touch Unity directly. They publish a typed world command; the Unity layer executes it on the
main thread through `ICoreAiWorldCommandExecutor`.

## Scene composition

`CoreAILifetimeScope` owns the CoreAI container. Lua and world-command settings live in the optional
child `CoreAiLuaWorldModule` component:

1. Select the `CoreAILifetimeScope` object.
2. Click **Add Lua / World Commands Module** in its Inspector.
3. Configure the prefab registry and allowed scenes on the child. (The Full Lua tier and private-member access are
   granted only by `CoreAiModsLifetimeScope` in `com.neoxider.coreaimods`; the legacy flags on this module are hidden
   and have no effect.)

The root automatically discovers a child module at runtime, so the serialized reference may be left
empty. The explicit reference wins when more than one hierarchy is being authored. Existing scenes that
still contain the former flat root fields continue to load through `FormerlySerializedAs`; the Inspector
button copies those values to the child module and clears the legacy storage. This path works in a built
player and does not depend on `AssetDatabase` or editor-only migration code.

Omitting the child module keeps the legacy-safe defaults: an empty prefab registry and an unrestricted
Build Settings scene list. Compile-time `COREAI_LUA` is required to
enable Lua itself in a build.

## 1. Data flow

1. LLM or Lua emits a world command.
2. Lua calls publish `ApplyAiGameCommand` with `CommandTypeId = WorldCommand`.
3. Direct MEAI calls through `WorldLlmTool` switch to the Unity main thread.
4. `ICoreAiWorldCommandExecutor.TryExecute(...)` applies the command.

This keeps Unity calls main-thread safe, logged, and routed through the same command executor.

## 2. Public LLM `world_command` actions

Current public actions:

| Action                                                  | Purpose                                                                            |
|---------------------------------------------------------|------------------------------------------------------------------------------------|
| `spawn`                                                 | Create a registered prefab or built-in primitive.                                  |
| `spawn_batch`                                           | Spawn several prefabs/primitives in one call.                                      |
| `list_prefabs`                                          | List the registered prefab keys available to `spawn`.                              |
| `change`                                                | Apply optional position, rotation, scale, or parent changes to an existing object. |
| `set_color`                                             | Set renderer colour from an HTML colour string.                                    |
| `destroy`                                               | Remove an object by name.                                                          |
| `load_scene` / `reload_scene`                           | Load or reload scenes.                                                             |
| `set_active`                                            | Enable (show) an object. The public LLM action always activates.                   |
| `play_animation` / `stop_animation` / `list_animations` | Control or inspect animations.                                                     |
| `play_sound` / `set_volume`                             | Control AudioSource playback and volume.                                           |
| `show_text` / `hide_panel`                              | Show or hide simple UI text/panels.                                                |
| `apply_force` / `set_velocity`                          | Apply Rigidbody force or velocity.                                                 |
| `list_objects`                                          | List known scene objects, optionally filtered by name.                             |

Removed from the public API and docs: `move`, `rotate`, `set_scale`, `parent`, `set_transform`, `update_score`, and
`spawn_particles`.

### `spawn`

Required: `prefabKey`, `targetName`.

Optional: `x/y/z`, `fx/fy/fz`, `scale`, `scaleX/scaleY/scaleZ`, `stringValue` for parent,
`worldPositionStays` (default `false`).

```json
{
  "name": "world_command",
  "arguments": {
    "action": "spawn",
    "prefabKey": "cube",
    "targetName": "GateWall",
    "x": 0,
    "y": 1,
    "z": 0,
    "fy": 90,
    "scaleX": 8,
    "scaleY": 2,
    "scaleZ": 0.5,
    "stringValue": "CastleRoot",
    "worldPositionStays": false
  }
}
```

`scale` is a uniform fallback. Use `scaleX/scaleY/scaleZ` when the requested object dimensions matter in meters.

When `stringValue` names a parent, transform coordinates are local to that parent by default. Set
`worldPositionStays: true` to preserve a world-space transform while attaching. With no parent, local and
world coordinates are identical. The parent must exist before the child is spawned.

For a compound object, create one named `empty` root and parent its pieces under it. For example,
`well_root` should own the base, posts, crossbar and roof; `market_stall_root` should own its table, posts,
awning and props. Prefer meaningful groups over leaving every spawned piece at the scene root.

### `change`

Required: `targetName`.

Optional: any subset of `x/y/z`, `fx/fy/fz`, `scale`, `scaleX/scaleY/scaleZ`, `stringValue` for parent,
and `worldPositionStays`. Only supplied fields are changed. When a new parent is supplied, coordinates are
local by default; use `worldPositionStays: true` to preserve world space.

```json
{
  "name": "world_command",
  "arguments": {
    "action": "change",
    "targetName": "GateWall",
    "x": 2,
    "fy": 180,
    "scaleY": 3,
    "stringValue": "none"
  }
}
```

Use `stringValue: "none"` to detach from the current parent.

### `set_color`

```json
{
  "name": "world_command",
  "arguments": {
    "action": "set_color",
    "targetName": "GateWall",
    "stringValue": "#ff3300"
  }
}
```

### `spawn_batch`

Required: `itemsJson`, a JSON array string of 1 to 100 items. Each item may carry `prefabKey`, `name`,
`x/y/z`, `rx/ry/rz`, `scale` or `scaleX/scaleY/scaleZ`, `parent`, `worldPositionStays` and `color`. A field
an item omits falls back to the call's own `prefabKey`, `fx/fy/fz`, `scale*`, `stringValue` (parent) and
`worldPositionStays`. An item without `name` is named `<targetName>_<n>` (or `<prefabKey>_<n>` without a
`targetName`).

```json
{
  "name": "world_command",
  "arguments": {
    "action": "spawn_batch",
    "prefabKey": "cube",
    "targetName": "post",
    "stringValue": "FenceRoot",
    "itemsJson": "[{\"x\":0,\"z\":0,\"scaleY\":2},{\"x\":2,\"z\":0,\"scaleY\":2},{\"x\":4,\"z\":0,\"scaleY\":2,\"color\":\"#8b5a2b\"}]"
  }
}
```

Result: `{"Success":true,"Message":"{\"ok\":true,\"spawned\":3,\"failed\":0,\"names\":[...]}","Action":"spawn_batch"}`.
An item that fails does not undo the items spawned before it.

Every `world_command` call returns `{"Success": bool, "Message": string, "Action": string}`; `list_prefabs`
puts `{"prefabs":[...],"primitives":[...]}` into `Message`.

## 3. Lua WorldEdit build API

The default Agent composition (`RegisterCoreAiMods` in `com.neoxider.coreaimods`) does **not** register
these build functions: it sets `LuaCsModStackOptions.RegisterWorldEditBuildBindings = false`, and a call raises
an error that points to the Rbx API (`Instance.new('Part')`, `instance:Destroy()`; see
[RBX_API.md](../../CoreAI/Docs/RBX_API.md)). The read-only queries `coreai_world_find`, `coreai_world_pos`,
`coreai_world_exists`, `coreai_world_list_prefabs` and `coreai_world_raycast` stay available. A Lua stack you
build with `LuaCsModRuntimeFactory` keeps the build functions (the option defaults to `true`).

Where they are registered, use table-shaped spawn calls so optional fields are explicit:

```lua
coreai_world_spawn({
  prefab = "enemy.basic",
  name = "Enemy1",
  x = 0,
  y = 0,
  z = 0,
  ry = 90,
  scaleX = 2,
  scaleY = 1,
  scaleZ = 3,
  parent = "Root"
})
```

Change applies only supplied fields:

```lua
coreai_world_change("Enemy1", { x = 2, ry = 180, scale = 1.5, parent = "none" })
coreai_world_set_color("Enemy1", "#ff3300")
coreai_world_destroy("Enemy1")
```

The build set also has `coreai_world_set_active`, `coreai_world_load_scene`, `coreai_world_reload_scene`,
`coreai_world_play_animation`, `coreai_world_play_sound`, `coreai_world_spawn_batch`, `coreai_world_grid` and the
`coreai_world_begin` / `coreai_world_commit` / `coreai_world_rollback` transaction helpers.

## 4. Prefabs and built-in primitives

`spawn` first tries `CoreAiPrefabRegistryAsset`. If the requested `prefabKey` is not registered and world primitives are
allowed, the executor creates a built-in Unity primitive.

Accepted primitive keys:

- `cube`
- `sphere`
- `cylinder`
- `capsule`
- `plane`
- `empty`

Primitive fallback is gated by `ICoreAISettings.AllowWorldPrimitives` (default `true`), serialized on the CoreAI
Settings asset as `allowWorldPrimitives`. The custom inspector does not show it: switch the Inspector to Debug mode to
change it (`CoreAISettingsAsset.ApplyOptions` does not copy it). It is read when `CoreAILifetimeScope` builds the
world-command services. Registered prefab keys still take precedence.

## 5. Scene tools are separate

`scene_tool` (functions `find_objects`, `get_hierarchy`, `get_transform`, `set_transform`) is a separate, host-wired
inspection/edit surface that addresses objects by `instanceId`. It is not a replacement for `world_command`, and its
`set_transform` is not a `world_command` action. Use `world_command` `change` for name-based gameplay world edits.
Format: [JSON_COMMAND_FORMAT.md §7](JSON_COMMAND_FORMAT.md#7-scene-tool-host-wired).

## 6. Component commands

Direct reflection from Lua is risky. Use the native `component_command` LLM tool (host-wired: `ComponentLlmTool`) or,
where the Lua build bindings are registered (see §3), the `coreai_component_*` functions for common Unity components.

| Action            | Required parameters                                                 | Effect                                                            |
|-------------------|---------------------------------------------------------------------|-------------------------------------------------------------------|
| `add`             | `targetName`, `componentType`                                       | Adds the supported component if missing.                          |
| `remove`          | `targetName`, `componentType`                                       | Removes the supported component.                                  |
| `set`             | `targetName`, `componentType`, `propertyName`, matching value field | Sets a supported property and auto-adds the component if missing. |
| `list_components` | `targetName`                                                        | Lists component type names on the object.                         |

Supported `componentType` values: `rigidbody`, `rigidbody2d`, `boxcollider`, `spherecollider`, `capsulecollider`,
`meshcollider`, `light`, `audiosource`, `camera`, `linerenderer`, `trailrenderer`, `textmesh`, `meshrenderer`, and
`particlesystem`. The properties each one accepts are listed
in [TOOL_CALL_SPEC.md §5](TOOL_CALL_SPEC.md#5-component-command-tool).

Lua equivalents (where registered):

```lua
coreai_component_add("Cube", "rigidbody")
coreai_component_set_number("Cube", "rigidbody", "mass", 5)
coreai_component_set_bool("Cube", "rigidbody", "useGravity", true)
coreai_component_set_text("Lamp", "light", "color", "#88aa33")
coreai_component_set_vector("Trigger", "boxcollider", "size", 2, 3, 2)
```

## 7. World State Persistence (auto-save/load)

> **Not the same thing as the Rbx `.world` package.** This section covers the legacy
> `world_command` object persistence (`WorldStateManager` → `world_state.json`). The Roblox-style
> Rbx API has its own save format — a `.world` ZIP with the world-owned Instance tree plus the mod
> sources, written by `save_world` and restored through the confirm-before-restore `load_world` (the
> autosave ring is listed by `list_autosaves` and restored the same way by `load_autosave`)
> flow, with an autosave taken before every AI mutation. See
> [WORLD_PACKAGE.md](../../../Docs/CoreAIMods/WORLD_PACKAGE.md) and
> [RBX_API.md](../../CoreAI/Docs/RBX_API.md#saving-and-loading-a-world).

All AI-spawned objects (primitives and prefabs) are automatically tracked for save/load.

### How it works

Every `spawn` call attaches a `WorldObjectComponent` with a unique `persistentId`. On **Play Mode exit** (or
`Application.quitting`), the `WorldStateManager` snapshots all active `WorldObjectComponent` instances to a JSON file at
`CoreAI/WorldState/world_state.json` under the CoreAI storage root (`CoreAiStorageRoot.PersistentDataRoot`, which is
`Application.persistentDataPath` unless the host or the test run overrides it; see the Developer Guide, section 6.2). On
**next Play Mode entry**, the file is loaded and all objects are re-created. Load always starts from a clean slate — any
pre-existing `WorldObjectComponent` objects in the scene are destroyed first, so duplicate `persistentId`s can never
accumulate across sessions.

That path is the default of the three-argument constructor (`WorldStateManager.DefaultSaveFilePath()` returns it); it is
resolved once, when the manager is constructed. A host or test that needs its own snapshot passes an absolute file path
to `new WorldStateManager(logger, prefabRegistry, allowPrimitives, saveFilePath)` before `Initialize()` runs; restore,
auto-save, the quit-save and `Reset()` then all use that file, and `SaveFilePath` reports it. Relative paths, `.`/`..`
segments and paths without a file name throw `ArgumentException` at construction.

Through the installer, select the file with the four-argument overload instead of replacing the registration:

```csharp
// One snapshot per save slot or server room; null keeps the default under the storage root.
builder.RegisterWorldCommands(prefabRegistry, allowedLuaScenes: null,
    worldStateSnapshotPath: Path.Combine(slotDirectory, "world_state.json"));
```

The path is validated when `RegisterWorldCommands` runs, so a relative, traversal or directory path fails at
registration rather than at the first resolve. The published overload
`RegisterWorldCommands(registry, allowedLuaScenes, enableFullLuaAccess, enableFullLuaPrivateAccess)` is unchanged and
keeps the default path. To move every CoreAI store at once (not only the world snapshot), override the storage root
instead.

A **periodic auto-save** (default every `WorldStateManager.DefaultAutoSaveIntervalSeconds` = 60s) runs always-on in
every scene that wires `WorldStateManager` — started by `WorldStateManager.Initialize()` itself, not by a scene-specific
component — as crash protection between an edit and the next quit. On WebGL it also checks
`CoreAiWebGlPersistence.Sync()` after each save, so a page without the engine's automatic `persistentDataPath`
persistence (`config.autoSyncPersistentDataPath = true` in the web template) is reported instead of silently losing the
save. The optional `WorldStateAutoSaveHook` MonoBehaviour (e.g. on the Hub prefab) only overrides the interval for its
scene via `WorldStateManager.StartAutoSave(...)`; it does not perform its own quit-save, since `WorldStateManager`
already saves exactly once on `Application.quitting`.

### Mod rehydrate ordering guarantee

Startup order between the world-state restore and Lua mod rehydrate is explicit, not incidental:

1. **World restore runs first.** `WorldStateEntryPoint.Start()` (a VContainer `IStartable` on the core scope) calls
   `WorldStateManager.Initialize()`, which synchronously loads any saved snapshot before returning. When it finishes
   (loaded or not), `WorldStateManager.WorldRestoreCompleted` becomes `true` and `RestoreCompleted` fires once.
2. **Mod rehydrate waits for it.** `CoreAiModsInstaller`'s startup callback (`CoreAiModsLifetimeScope`, a child scope
   parented to the core scope) runs at container-build time, which happens *before* the core scope's `Start()` phase —
   so it cannot assume the restore already ran. It defers bundled-mod seeding + `LuaCsModRuntime.RehydrateFromStore`
   behind `WorldRestoreGate`, which polls `WorldRestoreCompleted` every frame (5s timeout fallback, so a broken/absent
   world-state wiring never blocks mods forever) before rehydrating.

Net effect: a mod that re-spawns "its" objects on load never races the snapshot restore — it always rehydrates against
the already-restored world, so it can neither double-spawn against the snapshot nor have its spawns wiped by the
snapshot's clean-slate destroy.

### What is saved per object

| Field            | Description                                                                                                                                                                                                                                                                                                               |
|------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `id`             | Stable `persistentId` (GUID)                                                                                                                                                                                                                                                                                              |
| `prefabKey`      | Primitive key (`cube`, `sphere`, etc.) or prefab registry key                                                                                                                                                                                                                                                             |
| `name`           | Current `GameObject.name`                                                                                                                                                                                                                                                                                                 |
| `px, py, pz`     | World position                                                                                                                                                                                                                                                                                                            |
| `rx, ry, rz`     | Euler rotation                                                                                                                                                                                                                                                                                                            |
| `sx, sy, sz`     | Local scale                                                                                                                                                                                                                                                                                                               |
| `parent`         | Parent object name (empty if root). A child whose parent's prefab is currently unresolved keeps its remembered parent id across autosaves until the prefab returns (it is not re-saved as a root orphan); an explicit `parent: none` detach or reparent clears the remembered link, so the old parent is not resurrected. |
| `active`         | Whether the object is enabled                                                                                                                                                                                                                                                                                             |
| `cr, cg, cb, ca` | **Optional** — only present if `set_color` was called on the object; otherwise `-1` (sentinel). Prefabs without explicit `set_color` keep their original material.                                                                                                                                                        |

### Color behaviour

- **Only colours set via `set_color` are persisted** — objects with no explicit colour save `cr/cg/cb/ca = -1` and are
  loaded with their original material.
- On restore, colour is applied via `MaterialPropertyBlock` (same path as `set_color`), so the prefab's base material is
  not modified.
- Old save files (format version `1.0`, no colour fields) are loaded without colour changes.

### Hub controls

The Hub's **World** page offers **Remove...** when there are live world-command objects or an on-device snapshot.
Choose **Remove** in the confirmation to delete both. **Cancel** or **Escape** keeps both. The result reports
local deletion and Unity's automatic persistence status on WebGL. The kept world and its world-package saves
have their own controls. With no objects or snapshot, automatic saves leave the snapshot absent.

Without a world-package service, `HubBuiltInPages.RegisterLegacyWorld` provides the native **World** page with
**Save Now**. Hosts with a world-package service can opt into a separate manual native snapshot control by
registering `WorldStateHubPage` with `HubPageRegistry.Register`.

### Save format

```json
{
  "version": "1.1",
  "timestamp": "2026-07-09T08:01:23Z",
  "scene": "CoreAiHubDemo",
  "objects": [
    {
      "id": "a7d957c5-3e15-4599-9c1d-d396e9b7913a",
      "prefabKey": "cube",
      "name": "RedCube",
      "px": 0.0, "py": 1.0, "pz": 0.0,
      "rx": 0.0, "ry": 0.0, "rz": 0.0,
      "sx": 1.0, "sy": 1.0, "sz": 1.0,
      "parent": "",
      "active": true,
      "cr": 1.0, "cg": 0.0, "cb": 0.0, "ca": 1.0
    }
  ]
}
```

### Scene mismatch guard

If the saved scene name differs from the current scene, load is skipped. This prevents accidentally spawning world
objects in the wrong scene.

## 8. Tests

- EditMode (`CoreAI.Mods.Tests`): `WorldBindingsStudUnitsEditModeTests` verifies that Lua `coreai_world_*` calls publish
  valid `WorldCommand` JSON.
- EditMode (CoreAiUnity): `CoreAiWorldCommandExecutorDestroyEditModeTests`,
  `CoreAiWorldCommandExecutorLoadSceneEditModeTests`, `ComponentCatalogEditModeTests`,
  `CoreAiComponentCommandExecutorListEditModeTests`, `WorldCommandsInstallerEditModeTests` and the
  `WorldStateManager*EditModeTests`.
- PlayMode: `CoreAiWorldCommandExecutorPlayModeTests` and `WorldStateManagerPlayModeTests` (FastNoLlm, no model needed);
  `WorldCommandPlayModeTests` (LlmVerification, needs a live model).
