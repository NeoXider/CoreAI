# CoreAI LLM Tools — built-in vs host-wired

CoreAI ships several `ILlmTool` implementations. They fall into two groups. Nothing here is
"dead" code: the host-wired tools are functional and tested, they simply require game-specific
context, so the host adds them explicitly (the same pattern as a game's own tools).

## Built-in (registered automatically per role / via the agent API)

| Tool name                                                                     | Class                                                                                                      | Notes                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
|-------------------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `memory`                                                                      | `MemoryLlmTool`                                                                                            | Agent memory (read/append/edit), added by `AgentBuilder` / per-role policy.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `execute_lua`                                                                 | `LuaLlmTool` / `LuaTool`                                                                                   | Sandboxed Lua. Auto-attached to the built-in **Agent** role only, by `CoreAiModsInstaller.RegisterCoreAiMods`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `manage_mods`                                                                 | `LuaModsLlmTool`                                                                                           | Persistent Lua mods (list/get_source/edit/load/reload/unload/export/import/forget/versions/revert/diagnostics). `get_source` returns pages of whole lines sized to `LuaModsLlmTool.MaxSourcePageChars` (`from_line`, `line_count`, `next_from_line`); `edit` replaces an exact `old_text` with `new_text` and reloads the mod, the way the model is told to change a mod. `reload` and `edit` clean the previous run's startup objects unless `keep_objects: true`. Auto-attached to the built-in **Agent** role only, by the same `CoreAiModsInstaller` callback as `execute_lua`.                                                                                                                                                                                                                                                                                                                                      |
| skills                                                                        | `DelegateLlmTool` + `SkillSet` / `read_skill` / `call_skill_tool`                                          | Self-service skills (meta-tools), progressive disclosure. `call_skill_tool` is offered only while a skill of the role has tools (`AgentMemoryPolicy.GetToolsForRole` leaves it out otherwise, and the skill catalog then names only `read_skill`); a call to it while it is not offered is refused with the direct tool's name. It repairs and refuses its target's arguments like the direct path (see **Arguments, refusals and cut results** below); a role's own top-level tool wrapped in it runs under the direct call's duplicate signature, so it is not a way around the duplicate guard.                                                                                                                                                                                                                                                                                                             |
| `manage_skills`                                                               | `ManageSkillsLlmTool`                                                                                      | Agent-authored skills (create/update/list/get/delete). Opt-in via `AgentBuilder.WithSkillAuthoring(...)`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `wait`                                                                        | `WaitLlmTool`                                                                                              | Opt-in via `AgentBuilder.WithWaitTool()`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `world_command`                                                               | `WorldLlmTool`                                                                                             | Registered into the `world-builder` tool profile by `WorldCommandsInstaller.RegisterWorldBuildingRolesTool` whenever `RegisterWorldCommands` runs on the container. No built-in role lists that profile; the example **Creator** role (`ExampleAgentRoles.Apply(policy)`) does, and so does any game role that lists `BuiltInToolProfileIds.WorldBuilder`. See the table below for other roles.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `get_mod_logs`, `save_world`, `load_world`, `list_autosaves`, `load_autosave` | `GetModLogsLlmTool`, `SaveWorldLlmTool`, `LoadWorldLlmTool`, `ListAutoSavesLlmTool`, `LoadAutoSaveLlmTool` | Mod logs and world saves; auto-attached to the built-in **Agent** role by the same `CoreAiModsInstaller` callback.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| `camera` (`camera_capture`/`screenshot`/`camera_look`/`camera_list`)          | `CoreAI.Vision.CameraLlmTool` (`Assets/CoreAiUnity/Runtime/Source/Features/Vision/CameraLlmTool.cs`)       | Auto-attached to the built-in **Agent** role by `WorldCommandsInstaller.RegisterAgentVision`. The **chat panel** can also attach it to whichever role is the active chat role at runtime via `CoreAiChatService.TryEnsureCameraToolForRole` → `CoreAiChatCameraTools.TryAttachCameraTool`, only when `CoreAiChatService.IsVisionEnabled()` is true (the same verdict as the capability gate below). The model sees and calls the function names (`camera_orbit` too); `camera` itself is only the registered wrapper. `CoreAi.RegisterCameraVisionTool(roleId)` registers this tool as well. The older scene tool `camera_tool` (function `capture_camera`) was removed after its release of aliasing: `CoreAI.Infrastructure.World.CameraLlmTool` keeps only its static capture helpers, and a request allowlist that still names `camera_tool` or `capture_camera` reaches `camera` / `camera_capture`. |


For `get_mod_logs`, pass `next_sequence` back as `since_sequence` with the same filters. Each page returns the
oldest retained matches after that cursor. The cursor advances through delivered entries only, and an empty page
keeps the cursor at its starting point. A long first entry is returned whole so paging can continue.

## The `file` tool

`FileLlmTool` (`file`) is the agent's one tool for the text it works on. It is registered in the `lua-builder`
profile next to `manage_mods`, and it does nothing itself: each call becomes a call of the `manage_mods`,
`manage_skills` or `read_skill` that the same request offers, so that tool's permissions, per-agent call gate, rate
limit, world backup, live reload and revisions apply. A read-only turn or an allowlist that leaves the owning tool
out leaves it out of `file` too. It is not offered over MCP and refuses a call made outside an agent's request.

| Path | What it is |
|---|---|
| `mods/<mod_id>.lua` | A mod's Lua source. The id alone finds the mod wherever it is. |
| `mods/<folder>/<mod_id>.lua` | The same mod named with its folder; a folder the mod is not in is refused. |
| `mods`, `mods/<folder>` | For `list`, `search`, `mkdir`, `move`, `delete` (an empty folder). |
| `skills/<name>.md` | A skill's main document. |
| `skills/<name>/<document>.md` | A further document of a skill. |
| `skills`, `skills/<name>` | For `list` and `search`. |

| Action | Arguments | What it does |
|---|---|---|
| `list` | `file_path` | Mods and folders under a path, or every skill the agent can read (the game's own included) with its documents; `yours` marks the skills the agent may change. |
| `read` | `file_path`, optional `offset`, `limit` | The text. A long mod comes in pages of whole lines; `next_offset` is the next page's `offset`. A skill with further documents returns its main one and lists the others under `documents`. |
| `search` | `file_path`, `pattern` | The lines that hold `pattern`, as `file_path`, `line`, `text`. `pattern` is matched as plain text and as a regular expression, case ignored. At most 100 lines are listed; the totals stay exact and the message says how many are not listed. |
| `edit` | `file_path`, `old_string`, `new_string`, optional `replace_all` | Replaces an exact, unique piece of the text (every occurrence with `replace_all`). A refusal names the lines to look at and changes nothing. A mod reloads with the change. |
| `write` | `file_path`, `content` | Stores the whole text. Creates a mod that does not exist (in the path's folder), or a skill (its summary is the text's first line). A mod that is installed but switched off is refused. |
| `delete` | `file_path` | Removes a mod (`forget`), an empty folder, a skill, or a further document of a skill. The agent is told to do it only when the player asked or the thing is certainly not needed. |
| `mkdir` | `file_path` | Makes a folder for mods. |
| `move` | `file_path`, `to` | Puts a mod into the folder `to`, or renames or re-parents a folder. |

Not there yet: the game's instance tree (`game/Workspace`, `game/StarterGui`, scripts as instances) as a third root.

## Optional / host-wired (add via `AgentBuilder.WithTool(...)` when your game provides the context)

These are **not** auto-registered because they depend on host services. Wire them when relevant:

```csharp
agent.WithTool(new InventoryLlmTool(myInventoryProvider));
agent.WithTool(new WorldLlmTool(worldExecutor, settings, logger));
agent.WithTool(new ComponentLlmTool(componentExecutor, settings, logger));
```

> A tool that expands into several functions (`IAIFunctionsLlmTool` — `camera`, `scene_tool`) is called
> by its **function** names (`camera_look`, `find_objects`, …). Those calls run under the wrapper's
> `ToolTimeoutMsOverride`, `EndsTurn`,
> `IsMutating` and `AllowDuplicates`; the "Available tools" list in the prompt and in refusals shows the
> function names, not the wrapper name.

> A tool body that can actually suspend must return its task through `MeaiToolTaskBridge.Publish(...)`
> and must not use `ConfigureAwait(false)`; otherwise the model turn never resumes in a WebGL player.
> See `MEAI_TOOL_CALLING.md` §3.2.

| Tool                                                                                | Class                  | Requires                                        | Notes                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
|-------------------------------------------------------------------------------------|------------------------|-------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `get_inventory`                                                                     | `InventoryLlmTool`     | `InventoryTool.IInventoryProvider`              | Read-only listing of an NPC's or merchant's inventory.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| `game_state`                                                                        | `GameStateLlmTool`     | `ISessionTelemetryProvider`                     | Lets the model pull current host telemetry on demand. Register with `CoreAi.RegisterGameStateTool(roleId)`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `check_compatibility`                                                               | `CompatibilityLlmTool` | `CompatibilityChecker`                          | Crafting compatibility.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `game_config`                                                                       | `GameConfigLlmTool`    | `GameConfigPolicy.CreateLlmTool(store, roleId)` | Per-role config slots.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| `world_command`                                                                     | `WorldLlmTool`         | `ICoreAiWorldCommandExecutor`                   | Native world edits. `spawn` accepts registered prefab keys or built-in primitives (`cube`, `sphere`, `cylinder`, `capsule`, `plane`, `empty`) when `AllowWorldPrimitives` is on; spawn can set transform and parent in one call. Parented coordinates are local by default; `worldPositionStays=true` preserves world space. **Note:** `WorldCommandsInstaller` registers it into the `world-builder` profile, which the example **Creator** role lists — see the built-in table above. A custom role lists that profile or wires it with `AgentBuilder.WithTool(...)`. The Agent role instead edits the world via the Lua Rbx surface (`Instance.new('Part')`, `instance:Destroy()`); the classic `coreai_world_*` build bindings are disabled in the default production composition. |
| `component_command`                                                                 | `ComponentLlmTool`     | `ICoreAiComponentCommandExecutor`               | Add/remove/configure supported Unity components through a curated catalog, no reflection.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| `scene_tool` (`find_objects` / `get_hierarchy` / `get_transform` / `set_transform`) | `SceneLlmTool`         | scene                                           | `unity_*`-style scene inspection as a native tool (alternative to Full-tier Lua).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |

### World and component commands

`world_command` works without a prefab registry for simple spawn requests when `ICoreAISettings.AllowWorldPrimitives` is
enabled (default). `prefabKey` may be a registered prefab key or one of the built-in primitive keys: `cube`, `sphere`,
`cylinder`, `capsule`, `plane`, `empty`. During spawn, position, rotation, scale and parent can be supplied in one call.
With a parent, coordinates are local by default (`worldPositionStays=false`); set it to `true` to preserve a world
transform. For compound objects, create an `empty` root first and parent the named parts beneath it instead of leaving a
flat scene hierarchy.

`component_command` is separate from `world_command` and uses a curated catalog instead of reflection. Actions are
`add`, `remove`, `set`, and `list_components`. Supported `componentType` values are `rigidbody`, `rigidbody2d`,
`boxcollider`, `spherecollider`, `capsulecollider`, `meshcollider`, `light`, `audiosource`, `camera`, `linerenderer`,
`trailrenderer`, `textmesh`, `meshrenderer`, and `particlesystem`. For `set`, pass `propertyName` plus the matching
value field: `floatValue`, `boolValue` (`0` / `1`), `stringValue`, or `x` / `y` / `z`.

## Shared world changes (`world_history`)

The Lua builder profile gives the lead and copies a read-only history of the calling world. A running entry
shows the writes observed so far and can change as later Lua slices run. The history includes partial
failures and cancellations with surviving edits. Undo and redo link to the original change, whose `undone`
flag reflects its current state. Confirmed loads and startup restores clear the previous history at publication.
An already admitted turn gets a world-loaded notice if it asks for history from the replaced world.

- `world_history { "agent": "room|", "since_id": 12, "limit": 10 }` lists retained lead edits after ID 12.
  To continue, pass `next_before_id` as `before_id` and keep the filters. The exclusive cursor keeps new edits
  from shifting earlier pages. `oldest_id` is the oldest retained ID. `expired_through_id` marks an expired
  portion of the requested range. Copy `agent_key` into the filter. The key stays the same when
  `agent` changes to show the session. For example, `room|` identifies the lead and
  `room|agent-1/agent-2` identifies a nested copy. Direct MCP uses `mcp`. Chat commands and the Hub use `player`.
- `world_history { "id": 23 }` reads one change. To continue a detail section, pass its returned
  `next_offset` as `offset` with the same ID and the named `section`. For example, use `section: "code"`
  and set `offset` to the number in that section's response. Row sections use zero-based row offsets. Text
  sections use zero-based UTF-16 offsets and concatenate in order. An oversized instance row gives a section
  such as `instances:0` for the full row as JSON text. Small tool-result budgets can return compact list rows
  and direct detail requests to the `metadata` section. If the smallest page cannot fit, the tool
  returns `Response budget too small.` or just `{"ok":false}` when only that envelope fits.
  A smaller host cap can yield the generic cut response. Increase the tool result budget or retry
  when there is room for a page.
- Positions, sizes and boxes use Roblox studs. The top-level `box` covers observed added or changed poses and
  terrain edits across the call's slices. A removal-only entry uses its removed extent. The separate
  `removed_box_studs` and `terrain_box_studs` fields label those edits. Terrain resets report chunk
  precision. `terrain_observation: "unavailable"` means the host supplied no known Terrain handle.
  A large reset samples up to 64 chunks and reports `terrain_reset_chunks_omitted` and
  `terrain_box_precision: "partial_reset_chunks"`. A Model row's `model_box_studs` covers its sampled parts
  from that entry. `box_basis: "edit_only"` means the entry has no Model box. `path_segments` preserves
  names that contain dots. `path_clipped` marks shortened paths. Origins are `caller`, `mod` or
  `unknown`. A known mod appears in `by_mod`. An added row reports the creator separately in
  `creation_origin`. Creation is `mod` when a runtime mod scope identifies the writer and `unknown`
  otherwise, including native clones and direct Lua creation. `path_origin`, `geometry_origin` and
  `box_origin` describe the samples, which can include synchronous host or mod callbacks.
  `unknown` samples show where an object was observed without identifying its writer.
  Running mods, physics and player block edits outside the gate produce zero entries.
- The 200-entry default ring retains 500 instance rows and tracks up to 1,024 distinct instances per
  entry. When tracking fills, further registrations and removals are counted as events and unclassified
  member writes are reported in `instance_member_writes_omitted`. `instance_totals_partial` and
  `edit_box_partial` flag counts and an extent that could not be completed. `member_writes_omitted`
  reports writes beyond the 16 stored member names per row. Instances created and destroyed within
  one tracked call are counted under `transient`. Up to 65,536 UTF-16
  characters of request text and 65,536 of result text are kept per entry. The ring budget is 1,048,576
  characters. Older payloads expire first, and `request_chars`, `request_kept`, `result_chars` and
  `result_kept` say how much text remains available. Truncated successful Lua output reports
  `result_input_chars` for the original unescaped output and prints. A mod write observes the action
  and its known result. For a large source, history reports `source_chars` with `source_lines_unavailable`.
  Read the source through `file read mods/<id>.lua`. An attribution that exceeds the history identity
  budget is marked `attribution_clipped`. An oversized caller key is unavailable for filtering.

The history lives in memory. World packages omit it. If a host has already registered a Lua builder tool
named `world_history`, that tool keeps the name and the default history reader stays unavailable.
[Agent delegation](AGENT_BUILDER.md#delegation-and-world-context) uses the same history.

## Background jobs (a tool call that returns its value later)

A long tool starts a job in the harness's `ToolJobRegistry` and answers its call at once:
`{"status":"running","job":"j3","note":"You will be told when it finishes; do not poll."}`. The registry steps the
work once per frame (through the host's frame-driven marshaler, so it runs on WebGL) and tells the agent that started
it, and only that agent, once: `[background job j3 finished: ok] ...` arrives as a user message in its running turn,
or wakes the idle lead (at most three times in a row), or waits for a sub-agent's next turn while its parent is told
a result waits. The model reads, waits for (`wait_seconds`, answers early) and cancels its jobs with the one `jobs`
tool; its list shows each job's age and last progress and marks `no progress for N s`.

Stop and failures:

- **The player's Stop** cancels the session's running jobs (`StopPolicy = CancelJobsOnStop`, the default), except the
  ones a tool marked detachable. Each owner gets one record on its next turn:
  `[background job j3 cancelled: the player pressed Stop] ...`, with what the job had done and undid.
- Overlay and mod-drawn chat apply the same policy to the running turn's role. The overlay Stopped line names the cancelled jobs.
- `KeepJobsOnStop` keeps the jobs running instead, as Claude Code does. Their completions wait for the next turn.
- Either way nothing wakes the agent until the player's next message.
- **A turn that failed** cancels its own jobs as "cancelled: the turn failed". A Team member's step that fails or is
  cut keeps them for the next step.
- **A job older than `MaxJobLifetimeSeconds`** (600) ends as `timed out`, with the cleanup of a cancel, and its owner
  is told.

Built-in users: `wait` with `background=true` (a timer; `reason` is the note the agent gets back) and `execute_lua` with
`background=true` (the chunk runs in frame slices; a failed, cancelled or timed-out job removes what it built). A tool
of your own joins with one call:

```csharp
if (ToolJobScope.TryStartInBackground(kind: "import", label: path,
        work: ToolJobWorks.FromTask(body: (reportProgress, token) => ImportAsync(path, reportProgress, token)),
        toolResult: out string result, refusal: out string refusal))
    return result;
```

A work's `Cancel(reason)` returns what it had done and undid; the registry puts that sentence into the owner's
record. A work that ends by itself within a known time (a timer) implements `ISelfLimitedToolJobWork` and is not cut
by the lifetime.

Limits (`ToolJobRegistry.Settings`) change at runtime: `Enabled`, `MaxRunningJobsPerOwner` (4), `MaxRunningJobs` (16),
`MaxWaitSeconds` (30), `MaxConsecutiveWakes` (3), `MaxNoticeChars` (600), `StopPolicy` (`CancelJobsOnStop`),
`MaxJobLifetimeSeconds` (600; 0 is off), `NoProgressSeconds` (30). Design, ownership and delivery rules:
`dev-docs/BACKGROUND_TOOL_JOBS.md`.

## Arguments, refusals and cut results (P16)

Every call goes through one argument step before it is bound (`LlmToolArgumentRepair`, on the direct path in
`ToolExecutionPolicy` and for the target of `call_skill_tool`), so the shapes a small model gets wrong are
accepted or refused in one sentence, and no .NET exception text reaches the model:

- **Accepted.** A scalar of the wrong JSON kind is coerced to the declared type: `"True"`, `"true"`, `1`, `"1"`
  for a boolean; `"5"`, `5.0`, `"12.0"` for an integer; a number for a float; a number or boolean for a string.
  A key that differs from a declared name only in case, `_`, `-` or spaces (`modId`, `ModID`, `mod-id`) is
  renamed to it.
- **Refused before the tool runs** (trace `schema-validation` or `arg-conversion`, retry-safe): a key that
  resembles a declared name the call left out (`start_line` next to an absent `from_line`: running would answer
  the first page) names it ("did you mean 'from_line'?") with the tool's argument list; a missing required
  argument is named with its type and description; a value that cannot be read as the type says what it must
  be and what was sent (`must be true or false, not "maybe"`). Words such as `"yes"` stay refusals.
- **Ignored, and said so.** Any other unknown key is left to the binder as before, and the result carries an
  `argument_note` naming it. `manage_mods` adds a note of its own for arguments its action does not read
  (`get_source does not read folder`). A tool without parameters ignores what it is sent without a note.
- **Large results** above `ToolResultWarnChars` (32,000 characters) get an informational size advisory.
  JSON objects carry a string field named `result_size_note`. Plain text gets one trailing line.
  Arrays, scalars, skill reads and objects already using that field get only the gated host diagnostic.
  Advice about requesting less comes from `ILlmToolResultCutAdvice` when the tool provides it.
- **Delivery limits** apply when a host enables `MaxToolResultChars` or a batch exceeds the model's known
  context budget. Results share that budget in call order. `read_skill` is exempt from the host hard cap.
  A cut prefers whole lines and carries a notice. A cut JSON result is an object with `delivery_status: "partial"`,
  `notice`, `original_chars`, `shown_chars` and `head` containing the original prefix as a string.
  When the body cannot be delivered, the result carries `ok: false`, `delivery_status: "failed"` and an
  actionable `error`. When the estimator leaves too little room, the loop still sends the smallest honest result
  for each call and lets the provider decide. If the provider refuses the exchange for length and existing
  compaction cannot continue, the host receives `ToolResultDeliveryFailed` with the provider cause. Role history
  stores a short receipt for each refused body and preserves earlier accepted results. For accepted cuts,
  history stores the formatted delivery, including cuts of exception text. The execution trace retains the original result,
  and the tool journal callback receives it. The built-in sub-agent task journal retains
  a 240-character result preview in memory.
  History retention is based on row counts, which default to 500 chat rows and 2,000 transcript rows.
- **Local models** use the finite window that reaches tool delivery. Routes without a reported window usually
  reach it as the 131,072-token default. `AssumedContextWindowTokens` (32,768) applies when the value is zero
  or explicitly unlimited. Set it to 0 to skip the context safety net in those cases. For a small local model,
  set its real context window on the endpoint so the model gets a partial result and a notice before an oversized
  send. Otherwise the provider can refuse the request, and the player sees its context error if compaction cannot continue.
- **Paged results** have their own budgets. `manage_mods` sizes source pages to 8,000 serialized characters
  or a smaller enabled hard cap. `list`, `versions` and `diagnostics` use an independent 8,000-character budget.
  When a smaller hard cap cannot fit a complete line, the tool reports which line to retry after raising the cap.
  The refusal is exempt from the character hard cap.
  If context limits cut a source page, read again from the same starting line with fewer lines and use a cursor
  only from a complete page.
  A `memory read` returns the whole stored document to the tool policy.
- **A repeated read** whose earlier result the tool loop has compacted or dropped from the history (`ToolLoopCompaction`)
  runs again instead of being answered "use its earlier result"; an echoed call
  that changes state stays suppressed (`ToolExecutionPolicy.OnToolHistoryTrimmed`).

## Why split this way

Built-in tools are engine-agnostic or depend only on CoreAI services, so they are safe to register
everywhere. Host-wired tools need a concrete game service (inventory, world executor, camera) that
CoreAI cannot fabricate, so the host opts in. This keeps the default tool surface small (fewer tokens,
clearer model behavior) while leaving every tool available and tested.

## Agent-authored skills (`manage_skills`)

By default the model can only *read* and *call* skills the host pre-registered via
`AgentBuilder.WithSkill(...)`. `AgentBuilder.WithSkillAuthoring(store, versionStore, requireKnownTools)`
lets the model **create, update, persist, version, and immediately reuse its own skills**:

```csharp
new AgentBuilder("GameMaster")
    .WithTool(new InventoryLlmTool(provider))   // tools the skill may reference by name
    .WithSkill(craftingSkill)                   // (optional) host-registered skills
    .WithSkillAuthoring(
        store: new FileSkillStore(),            // Unity file-backed persistence
        versionStore: container.Resolve<ILuaScriptVersionStore>()) // reused revision store
    .Build();
```

A skill bundles step-by-step `instructions` with an **allowlist of existing tool names** — the model
references tools already registered for the role and *cannot invent C# tools*. The single extra visible
tool is `manage_skills`; skill bodies still load on demand through `read_skill`, preserving progressive
disclosure.

`manage_skills` actions (mirrors `manage_mods` success/failure JSON shape — `{success, message, data}`):

| Action   | Args                                                         | Effect                                                                                                                                                                                          |
|----------|--------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `create` | `name`, `description`, `instructions`, `tool_names[]`        | Validates the allowlist, adds the skill to the live catalog, persists it (revision 0). Fails if the name exists or a tool is unknown.                                                           |
| `update` | `name`, optional `description`/`instructions`/`tool_names[]` | Revises the skill, **auto-increments the version**, records a new revision. Null args leave fields unchanged; `instructions` replaces only the main document and keeps the reference documents. |
| `edit`   | `name`, `old_text`, `new_text`, optional `section`, `replace_all` | Replaces part of one document by exact text (the main one, or `section`). `old_text` must occur once unless `replace_all`; a refusal names the lines to look at and changes nothing. Records a new revision. |
| `update` with `section` | `name`, `section`, `instructions`             | Writes one further document of the skill whole, creating it if needed; empty `instructions` removes it. The main document and the other documents are untouched. |
| `list`   | —                                                            | All skills with `version` and `tool_names`.                                                                                                                                                     |
| `get`    | `name`                                                       | Full definition (`instructions`, `tool_names`, `version`, `revision_count`).                                                                                                                    |
| `delete` | `name`                                                       | Removes from catalog and store.                                                                                                                                                                 |

`tool_names` is a JSON array (or comma-separated) of names; an instructions-only skill (empty allowlist)
is allowed and still readable via `read_skill`.

**What an authored skill can and cannot do.** An authored skill is agent notes, not host configuration:

- **No tool grant of its own.** Its allowlist is checked against the role's tools when it is written, and
  `call_skill_tool` resolves each listed tool again on every call against the role's *current* tools, and
  only among the tools the request offers. A tool the host revoked, or a tool a sub-agent's allowlist leaves
  out, is refused with "nothing ran"; a tool the host replaced runs as its new instance. The MCP server does
  not list agent-written skills' tools either.
- **A request allowlist holds through the wrapper.** For a request with `AllowedToolNames`, the orchestrator
  confines `call_skill_tool` to that request's tools (`AiOrchestrator.FilterToolsForRequest`), so naming
  `call_skill_tool` in an allowlist allows the skills' own tools, never a role tool the list leaves out. This
  holds in every loop: the MEAI loop, its WebGL twin, the Unity streaming loop and the Responses wire.
- **Host skills win, by registration.** Ownership follows the skill currently registered under a name: a
  host skill installed later under a name the agent once wrote (`AddSkillForRole`, a profile skill) is
  read-only from then on. Names that only differ from a host skill by case, separators or compatibility
  forms (`rbx_api` next to `Rbx API`) are refused on create/update and skipped on reload.
- **Never in the system prompt.** Authored names, descriptions and bodies reach the model only as tool
  results (`read_skill`, `manage_skills list/get`); `read_skill` marks them with `"agent_authored": true`.
- **Bounded everywhere.** Name `[a-z][a-z0-9_-]{0,63}`, skill count, instruction characters, serialized
  record characters and description characters (default 1,024) apply to create, update **and** every record
  read back from a store, so a hand-edited or imported file cannot publish what a create would refuse. A
  malformed record is skipped and the others still load.

**Persistence & versioning.** `ISkillStore` (portable; `SkillRecord` = id, description, instructions,
tool-name allowlist, version) is implemented by `FileSkillStore` in the Unity layer — one atomic
`skill-v2-<SHA-256>.json` per skill under `persistentDataPath/CoreAI/Skills/` (the hash is taken over the
skill's persisted id; see [AGENT_BUILDER.md](AGENT_BUILDER.md) for the naming and legacy-file rules).
`FileSkillStore` works on every Unity platform, WebGL included. Revisions reuse `ILuaScriptVersionStore`
keyed by `skill:<id>` (exactly like Lua mods), so edits are auditable. `NullSkillStore` is what
`WithSkillAuthoring` uses when no store is passed: skills then live in memory only and do not survive a
restart (useful for tests and headless runs). With `ScopedSkillAuthoring`, a scope whose store is a
`NullSkillStore` keeps its session-only skills for every role and call that uses that store instance.

**Surfacing & rehydrate.** With authoring on, `read_skill`/`call_skill_tool` read from a live
`MutableSkillCatalog`, so a just-created skill is instantly visible to the same agent. On build,
`WithSkillAuthoring` rehydrates every persisted skill from the store back into that catalog, so skills
authored in a previous session reappear.

**Runtime switch (builder roles).** A role built with `WithSkillAuthoring` is switched from code while the
game runs; each call applies from the role's next turn without rebuilding the agent:

```csharp
policy.SetSkillAuthoringEnabled("GameMaster", false); // removes manage_skills and its prompt line
policy.SetSkillAuthoringLimits("GameMaster", new SkillAuthoringLimits(maxSkills: 16));
bool on = policy.IsSkillAuthoringEnabled("GameMaster"); // true while the role offers manage_skills
```

Off keeps the authored skills readable, and a `manage_skills` function captured earlier refuses. The prompt
line is sent only in requests that offer `manage_skills`: a restricted sub-agent of the role does not get it.
`call_skill_tool` is offered only while some skill of the role has tools; the first one (authored or host)
brings it back from the next turn. While the
role is live, create/update resolve tool names against its current tools, so a tool removed with
`SetToolsForRole` can no longer be written into a skill. `SetToolsForRole` replaces the whole list, the
`manage_skills` tool included; `SetSkillAuthoringEnabled(role, true)` puts it back.

### Per-world authoring and runtime switching (Unity host)

Authoring is **off** in framework defaults and every built-in role. After composing role tools and
skills, opt in with one host-owned provider (`CoreAI.Infrastructure.Llm`):

```csharp
WorldSkillStoreProvider skillStores = new();
WorldSkillAuthoringOptions skillOptions = new() { Enabled = true };
skillStores.Apply(policy, skillOptions, () => currentWorldId);
```

The default role is `Agent`; set `Roles` to include other roles. Keep the world-id callback live:
return the currently published world's stable id, not its name or a captured startup id. The same
world shares skills across configured roles and Team sub-agents. For a restricted sub-agent, include
`manage_skills`, `read_skill`, and `call_skill_tool` in its definition's allowed tools (or
`DefaultSubAgentSpec.additionalToolNames`). The role must also have those tools enabled.

To change this while running, set `skillOptions.Enabled` and call `skillStores.Apply(...)` again.
The next turn sees the updated tools and one-line authoring hint without rebuilding the agent.
Disabling removes `manage_skills` and its hint, preserves files and keeps `read_skill` available for
stored skills. The configured roles read the current world's stored skills also when the provider is
first applied with authoring off (a restart with `Enabled = false`): enablement gates only writes and the
prompt line. Reapply after changing roles, limits or `RequireKnownTools` too. Dispose the provider
when its owning world/agent scope ends; its readers then fall back to host skills. For replaceable storage or
a non-Unity host, use `ScopedSkillAuthoring.Enable(policy, roleId, currentScope, ...)` with your own
`ISkillStore` and `ILuaScriptVersionStore`; disposing its registration disables writes while retaining the
live reader. `ScopedSkillAuthoring.InstallReader(policy, roleId, currentScope, ...)` installs the reader
alone.

Default layout relative to `CoreAiStorageRoot` (normally `Application.persistentDataPath`):

```text
CoreAI/Skills/worlds/<sha256(exact UTF-8 world id)>/
  skills/skill-v2-<sha256(persisted skill id)>.json
  versions.json
```

World ids are case-sensitive; skill lookup is case-insensitive. New authored names match
`[a-z][a-z0-9_-]{0,63}`; legacy mixed-case ids retain their identity on reload/update. Host-registered
skills, including profile skills, are read-only and cannot be shadowed by saved records. Defaults:
64 authored skills per world, 32,768 instruction characters (all documents together), 65,536 serialized
JSON characters per record, 1,024 description characters, and only registered tool names. Invalid/oversized
stored records are not published and remain on disk for repair; an update cannot publish a stored record past
the skill cap. Stores reuse the existing atomic file and WebGL automatic persistence contract; disabled automatic
persistence is reported as a write failure. A role reads its world's store again only after a skill write
through any role or an archive import (from the next read, in the same turn too) or a world switch, so an
unchanged world costs no store read per request; a file changed on disk by something else shows after the next
write or world switch. Share one store instance per world (the provider does). A store that cannot be read for a
moment (busy during a write on WebGL) keeps the last loaded catalog instead of failing the turn. While the world
has no stable id the roles see host skills only, and nothing authored in one world is visible in another.

**Archives.** `WorldSkillStoreProvider.ExportWorldSkillsAsync(worldId)` returns every stored skill of a world
(`SkillArchiveEntry`: the record with its version, and its revision history), and
`ImportWorldSkillsAsync(worldId, records, policy, options, replaceExisting)` writes archived records outside an
agent turn under the same rules as a create: name rule, count and size limits, host skills of the configured
roles read-only and their lookalikes refused. Each record gets a `SkillImportReport` (`Added`, `Replaced`,
`Skipped`, `Refused` with a reason). Imported skills are agent-written: no host trust, no tool grant. The portable
equivalents are `SkillAuthoringArchive.ExportAsync(scope)` and `SkillAuthoringArchive.ImportAsync(scope, records,
hostSkills, limits, replaceExisting)`.

Request cost, measured with the prompt-budget estimator (`DefaultContextBudgetPolicy.EstimateToolsTokens`,
heuristic tokens) for a role with one instructions-only host skill:

| Part                       | Authoring on | Authoring off |
|----------------------------|--------------|---------------|
| `manage_skills` definition | 226          | 0             |
| authoring prompt line      | 22           | 0             |
| **total per request**      | **+248**     | **0**         |

`call_skill_tool` (148) is paid only while a skill of the role has tools, with or without authoring.
`read_skill` (163) is paid by any role with host skills, and so is a builder role's skill list in its prompt
(36 for one skill). Authored skills add nothing to the prompt; their bodies arrive only through
`read_skill`. Exact provider tokenization varies.

## Vision / multimodal

A vision-capable model can see a Unity camera. CoreAI gates every vision path on a **model capability
flag** so a text-only model never receives an image part it cannot parse.

### Capability gate

Camera captures use the capability of the route that is serving the turn. Hub's endpoint editor
has **Image input** with Auto, On, and Off, backed by `LlmEndpointDescriptor.VisionOverride`.
Auto uses provider metadata such as OpenRouter input modalities or LiteLLM model info, including
published first-party model families. When metadata is unavailable, it uses a small synthetic-image
probe. Definitive evidence is saved for the endpoint and model identity. Local model replacement
invalidates evidence tied to the previous GGUF. **Detect vision for this endpoint** checks the selected
saved endpoint. Transient failures leave the result unknown so detection can be retried.

Explicit On or Off takes precedence. Camera capture also checks the host's own authorization for
every capture. A text-only or unknown route returns `vision_disabled` with a next step.
The legacy default backend uses `CoreAISettingsAsset.VisionSupport` and the same Auto evidence policy.

### Host send path (camera → model)

The provider-safe one-shot path: capture a camera and send it as a single **user** message (prompt text + the JPEG as an
`image_url` part), bypassing the string-only orchestrator history.

```csharp
if (CoreAi.IsVisionEnabled())
{
    string answer = await CoreAi.AskWithCameraAsync("What is on screen?", "main", "SmartChat");
    // or pass a resolved Camera:
    string answer2 = await CoreAi.AskWithCameraAsync("Describe this", myCamera, "SmartChat");
}
```

Internally `CoreAiChatService` builds a `ChatMessage(ChatRole.User, [TextContent, DataContent])` and calls
`ILlmClient.CompleteAsync` with that message in `LlmCompletionRequest.ChatHistory`. `MeaiLlmClient` forwards
the user message unchanged and the provider client serializes its `DataContent` to an OpenAI `image_url`
content part.

### Autonomous tool path (model asks for a screenshot)

Register the tool on a vision role (gated): `CoreAi.RegisterCameraVisionTool("SmartChat")` adds the `camera`
tool — it returns `false` and registers nothing when vision is disabled. The model then calls `camera_capture`.

`camera_capture` returns an `LlmToolImageResult`: the tool message carries only a JSON summary (`ok`,
`summary`, `camera`, `width`, `height`, `format`, `sizeBytes`, `pose`, `imageAttached`), and the tool loop lifts the
JPEG into the
model's image channel in the same turn, because OpenAI tool-result messages cannot carry images. No host
follow-up is needed for the model to see the frame.

To use the frame on the host side, read the typed result from `CoreAi.OnToolExecuted`:

```csharp
CoreAi.RegisterCameraVisionTool("SmartChat");
CoreAi.OnToolExecuted += (role, tool, args, result) =>
{
    if (result is LlmToolImageResult shot && shot.Images.Count > 0)
    {
        _ = CoreAi.AskWithImageFollowUpAsync("Is the castle finished?", shot.Images[0], "SmartChat");
    }
};
```

`AskWithImageFollowUpAsync(prompt, AiAttachment, roleId)` sends the image as a separate one-shot user message (no
history, no tools) and returns `null` when vision is disabled. The string overload
`AskWithImageFollowUpAsync(prompt, resultJson, roleId)` and `CameraLlmTool.TryExtractImageContentFromResult`
handle only legacy result JSON that still carries a base64 `dataUri`; today's `camera_capture` result has
none, so they return `null` / `false` for it.
