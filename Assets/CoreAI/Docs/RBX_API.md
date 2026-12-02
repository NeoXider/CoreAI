# Roblox-style Lua API (Rbx API)

**This is the API a mod uses to create and control world objects.** It follows Roblox spelling and
idioms 1:1 on the covered surface, but the shipped implementation still has stubbed and absent members
([coverage](../../../Docs/CoreAIMods/ROBLOX_API_COVERAGE.md)); a script that relies on an uncovered member
needs a small adaptation rather than a rewrite. C# types use the `Rbx` prefix (assemblies
`CoreAI.RbxApi.*`, namespaces `CoreAI.Mods.Rbx.*`); the Lua-facing surface keeps the Roblox spelling
exactly.

> The classic low-level `coreai_world_spawn` / `coreai_world_change` / `coreai_world_destroy` build
> functions are **not registered in the default shipping composition** — `CoreAiModsInstaller` sets
> `RegisterWorldEditBuildBindings = false`, and calling one raises an actionable
> `LuaApiWithheldException` instead of silently doing nothing. Use this API instead. The read-only
> queries (`coreai_world_find`, `coreai_world_pos`, `coreai_world_exists`, ...) are unaffected and stay
> available at the `Read` tier. See [LUA_GAME_API.md](LUA_GAME_API.md) for that classic surface and the
> hosts that opt in.

## Capability

Every global below is available at `Read`; a capability set without `Read` gets none of them.
Creating and mutating needs the **`WorldEdit`** capability: `Instance` exists on every tier that
includes `Read`, but `Instance.new` without `WorldEdit` raises the capability error before it reads or
creates anything, and `camera_set_cframe` / `camera_follow` refuse such a caller too, so a mod never
sees "attempt to call a nil value".

## Globals

| Global                               | What it is                                                                                                                                                                                                   |
|--------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Instance`                           | `Instance.new(className)` — the object constructor (creating needs `WorldEdit`)                                                                                                                              |
| `game`                               | The DataModel: `game:GetService(name)`                                                                                                                                                                       |
| `workspace`                          | The world root; also `workspace.CurrentCamera`                                                                                                                                                               |
| `UserInputService`                   | Alias of `game:GetService("UserInputService")`                                                                                                                                                               |
| `Vector3`, `Vector2`                 | `.new(x, y, z)`, arithmetic, `.Magnitude`, `.Unit`                                                                                                                                                           |
| `CFrame`                             | `.new(...)`, `CFrame.lookAt(from, to)`, `*` composition                                                                                                                                                      |
| `Color3`                             | `.new(r, g, b)` (0..1), `Color3.fromRGB(r, g, b)` (0..255)                                                                                                                                                   |
| `UDim`, `UDim2`                      | Scale/offset pairs                                                                                                                                                                                           |
| `Random`                             | Seedable RNG                                                                                                                                                                                                 |
| `Enum`                               | `Enum.CameraType.Scriptable`, `Enum.KeyCode.A`, …                                                                                                                                                            |
| `TweenInfo`, `RaycastParams`         | `.new(...)` for `TweenService:Create` and `workspace:Raycast`                                                                                                                                                |
| `task`                               | `task.wait`, `task.spawn`, `task.defer`, `task.delay`, `task.cancel` (`spawn`/`defer`/`delay` also take a task handle back — see "Tasks and coroutines"); `task.synchronize`/`task.desynchronize` are no-ops |
| `wait`, `spawn`, `delay`             | Roblox's legacy scheduler globals                                                                                                                                                                            |
| `time`, `tick`                       | `time()` is scaled game time; `tick()` is deprecated (logs once per mod)                                                                                                                                     |
| `os`                                 | Luau's `os.time([dateTable])`, `os.clock()`, `os.date([format[, time]])` and `os.difftime(t2[, t1])` — the stock `os` library stays removed by the sandbox                                                   |
| `Ray`                                | `Ray.new(origin, direction)` with `Origin`, `Direction`, `Unit`, `ClosestPoint(point)` and `Distance(point)` (both expect a unit ray, as in the mirror)                                                      |
| `typeof`                             | Roblox type names: `"Instance"`, `"Vector3"`, `"CFrame"`, `"Ray"`, `"EnumItem"`, `"RBXScriptSignal"`, …                                                                                                      |
| `warn`                               | Like `print`, into the mod's log at `Warn` level (`get_mod_logs`)                                                                                                                                            |
| `script`                             | The running mod's own script instance (mods only, not one-off `execute_lua`)                                                                                                                                 |
| `camera_set_cframe`, `camera_follow` | CoreAI convenience shorthands for camera control (both fire the camera's `Changed`); in a world whose `Camera` a script destroyed they raise `BAD_ARGUMENT` before anything moves                            |

`NumberRange`, `NumberSequence`, `NumberSequenceKeypoint`, `ColorSequence` and `ColorSequenceKeypoint` are real (MVP17,
see [ParticleEmitter](#particleemitter)). Create a `BrickColor` for spawn teams with `BrickColor.new` from a
name, numeric code, `Color3`, or RGB components. `BrickColor.palette(0..127)` uses the Studio picker
order, and `BrickColor.random()` draws from that palette. `Rect`,
`PhysicalProperties`, `DateTime` and `shared` exist as **loud stubs**: any use raises
`NOT_IMPLEMENTED` with a workaround (`os.time()` or `workspace:GetServerTimeNow()`
for `DateTime`, `mods_export`/`mods_get` for `shared`)
instead of "attempt to index a nil value".

### Tasks and coroutines

`task.spawn`, `task.defer` and `task.delay` accept a function or a task handle that one of them
returned to the same mod, and `task.spawn(t) == t`. A parked task resumes, a deferred or delayed one
is rescheduled (its old slot never fires), and the running task may re-queue itself only through
`task.defer`/`task.delay`; a finished task, a task inside a scheduler wait, another mod's task and a
`coroutine.create` thread are refused with `BAD_ARGUMENT` (native threads stay outside the scheduler).
A native `coroutine.yield()` inside a task parks it until `task.spawn(t, ...)`, and
`coroutine.yield` returns those arguments; inside a signal handler, a `RemoteFunction` callback, a
legacy `spawn`/`delay` function or the main chunk it stops that thread with `CONTEXT_VIOLATION`,
because nothing could resume it. `task.wait`, `signal:Wait`, `WaitForChild` and a `RemoteFunction`
invoke inside a `coroutine.create` coroutine raise `CONTEXT_VIOLATION` instead of suspending the
wrong thread — run such code with `task.spawn`. `task.cancel` on a finished task does nothing;
handed a `coroutine.create` thread or a `coroutine.running()` value it raises `BAD_ARGUMENT` ("task.cancel
cannot cancel a coroutine.create thread or a coroutine.running() value …"): running code stops by returning.
The reverse is refused as well: `coroutine.resume` of a task, signal-handler or main-chunk thread (a
`coroutine.running()` value) returns `false` and "cannot resume a task or signal-handler thread with
coroutine.resume; …" without touching it — resume a parked task with `task.spawn(t)`.

A run nested inside another — a `coroutine.create` body under `coroutine.resume`, a thread `task.spawn`
runs at once, a `mods_call` export — gets its own budget or what the enclosing run has left, whichever is
smaller, for steps, time and memory alike; the steps it uses are charged back to every run it is nested
in, and when a lent limit runs out the whole chain ends, as uncatchably as the enclosing run itself would.
The enclosing run is the innermost run executing Lua when the nested one starts, whichever mod or
coroutine it belongs to (`LUA_SANDBOX_SECURITY.md`). A thread the scheduler resumes from its own frame
still gets its full budget. Yielding inside a library callback — a `__tostring` run by `tostring`,
`print`, `warn` or `string.format`, a `table.sort` comparator, `__pairs`/`__ipairs`, a `gsub` function or
`__index` — raises `attempt to yield across a C-call boundary`, as in Luau; yielding inside `pcall` works.
Calls from library functions back into Lua share one cap of 128 levels along a chain of nested runs
(`LuaCsSecureEnvironment.MaxCCallDepth`, Luau's `LUAI_MAXCCALLS`), weighted by the native stack they take:
a `pcall` or `xpcall` body opens one level; a `gsub` replacement function (two since 7.47.0), a `__tostring`
run by `tostring`, `print`, `warn` or `string.format`, a `table.sort` comparator, `__pairs`/`__ipairs`, a `gsub`
`__index`, `coroutine.resume`, a thread `task.spawn` runs at once and a guarded call that starts inside a
run (a `mods_call` export included) open two. So `pcall` nests 128 deep and `table.sort` or `tostring` 63,
and a resumed thread continues its resumer's count. The call past the cap raises `C stack overflow
(<function>: more than 128 levels of nested calls from library functions back into Lua)`, an ordinary
error: `pcall` returns it and `xpcall` hands it to its handler. Plain Lua recursion is not limited. The
cap keeps any mix of these calls under 512 KB of native stack on CoreCLR (about 1.35 MB on Mono, whose
frames are larger), which an IL2CPP or WebGL player cannot otherwise bound.

### How arguments and property writes convert

Both scripting surfaces — the Rbx API and the mod-core functions (`store_set`, `hooks_every`, …) — read
arguments and property writes by one rule set (`LuaCsValueMarshaller`), the one Luau's `luaL_check*`
functions and Roblox's property setters use, so a Roblox script runs here unchanged:

- A **string** parameter or property takes a number as the text `tostring` gives it: `part.Name = 5`,
  `player:Kick(42)`, `root:FindFirstChild(5)` (and `root[5]`) finds the child named `"5"`,
  `inst:SetAttribute(7, v)` sets `"7"`. A boolean, table, function or `nil` is refused.
- A **number** parameter or property takes a string that Luau's `tonumber` accepts — surrounding
  spaces, a sign, `.5`, `1e3`, hex `0x10` and hex floats `0x1p4`, `inf`, `nan`; `1e999` is infinity —
  and reads it up to an embedded NUL character, as Luau does (`"0.5\0junk"` is 0.5). `""`, `"abc"`,
  `"5x"` and a no-break space are refused. The member's own range check still applies (`TweenService:GetValue("inf", …)`
  is refused as a non-finite alpha).
- An **integer** parameter truncates toward zero (`Random:NextInteger(2.7, 2.7)` is 2, `"-2.7"` is -2);
  a number with no integer representation (NaN, `1e300`) is refused. A member keeps its own rule on
  top: `IntValue.Value` rounds half away from zero and refuses a value outside [-2^63, 2^63).
- A **boolean** parameter or property takes only `true` or `false` (an omitted optional one is `false`;
  `HttpService:GenerateGUID()` wraps in braces by default, as in Roblox). `part.Anchored = "true"`,
  `BoolValue.Value = 1`, `FindFirstChild(name, 0)` and `PostAsync(…, 1)` are refused.
- An **Enum** property or instance-method argument takes the `EnumItem`, its `Name` or its integer
  `Value`: `part.Material = "Wood"` or `512`, `part.Shape = "Cylinder"`,
  `UserInputService:IsKeyDown("E")`, `TweenService:GetValue(0.5, "Quad", "Out")`,
  `Humanoid:ChangeState("Jumping")`. Another enum's item, an unknown name, a numeric string, a fraction
  and an unknown value are refused with the value in the message (`Part.Material expects an
  Enum.Material item, got string "Plastik"`), and the property keeps its last value. Datatype members (`TweenInfo.new`
  easing, `CFrame` rotation orders, `RaycastParams.FilterType`) still take only the
  `EnumItem`, and `TweenService:Create` goals are not converted (Roblox refuses a type mismatch there).
- `Vector3` and `Vector2` arithmetic takes a numeric-string scalar (`Vector2.new(1, 2) * "2"`).

The rule table is pinned on both surfaces by `RuleTable_*` in
`Assets/CoreAIMods/Tests/EditMode/RbxApi/Acceptance/Mvp8ValueObjectsEditModeTests.cs`; the Full-tier
`unity_*` reflection surface converts by the same rules (`RuleTable_FullTierReflectedMembers_ConvertByTheSameRules`).
Known differences from Luau: the text a number becomes is this VM's `tostring` (`1E+21`, `Infinity`,
`NaN`, and 15 significant digits on Mono) where Luau prints `1e+21`, `inf`, `nan` and the shortest
round-trip digits, and the sandbox's own `tonumber` returns `nil` for `"inf"`, `"nan"` and hex floats,
which the argument conversion above accepts.

### Clocks

`time()` is scaled game time. `os.time()` is Unix seconds; `os.time({year = ..., month = ..., day =
...})` reads the table as UTC (`hour` defaults to 12, `min` and `sec` to 0, out-of-range fields carry
over, `isdst` is ignored), so every machine computes the same timestamp. As in Luau, a date before
1970-01-01 00:00:00 UTC returns `nil`, and a field that is not a number (nor a numeric string) counts
as missing — `{hour = true}` is noon, a non-number `year`, `month` or `day` is `BAD_ARGUMENT`.
`os.date` is UTC too, with or without the `"!"` prefix (DEV-110), so `os.time(os.date("*t", t))` is `t`
on every machine; it takes Luau's conversions (`%a %A %b %B %c %d %H %I %j %m %M %p %S %U %w %W %x %X %y
%Y %z %Z %%` in the C locale, `%c` as `Thu Nov 11 14:30:05 2026`) and `"*t"`, refuses any other
conversion ("invalid conversion specifier"), and returns `nil` for a moment before the epoch unless the
format starts with `"!"`. `os.difftime(t2, t1)` is `t2 - t1` in whole seconds. `os.clock()` is monotonic
elapsed time. `workspace:GetServerTimeNow()` is Unix seconds that the server and every client agree
on: where this process is the server clock (solo, host, dedicated server) it is the local clock, held
at its last reading if that clock steps back; on a client it is the local clock until the join
handshake, re-based once at the first synchronization, and from then on it never goes backwards — a
backward correction is absorbed by running at half speed. While the server's clock holds after a
backward step, a client's holds too: the server sends the value its own scripts read, with the hold.

## Classes

`Instance.new` accepts: **`Part`**, **`Folder`**, **`Model`**, **`ClickDetector`**, **`MaterialVariant`**,
**`RemoteEvent`**, **`UnreliableRemoteEvent`**, **`RemoteFunction`**, **`BindableEvent`**, **`BindableFunction`**,
**`Humanoid`**, **`Backpack`**, **`TextChatCommand`**, **`SelectionBox`**, **`Highlight`**, **`PointLight`**,
**`Sound`**, **`SoundGroup`**, **`ParticleEmitter`**, the
GUI classes of [Roblox GUI](#roblox-gui), and the value objects **`IntValue`**, **`NumberValue`**, **`StringValue`**,
**`BoolValue`**, **`ObjectValue`**, **`Vector3Value`**, **`CFrameValue`** and **`Color3Value`** (each with one
type-checked `Value`). `Camera` is not creatable — the world's one camera is
`workspace.CurrentCamera`. About ninety real Roblox classes CoreAI does not build yet (`WedgePart`,
`Weld`, `Attachment`, …) raise `NOT_IMPLEMENTED` from `Instance.new`, so a script
learns "not yet" rather than "no such class"; an unknown name still raises `BAD_ARGUMENT`.
The class ancestry (`Object` → `Instance` → `PVInstance` → `BasePart` → `FormFactorPart` → `Part`;
`Camera` is a `PVInstance`, so `GetPivot`/`PivotTo` work on it) is data-driven through `ClassCatalog`,
so `IsA` works the way it does in Roblox.

Services `game:GetService` returns as working instances: `Workspace`, `RunService`,
`UserInputService`, `Players`, `CollectionService`, `TweenService`, `Lighting`, `Debris`,
`HttpService`, `ReplicatedStorage`, `ServerStorage`, `ServerScriptService`, `StarterPlayer`, `StarterGui`,
`MaterialService`, `TextChatService` (its commands, see below), `ScriptContext`, `SoundService`
([below](#sound-soundgroup-and-soundservice)) and `DataStoreService`
([below](#datastoreservice-and-leaderstats); a DataModel the composition did not attach it to names the missing
attachment). `ContextActionService` (MVP7) is planned; `PathfindingService` and `MarketplaceService` are not planned.
They and twenty-six more real Roblox services (`Teams`,
`ReplicatedFirst`, `TeleportService`, `BadgeService`, …) resolve to loud placeholders whose first
member access raises `NOT_IMPLEMENTED` with a workaround, instead of the false `X is not a valid
Service name`; `GetService("")` is `UNKNOWN_SERVICE`. Two members of such placeholders work:
`GuiService:GetGuiInset()` and `ReplicatedFirst:RemoveDefaultLoadingScreen()`, which lifts the platform's default
loading screen (the WebGL page loader) exactly as Roblox removes its own.

The `manage_mods` startup result includes up to 24 `api_diagnostics` rows. Each row includes a source
line and either the runtime's workaround or the host's refusal reason. Failed startup locations refer
to the editable draft. The full result also includes the Lua startup error.
If the model's result budget requires a shorter reply, pass the returned `api_report` receipt as
`target` to `manage_mods diagnostics`. Use `from_line` and `line_count` to page through the retained rows.
Use `target=api` with the same `mod_id` to read the latest stored startup report for that mod.
When shown, `api_diagnostics_total` counts all findings from the scan, including duplicates and advisory
findings that have no startup diagnostic row.
Availability warnings for AI calls explain when the host has switched AI from Lua off or the mod needs
the `Ai` capability.

### Change notifications

`Instance.Changed(propertyName)` fires on every instance; a value object passes its new `Value`
instead, as in Roblox. `GetPropertyChangedSignal(name)` fires with no arguments. It refuses, with
`X is not a valid property name.` and a hint, an event, a method or a callback of the class, and a
typo — a name one edit away from a property CoreAI knows (a letter of the wrong case, a letter
missing, added, changed or swapped with its neighbour; an edit of a digit never counts, so
`Attachment0`/`Attachment1` stay distinct). Any other name is accepted: a bound or catalogued
property fires as described below, and a real Roblox property CoreAI does not model yet (`Humanoid.FloorMaterial`,
`Players.NumPlayers`) gets a signal that never fires, with one log note per
class and name (at most 64 per world, then one line saying the rest are suppressed). That signal is kept per
instance and is the same object for a name, as in Roblox, and `Destroy()` disconnects its connections. A name longer
than
100 characters is refused. Deviation: Roblox's deprecated lower-case aliases (`archivable`,
`className`, `maxHealth`, `userId`, `localPlayer`, `brickColor`, `focus`) are near misses of the
current names and are refused, with the current spelling in the hint. Writes
from a script, a tween or `PivotTo` fire both, only on a real change, and derived members fire too: a
`CFrame` write also reports `Position`, `Orientation` and `Rotation`. An equal assignment fires nothing,
and movement by the physics engine never fires them. `Workspace.Gravity`, the `Humanoid` numbers and
`Player.Character`/`DisplayName` notify the same way, and so do `ClickDetector.MaxActivationDistance`,
the `Players` settings (`CharacterAutoLoads`, `RespawnTime`, a host's `MaxPlayers` change),
`UserInputService.MouseBehavior`, every `MaterialVariant` property, `Tween.PlaybackState` (including a
tween dropped because its target was destroyed), `Humanoid.RootPart`, `Humanoid.Jump` (on entering and
leaving the jumping state) and `Humanoid.MoveDirection`, which is sampled once per `Heartbeat` and
reported when it moved by more than 0.01 (OURS: the motor derives it from a velocity that wobbles at a
steady walk; a start or a stop is always reported). `AncestryChanged(movedInstance, newParent)` fires
on every descendant of a moved instance. `game:IsLoaded()` is `true` and `game.Loaded` never fires,
because the world is loaded before any script runs.

### `ClickDetector` and `CollectionService`

`ClickDetector.MouseClick` fires with the player who clicked (`nil` only when the host can resolve no
local player). A detector parented to a part, or to a `Model` or `Folder` holding the clicked part,
answers the click, and of several the deepest one above the part wins. `MaxActivationDistance`
(default 32 studs) is measured from the clicking player's `HumanoidRootPart` to the nearest point of
the clicked part; without a character it falls back to the camera distance (OURS — Roblox has no
characterless clicker). A host that runs several local players names the one at this screen with
`LuaCsRbxApiBindings.LocalPlayerActorId`; otherwise the player whose character the camera follows,
or the only connected player, is the clicker. `MouseHoverEnter(player)` fires once when the pointer comes onto a
part the detector owns (within `MaxActivationDistance`), `MouseHoverLeave(player)` once when it leaves, moves out of
range or onto host UI; a detector nobody listens to is not tracked. While the mouse is locked to the centre (first
person) clicks and hovers are picked at the centre of the view, where the crosshair is, as Roblox's `Mouse.Hit` is.

`CollectionService.TagAdded`/`TagRemoved` fire when a tag enters use inside the DataModel (its first
holder in the tree) and when it leaves use (its last holder in the tree loses the tag, leaves the tree
or is destroyed); a tagged instance parented to `nil` — a pooled coin — counts for neither, and
`GetAllTags` lists only tags in use. The per-tag `GetInstanceAddedSignal`/`GetInstanceRemovedSignal`
fire per instance. When a tagged instance is destroyed, the removed-signal handlers — like
`ChildRemoved` and `DescendantRemoving` handlers — can still read it, as a `Destroying` handler can.
A new tag is at most 100 characters (`AddTag`, and the per-tag signal getters for a tag no instance
holds; OURS — Roblox states no limit, and 100 is its limit for `Name` and attribute names); a longer
tag stored by an older world still loads, reads and can be removed.

### Part properties

`Name`, `Parent`, `Position`, `CFrame`, `Size`, `Color`, `Material`, `MaterialVariant` (string, `""` for none),
`Orientation`, `Rotation`,
`Anchored`, `Transparency`, `CanCollide`, and `Shape` (`Ball`, `Block`, `Cylinder`, `Wedge`,
`CornerWedge` — each one materializes its own mesh). A `Part` materializes as a real GameObject as
soon as its `Parent` is set into the world.

`Position` keeps the part's rotation; `CFrame` sets position and rotation together; `Orientation`
(YXZ degrees) and `Rotation` (XYZ degrees) set the rotation and keep the position.

Writes are checked the way Roblox checks them: boolean properties accept only `true`/`false`, string
properties also accept a number (its `tostring` text), number properties also accept a numeric string,
and Enum properties (`Material`, `Shape`, `CameraType`, `MouseBehavior`, `MaterialVariant.BaseMaterial`)
also accept the item's Name (`part.Material = "Wood"`) or Value (`part.Material = 512`) — see "How
arguments and property writes convert". `Size` is clamped to [0.001, 2048] studs per axis, a NaN or
infinite `Position`/`Size`/`CFrame` is `BAD_ARGUMENT`, and a written `CFrame` is orthonormalized. A
wrong type reads `Part.Anchored expects a boolean, got string | fix: assign a boolean to Part.Anchored`,
and assigning a read-only property says it is read only. `BasePart:PivotTo` moves the part's descendants
with it. An unanchored part moved by physics reads its live body pose. Assigning
`workspace.CurrentCamera` raises `NOT_IMPLEMENTED`; drive the one camera through its `CFrame`.

A part parented under another part lives in a `"<Part> (children)"` container GameObject with no scale
or rotation of its own, so a nested part keeps its own size and does not join the parent's compound
collider. Only the Workspace subtree is active: `Lighting`, `Players`, the storage services and parts
directly under `game` materialize inactive, and the flag is recomputed on every re-parent. While a
`Destroying` or `AncestryChanged` handler runs, a destroyed part still reads its last property values (the most recent
2,048 destroyed parts are kept; older ones are forgotten).

### `RunService`: the frame loop

The modern Roblox frame events all fire, in the mirror's order, each carrying the frame delta:

| Event                          | When                                           | Legacy alias             |
|--------------------------------|------------------------------------------------|--------------------------|
| `PreAnimation(deltaTimeSim)`   | before the physics simulation, after rendering | —                        |
| `PreSimulation(deltaTimeSim)`  | before the physics simulation                  | `Stepped(runTime, step)` |
| `PostSimulation(deltaTimeSim)` | after the physics simulation                   | —                        |
| `Heartbeat(deltaTime)`         | after `PostSimulation`                         | —                        |
| `PreRender(deltaTimeRender)`   | before the frame is drawn                      | `RenderStepped(delta)`   |

The legacy aliases keep their legacy signatures — `Stepped` still takes `(runTime, step)` while its
replacement `PreSimulation` takes the delta alone — so a script migrating between them reads
different argument positions, exactly as in Roblox.

`PreRender` and `RenderStepped` are withheld on a process that draws nothing (a dedicated server).
Solo and host both render, so both keep firing: the gate is "does anything get drawn here", not
`IsClient` — CoreAI's solo process is the server *and* the renderer.

`RunService:BindToRenderStep`/`UnbindFromRenderStep` are loud stubs; connect `RenderStepped` (or
`PreRender`) instead.

### `SpawnLocation`

Create a `SpawnLocation` under `Workspace` and set its Part properties as usual. An enabled pad accepts every
player when `Neutral` is true. Otherwise its `TeamColor` must match `Player.TeamColor`. On each character
load, an eligible `Player.RespawnLocation` takes priority. Otherwise the runtime chooses uniformly among
eligible pads and places the character above the chosen pad. With no eligible pad, the character spawns above
the world origin.

Set `AllowTeamChangeOnTouch` to copy an enabled pad's `TeamColor` and `Neutral` onto a player whose character
touches it. Checkpoints work without a Lua touch listener and obey `CanTouch` and
`Workspace.TouchesUseCollisionGroups`. `Duration` defaults to 10 seconds and controls how long the spawned
character's `ForceField` protects
it from `Humanoid:TakeDamage()`. Set it to 0 to omit the field. The default Unity effect is a bubble, controlled
by `ForceField.Visible`, that follows `UpperTorso` on R15 and `Torso` on R6. Assigning `Humanoid.Health` bypasses
this protection. `Explosion` is a data stub, and its joint-breaking and ForceField interaction are open.
A neutral player exposes a white
`TeamColor` and a nil `Team`. Create `Team` instances under `game:GetService("Teams")` and set their
`TeamColor` to associate matching players. `Teams:GetTeams()` lists them. On join, the player joins the
least populated team with `AutoAssignable` enabled, or starts neutral when none is available.
`Team.PlayerAdded` and `Team.PlayerRemoved` report roster changes. Assigning the pad's `BrickColor`
changes its rendered `Color` independently of its `TeamColor`. World packages preserve the pad and its settings.
Existing plain Parts keep their class and the
default play-world template uses a neutral spawn pad with `Duration = 0`.

### `Players`

`Players.LocalPlayer` (the `Player` of the actor a mod was loaded for, as the bundled control script is;
nil for a mod the host loads, which is a server script), `PlayerAdded(player)`,
`PlayerRemoving(player, exitReason)`, `GetPlayers()`, `GetPlayerByUserId(userId)` and
`GetPlayerFromCharacter(character)` (the lookups see only live Players under `Players`), plus
`CharacterAutoLoads` (default true), `RespawnTime`
(default 5.0 seconds; a negative or non-finite value is refused at the assignment) and a read-only
`MaxPlayers` — assigning `MaxPlayers` from a mod is refused rather than silently ignored, because
the host owns the capacity.

While `CharacterAutoLoads` is true, a joining player gets a minimal character: a `Model` named after
the player holding a `Humanoid` and a `HumanoidRootPart`. `Player:LoadCharacterAsync()` builds or
replaces it and yields until the deferred `CharacterRemoving` / `CharacterAdded` handlers have run;
`Player:LoadCharacter()` is its deprecated alias. `Player.Character` is that model (assigning it
directly fires no signals, as in Roblox), and `Player:DistanceFromCharacter(point)` returns studs from
the root part, or `0` without a character. A character whose `Humanoid` dies is reloaded
`RespawnTime` seconds later while `CharacterAutoLoads` is still true. Avatar rigs, animation and
appearance loading are not modelled.

A `Player` cannot be destroyed or re-parented from Lua (use `Player:Kick()`; parenting things *into* a Player is
fine) and `player:Clone()` returns `nil`. `Player:Kick(message)` hands its message to the transport, which shows
it to the kicked client (the Mirror bridge sends it before the drop; the in-process loopback has no client to
show it to); the text is cut to 1,024 UTF-8 bytes at a whole character, `nil` leaves the transport's default
text, a number is kicked with the text `tostring` gives it (`Kick(42)` shows `42`), and any other non-string is
`BAD_ARGUMENT` before anything is kicked. A character `Model` is created with `Archivable = false`, as in
Roblox, so `character:Clone()` returns `nil` until a script sets `Archivable = true`. A `Player` destroyed from
host C# code runs the same leave teardown as a disconnect, once: the actor's slot is freed, `PlayerRemoving`
fires once (with a `nil` reason) and the character is unloaded. On a `Host` or `DedicatedServer` topology, an
actor the transport admitted before its `Player` existed is refused with `NOT_AUTHORITY` when the world has no
`Players.IdentitySource` or that source has no durable identity for the actor, instead of being handed a
session-counter `UserId` that another account could receive
later; local actors, solo and client worlds are unaffected. The Mirror provider sets the identity source for you
(`Assets/CoreAIMirror/README.md`). Two live players never share a `UserId`: the session counter skips a value a
transport-admitted account already holds, and an account whose durable `UserId` a player on the server already
holds is refused with `NOT_AUTHORITY` before anything is created.

`BasePart`'s network-ownership family (`SetNetworkOwner`, `GetNetworkOwner`,
`SetNetworkOwnershipAuto`, `GetNetworkOwnershipAuto`, `CanSetNetworkOwnership`) is a loud stub too:
the server simulates every part, and network ownership is not modelled.

### `DataStoreService` and `leaderstats`

`game:GetService("DataStoreService")` keeps data between sessions: `GetDataStore(name, scope = "global")`,
`GetGlobalDataStore()` and `GetRequestBudgetForRequestType(Enum.DataStoreRequestType.X)`, and on a store the
yielding `GetAsync`, `SetAsync(key, value, userIds?)`, `UpdateAsync(key, fn)` (a nil return cancels the write;
the function may not yield), `IncrementAsync(key, delta = 1)` and `RemoveAsync`, with a `DataStoreKeyInfo`
(`Version`, `CreatedTime`, `UpdatedTime`, `GetUserIds()`, `GetMetadata()`) as the second value. Every call
yields its thread and resumes it on a later scheduler step, works inside `pcall`, and fails with Roblox's code
inside the message (`102: Key name exceeds the 50 character limit.`, `104: Can't store function in DataStore.`,
`105: Serialized value exceeds 4MB limit.`, `302: SetAsync request dropped. Request was throttled but queue was
full.`). Stores are shared by every mod of the world, need the `Data` capability (part of `All`), and pace
requests like a Roblox server (60 + 40 per player a minute per request type, a queue of 30). The data lives in
`CoreAI/DataStores` under the storage root, one namespace per game (the mods store id) and per world id; it is
not part of a world package and `/undo` does not change it. A `leaderstats` folder under a Player shows the
player list at the top right (`StarterGui:SetCoreGuiEnabled(Enum.CoreGuiType.PlayerList, false)` hides it).
Ordered stores, versions, listing and the option objects raise `NOT_IMPLEMENTED` (MVP16). Limits, the
namespace rule, what a host configures and the deviations:
[DataStores/README.md](../../CoreAIMods/Runtime/RbxApi/Instances/DataStores/README.md).

### `Humanoid`

`Instance.new("Humanoid")` gives a character `Health` (clamped to `[0, MaxHealth]`, default 100),
`MaxHealth`, `WalkSpeed` (16 studs/s), `JumpPower` (50), `JumpHeight` (7.2 studs), `UseJumpPower`
(true), read-only `MoveDirection` and `RootPart`, plus `TakeDamage(amount)` (negative heals),
`MoveTo(location)`, `GetState()` and `Humanoid.Jump = true`. Signals: `Died` (once — a dead humanoid
stays dead), `HealthChanged`, `MoveToFinished(reached)`, `Running`, `Jumping`, `FreeFalling`,
`StateChanged(old, new)`. `MoveTo` arrives within about one stud on the ground plane (height is
ignored) and reports `MoveToFinished(false)` after **eight seconds of scaled time**, so a paused world
never times a walk out.

`MoveTo` also ends with `MoveToFinished(false)` when a script moves the humanoid's `HumanoidRootPart`
— a `CFrame`, `Position`, `Orientation` or `Rotation` write, or a `PivotTo` that carries it — or a
tween changes that part's `CFrame`, as the mirror documents ("a script changes the CFrame"). A
`Humanoid:Clone()` keeps `MaxHealth`, `Health`, `WalkSpeed`, `JumpPower`, `JumpHeight`,
`UseJumpPower` and `DisplayName`; the clone of a dead humanoid keeps `Health = 0` and dies (firing its
own `Died`) on its first Heartbeat inside the Workspace.

`Died` fires only inside the Workspace: a humanoid at 0 health outside it dies on its first Heartbeat
after entering. `JumpPower` is clamped to [0, 1000]. `MaxHealth = math.huge` is accepted and stored as
the largest finite number (so the world stays savable) — `Health == math.huge` is then false, compare
with `MaxHealth` — `TakeDamage(math.huge)` kills, and NaN is refused. Property writes fire `Changed` and
`GetPropertyChangedSignal`. `TakeDamage`, `MoveTo` and `ChangeState` need `WorldEdit`, write authority
over that humanoid and a mutation envelope, exactly like `Health =`: one actor's mod cannot kill
or steer another actor's character, so player-versus-player damage has to go through server-side code.

Movement is done by a motor behind `IRbxCharacterMotor`: CoreAI ships `UnityRbxCharacterMotor`, and
a host that prefers its own controller implements the interface without changing anything a script
sees — see `Docs/CoreAIMods/CHARACTER_MOTOR_BRIDGE.md`. Composition wires the motor for you when
the scene has an `RbxWorldHost`: every Humanoid whose root part has a body gets a real motor. A
Humanoid with no body — a headless world, storage-only trees, a root part not yet materialized —
keeps the null motor and does not move, and `MoveTo` then reports arrival immediately because the
null motor's position never changes. `Enum.HumanoidStateType` ships its full Roblox item set, but the state machine only
enters
`Running`, `Jumping`, `Freefall`, `Landed`, `Flying` and `Dead`; `ChangeState` accepts `Jumping`,
`Flying` and `Freefall` (which ends a flight) and says so loudly otherwise. Seats, ragdoll, swimming,
climbing, accessories and animation raise the loud stub — they need a character rig CoreAI does not model.

`Humanoid:Move(direction, relativeToCamera)` walks along a direction until it is called again;
with `relativeToCamera` the direction is read in the camera's frame flattened to the ground, so
`Vector3.new(0, 0, -1)` walks where the camera looks. Its length is capped at 1. A non-zero `Move`
ends a `MoveTo` in progress with `MoveToFinished(false)` (OURS: player input overrides a scripted
walk); a zero `Move` leaves it running. Host motors that predate `Move` still answer it through
`MoveTo`. `ChangeState(Enum.HumanoidStateType.Flying)` enters free flight: no gravity, and `Move` keeps
its vertical part (a DEV candidate — Roblox lists the state but gives it no locomotion). A motor that
cannot fly refuses with `BAD_ARGUMENT`. Noclip during flight is a framework switch (`RbxHumanoid.Noclip`, off by
default), not a Lua member.

**Default controls.** The bundled, active `coreai_player_controls` mod is the counterpart of Roblox's
PlayerModule controls: WASD or the arrow keys (or the gamepad left thumbstick, dead zone 0.2, or the
D-pad) call `Humanoid:Move(dir, true)`,
Space or gamepad A jumps, a double-tapped jump (within 0.3 s) toggles flight, and while flying Space
rises and Left Shift descends. It ignores input whose `gameProcessedEvent` is `true`. A game turns it
off with `StarterPlayer.DevComputerMovementMode = Enum.DevComputerMovementMode.Scriptable` (live; set
it from Lua or on the `RbxStarterPlayer` instance from C#), or unloads the mod and ships its own.
`StarterPlayer` also carries `CameraMode`, `CameraMaxZoomDistance` (128) and `CameraMinZoomDistance`
(0.5) with the mirror's defaults; each `Player` copies them when it joins and the default camera reads
the player's copy (see "The camera").

**Input focus and the pointer.** `gameProcessedEvent` is `true` for keys while CoreAI UI (the chat
panel, the Hub, any surface reporting to `ICoreAiUiFocus`) has text focus, and for mouse input while
the pointer is over it. A host game's own UI claims input through `RbxWorldHost.InputFocus`.
`UserInputService.MouseBehavior` locks the host cursor through a replaceable cursor port (`LockCurrentPosition`
recentres it — Unity cannot lock in place, a DEV candidate; on WebGL the
browser applies the lock on the next click), `GetMouseDelta()` answers the last frame's device delta
in pixels only while the pointer is locked, scaled by `MouseDeltaSensitivity` (0..10, default 1), and
the wheel fires `InputChanged` with `UserInputType.MouseWheel` and the direction in `Position.Z`.
The gamepad thumbsticks fire `InputChanged` with `KeyCode.Thumbstick1`/`Thumbstick2`,
`UserInputType.Gamepad1` and the stick in `Position` (each axis in [-1, 1], y up) whenever they move.
`TextBoxFocused(textBox)` and `TextBoxFocusReleased(textBox)` fire when a GUI `TextBox` (see
[Roblox GUI](#roblox-gui)) takes and returns the keyboard, with that box as the argument (nil for a box destroyed
while it had the keyboard), on the next input step; `GetFocusedTextBox()` returns the box while it holds the
keyboard. CoreAI's own text fields (the chat, the Hub) fire the same two signals with `nil`, and
`GetFocusedTextBox()` stays `nil` for them, because they are not script-visible `TextBox`es (DEV-24): branch on
`gameProcessedEvent` to know the player is typing there.

**Passive regeneration is not built in**, exactly as in Roblox: the mirror inserts a regeneration *script* into
humanoids and documents disabling it with an empty `Script` named `Health`, so
regeneration belongs to the character template rather than the class.

### The camera

`workspace.CurrentCamera` is the world's one camera. With `CameraType = Enum.CameraType.Custom` (the
default) the **default camera** runs every rendered frame, the counterpart of Roblox's PlayerModule
camera: it orbits `CameraSubject` — by default the local character's `Humanoid` (its head, 1.5 studs
above the root part), and `camera.CameraSubject` reads that Humanoid until a script assigns another
subject (a `Humanoid` or a `BasePart`). The mouse turns it while the pointer is locked or while the
right button is held (the camera asks for `MouseBehavior.LockCurrentPosition` while you drag), the right
thumbstick turns it too, and the pitch stops at ±80°. The wheel zooms on the PlayerModule curve (12.5
studs to start), clamped to the local `Player.CameraMinZoomDistance`/`CameraMaxZoomDistance`; below one
stud it snaps to first person (0.5 studs) and locks the pointer to the centre, and
`Player.CameraMode = Enum.CameraMode.LockFirstPerson` holds first person. A wall between the subject and
the camera pulls the camera in front of it (the subject's own character, non-colliding parts and parts
at least 95% transparent never block it) without changing the zoom you chose. While the chat or the Hub
holds the input the camera neither turns nor zooms and frees the pointer; with the pointer over a panel
the wheel and the right button belong to the panel. In first person a free pointer (a browser that let go of
the lock on Escape) over a panel stays free and turns nothing, so a click on a button there reaches it: a
browser grants the lock only on a click, and a lock asked for over a button would take that click away.

**First person hides your own character, on this machine only.** `BasePart.LocalTransparencyModifier`
(default 0) is a local multiplier on `Transparency`: the part is drawn at
`1 - (1 - Transparency) * (1 - LocalTransparencyModifier)`, and at 1 it is not drawn at all (no shadow either),
while `Transparency` still reads what scripts set. It is never replicated, saved or undone, and a clone starts at
0 (BasePart.yaml tags it Hidden and NotReplicated); reads are ungated, a write needs WorldEdit and a non-finite
value is `BAD_ARGUMENT`. The default camera drives it on the local character as the PlayerModule's
TransparencyController does: every part of the character outside a `Tool` is hidden within 0.5 studs of the
camera's focus (first person), fades from 1 to 0.5 out to 1.25 studs and is drawn beyond that; a fade moves at
most 2.8 per second, while entering and leaving first person happen at once. Other characters are never touched,
and a character the camera leaves goes back to 0. Deviation: a part added to the character while the value holds
keeps its own modifier until the value or the character changes; the PlayerModule watches `DescendantAdded`
(DEV-83).

`CameraType = Enum.CameraType.Scriptable` hands the camera to scripts: the default camera stops and
`camera.CFrame` stays where a script puts it, exactly as in Roblox. In `Custom`, a `CFrame` written by a
script is overwritten on the next frame while there is a subject. Other `CameraType` values leave the
camera to scripts as well (a DEV candidate: only `Custom` and `Scriptable` have behaviour). A world with
no local character leaves the camera where it is. The default camera is a replaceable block: a host
assigns its own `IRbxCameraModule` to `LuaCsRbxApiBindings.CameraModule`, tunes the default one through
`RbxCameraModuleOptions`, or assigns `null` to switch it off.

`camera.FieldOfView` is the vertical field of view in degrees (default 70, clamped to [1, 120]) and
drives the host camera's lens (it is tweenable through the same lens; a host rig without one refuses the
tween at `Create`); `camera.ViewportSize` is read-only and reports the rendered viewport in
pixels (`(1, 1)` when the host camera has none). `camera:ViewportPointToRay(x, y, depth)` and
`camera:ScreenPointToRay(x, y, depth)` return a unit `Ray` through a pixel (top-left origin) whose origin
sits `depth` studs in front of the camera, and `camera:WorldToViewportPoint(point)` /
`camera:WorldToScreenPoint(point)` return the pixel position with the depth in `Z`, plus whether the
point is on screen (no raycast). CoreAI draws no top bar, so the screen and viewport variants agree.
The ray through `ViewportSize / 2` matches `camera.CFrame.LookVector`. `FieldOfViewMode`,
`DiagonalFieldOfView`, `MaxAxisFieldOfView`, `NearPlaneZ` and `Focus` stay loud stubs.

### `Lighting`: day and night

The day-cycle slice of P9, with Roblox's names and the class defaults of the API dump:

| Member                                                     | Default                   | Notes                                                                                         |
|------------------------------------------------------------|---------------------------|-----------------------------------------------------------------------------------------------|
| `ClockTime`                                                | 14                        | hours; any finite number wraps into [0, 24)                                                   |
| `TimeOfDay`                                                | `"14:00:00"`              | the same clock as text; accepts `"H"`, `"H:M"`, `"H:M:S"`; a malformed time is `BAD_ARGUMENT` |
| `GetMinutesAfterMidnight()` / `SetMinutesAfterMidnight(m)` | 840                       | minutes into the day; past 1,440 lands in the next day                                        |
| `GeographicLatitude`                                       | 41.7332993                | degrees north                                                                                 |
| `Brightness`                                               | 1                         | the sun's intensity                                                                           |
| `Ambient` / `OutdoorAmbient`                               | (0.5, 0.5, 0.5)           | the sky-occluded hue and the outdoor hue                                                      |
| `EnvironmentDiffuseScale`                                  | 1 in a new world (DEV-93) | the sky's share of the ambient; clamped to [0, 1]                                             |
| `EnvironmentSpecularScale`                                 | 1 in a new world (DEV-93) | the sky's share of the reflections on smooth and metal surfaces; clamped to [0, 1]            |
| `FogStart`                                                 | 0                         | depth from the camera, in studs, where the fog begins                                         |
| `FogEnd`                                                   | 100000                    | depth, in studs, where the fog is fully opaque; at 100000 a world shows no fog                |
| `FogColor`                                                 | (0.75, 0.75, 0.75)        | the fog's hue                                                                                 |
| `GetSunDirection()`                                        |                           | unit `Vector3` towards the sun, below the horizon at night                                    |
| `LightingChanged(skyChanged)`                              |                           | fires once per real change with `false`, except a fog change (as in Roblox)                   |

A real change fires `Changed`, `GetPropertyChangedSignal` (a `ClockTime` change fires `TimeOfDay`'s too) and
`LightingChanged`; an equal write fires nothing. The three fog properties fire `Changed` and their property
signal but not `LightingChanged`: the mirror names them as that event's exceptions. Writes need WorldEdit; a
non-finite value is `BAD_ARGUMENT`. The mirror states no range for the fog distances, so any finite number is
kept as set (a value past the float range saturates at it) and `FogStart` may exceed `FogEnd`. `ClockTime`, the
colours, the two environment scales and the fog distances are tweenable, and all of them are saved with the
world. At 0 both environment scales leave only `Ambient` and no sky reflections, which is how a cave or a
cellar reads dark: tween them down when the player goes below ground.

The sun model: solar noon at 12:00, 15 degrees an hour, the observer at `GeographicLatitude`, and the sun on
the celestial equator, so it rises due east (+X) at 06:00 and sets due west at 18:00 at every latitude. The
mirror does not document Roblox's own model (DEV candidate P9-f).

Lua never touches an engine type: the state goes to a replaceable `IRbxLightingSink`
(`RbxLighting.AttachSink`). `RbxWorldHost` attaches the Unity default, `UnityRbxLightingSink`, which points
the scene's sun light along `GetSunDirection`, sets its intensity to `Brightness` times daylight (a smooth
step from -6 to +6 degrees of elevation; the light is switched off below), makes it `RenderSettings.sun` so
the sky follows, and sets a trilight ambient: sky and equator blend from `OutdoorAmbient` scaled by daylight (down to
15% at night) at `EnvironmentDiffuseScale` 1 towards `Ambient` at 0, ground from `Ambient` (DEV
candidates P9-a and P9-g); `EnvironmentSpecularScale` multiplies the default look's sky reflections (its sky
reflection probe and the environment reflection intensity). The sink also receives `FogStart`, `FogEnd` and
`FogColor` in `RbxLightingState`; a world that never set them carries the defaults
(`RbxLightingMapping.IsFogAtDefaults`), and the host look keeps its own haze then. Once any of them differs, the
sink draws linear fog from `FogStart` to `FogEnd` (studs through `RbxSpace`) in `FogColor` and claims the fog
from the look (`LookAmbientOwnership.ClaimFog`); back at the defaults it puts the scene's fog back and the look's
haze returns. Until a script, a tween or a
saved world sets a Lighting property, nothing is applied and the host scene keeps its authored lighting; switch
the sink off with **Drive Scene Lighting** on `RbxWorldHost`. The rest of P9 (`ColorShift_*`, exposure, shadows, the
moon,
`Sky`, `Atmosphere`, the post effects, `SpotLight`, `SurfaceLight`) are loud stubs planned for P9;
`LightingStyle`, `PrioritizeLightingQuality` and `Technology` are `RobloxScriptSecurity` and unsupported.

### `BindableEvent` and `BindableFunction`

They work as in Roblox and are how mods talk to each other on one side (instead of workspace attributes):
`BindableEvent:Fire(...)` never yields and queues `Event` for every handler (deferred, like every signal);
`BindableFunction:Invoke(...)` yields until the `OnInvoke` callback returns and resumes with its results. The
callback runs on the thread and budget of the mod that assigned it, its error is raised in the invoker, and an
`Invoke` made while no callback is set waits until one is assigned (no timeout, as in Roblox; the waiting call
goes with its mod). `OnInvoke` is write-only (reading it raises), and a callback goes away with its mod's
unload and is put back by a failed reload, like `OnServerInvoke`.

Arguments and results are copied as a `RemoteEvent` copies them: tables are new tables without their
metatable, non-string dictionary keys become strings (an Instance key its `Name`), Instances, datatypes and
EnumItems arrive as themselves, and functions arrive as nil. Deviations (DEV candidates): a table that mixes
array and dictionary keys, or a cyclic one, raises `BAD_ARGUMENT` at the call (Roblox drops elements
silently), a copy over 64 KiB raises `PAYLOAD_TOO_LARGE`, and a function is always nil, also at the top level (the
mirror's bindable guide does not say what Roblox hands over; a mod's closure would otherwise run on
another mod's budget, even after its own unload).

### `TextChatService` and `TextChatCommand`: chat commands

`game:GetService("TextChatService")` is a real service, and its commands work as in Roblox. A `TextChatCommand`
anywhere below it (directly or in a `Folder`) that is `Enabled` (default true) and has a `PrimaryAlias`
(`"/time"`; the leading slash is optional) is a command of the in-world chat, together with its `SecondaryAlias`.
When the player sends a line that starts with an alias (`/time night`), `Triggered(textSource, unfilteredText)`
fires with the sender's `TextSource` (its `UserId`; `Players:GetPlayerByUserId` finds the player) and the whole
line, and the line never reaches the model. A command lives as long as its instance: it goes away with its mod,
a reload adds it again, and `Enabled = false` or moving it out of `TextChatService` removes it.
`AutocompleteVisible` (true) is recorded, `ChatVersion` is always `Enum.ChatVersion.TextChatService`, and a
world-owned command is saved with the world. A world without the in-world chat (a dedicated server, a headless
tool) keeps the commands and never triggers them. The chat is reached through the engine-free
`IRbxChatCommandSink`, which `ChatCommandRegistrySink` implements over the chat's `IChatCommandRegistry`.

Deviations (DEV candidates): an alias the chat already answers, one of the game's own commands (`/undo`,
`/fly`, ...) or another command's, stays with its first owner: a command whose `PrimaryAlias` is taken is not
added at all, its secondary alias included, the world log says so once, and it is added once a `TextChatCommand`
that held the alias goes away; a taken `SecondaryAlias` alone is dropped and the primary still works (DEV-84).
`CreateDefaultCommands` is recorded and no `TextChatCommands` folder of default commands is made; CoreAI's own
chat commands take that part (DEV-85). There are no `TextChannel`s, so a `TextSource` has no parent (DEV-86).
The messaging half (`TextChannels`, `SendAsync`, `DisplaySystemMessage`, `MessageReceived`,
`OnIncomingMessage`, bubbles) raises `NOT_IMPLEMENTED`, planned for P2; the legacy `Chat` service is
unsupported.

### `SelectionBox`

`Instance.new("SelectionBox")` (a `GuiBase3d` and an `InstanceAdornment`; drawn in the world, so it needs no
`Ui` capability) draws the edges of its `Adornee`'s box `LineThickness` studs thick (default 0.15) in `Color3`
(default RGB 13, 105, 172) at `Transparency`, and fills the faces in `SurfaceColor3` while
`SurfaceTransparency` (default 1) is below 1. It is drawn while `Visible`, while it sits in the Workspace or in a
`PlayerGui`, and while its `Adornee`, a `BasePart` or a `Model` (the box around all its parts), is in the
Workspace; it follows the adornee every frame, is never hit by a ray, never collides and takes no clicks. Its
number and `Color3` properties are tweenable, and a world-owned box is saved with the world (the adornee by id).
Drawing goes through the replaceable `IRbxSelectionBoxBackend`: `RbxSelectionBoxReconciler` keeps the boxes, and
`RbxWorldHost` ticks it in `LateUpdate` with `UnityRbxSelectionBoxBackend` (twelve unlit edge boxes and a face
box, no colliders). Deviation (DEV candidate): the box around a `Model` is aligned to the world axes (DEV-87).

### `Highlight`

`Instance.new("Highlight")` (an `Instance`, no `Ui` capability) outlines the silhouette of its object in
`OutlineColor` (default white) at `OutlineTransparency` (default 0) and tints it with `FillColor` (default red) at
`FillTransparency` (default 0.5). The object is `Adornee`, or the Highlight's parent while `Adornee` is nil, as in
Roblox; a `Model` (or any instance) is drawn as all of the parts below it, one silhouette. `DepthMode`
(`Enum.HighlightDepthMode`, default `AlwaysOnTop`) draws it through walls, `Occluded` hides it behind them;
`Enabled` switches it. It is drawn while it sits in the Workspace or a `PlayerGui` and its object is in the
Workspace, from the frame after a change; as in Roblox, at most 255 Highlights draw at once (every live one takes a
slot in creation order, a disabled one too). A world-owned Highlight is saved with the world (the adornee by id).
Drawing goes through the replaceable `IRbxHighlightBackend`: `RbxHighlightReconciler` keeps them and `RbxWorldHost`
ticks it in `LateUpdate` with `UnityRbxHighlightBackend`, which draws each part's own mesh twice with
`Graphics.RenderMesh` and the `CoreAI/Rbx/Highlight` stencil shader (a tinted fill, then the mesh grown by three
screen pixels outside the fill: the ring). Where that shader is not supported, or with **Highlight Wireframe** on the
world host, it draws twelve edges of each part's box in the outline colour instead. No object, no collider: rays,
clicks and the camera never stop on it.

### Roblox GUI

`ScreenGui`, `Frame`, `TextLabel`, `TextButton`, `TextBox`, `ImageLabel`, `ImageButton`, `ScrollingFrame`,
`UICorner`, `UIPadding`, `UIStroke`, `UIScale`, `UIListLayout`, `UIGridLayout`, `UIAspectRatioConstraint` and
`UISizeConstraint` are creatable and work as in Roblox: the properties, defaults (`Full-API-Dump.json`), enums,
layout and signals (`MouseButton1Click`, `Activated(input, clickCount)`, `MouseEnter`/`MouseLeave(x, y)`,
`TextBox.Focused`/`FocusLost(enterPressed, input)`, `CaptureFocus`/`ReleaseFocus`/`IsFocused`,
`GetPropertyChangedSignal`) of the mirror, with `AbsolutePosition`/`AbsoluteSize`/`AbsoluteRotation` read from
the real layout at once. `StarterGui` and `PlayerGui` are real; TweenService tweens UDim2, Color3 and number
properties. Creating a GUI object needs the `Ui` capability. They draw through the same runtime UI host as
`UxmlService` screens and share its per-mod
budgets: [RUNTIME_UI.md](../../CoreAiUnity/Docs/RUNTIME_UI.md#the-roblox-gui-entrance).

Deviations (each a DEV candidate):

- **Whose GUI is drawn.** The `PlayerGui` of the player at this screen. A mod loaded as that player's actor
  reaches it through `Players.LocalPlayer`; a mod the host loads reads `LocalPlayer` as nil (it is a server
  script) and reaches the same `PlayerGui` through `Players:GetPlayers()` / `PlayerAdded`, or uses `StarterGui`.
- **StarterGui.** Copied into `PlayerGui` when the character spawns; `ResetOnSpawn = false` is copied once and
  kept. Because a mod loads into a running session and does not re-run on respawn: a respawn replaces only the
  copies (a ScreenGui a script parented into `PlayerGui` stays); a child added after the spawn is copied on the
  next frame; destroying an original removes its copies (a hot reload leaves one copy, not two). Scripts are
  not copied (a CoreAI script is a mod). `SetCoreGuiEnabled`/`GetCoreGuiEnabled` are recorded per
  `Enum.CoreGuiType`; of the core GUI only `PlayerList` is drawn (the leaderstats list,
  [below](#datastoreservice-and-leaderstats)), and there is no top bar, so the GUI inset is always zero.
- **Text.** Every font family draws in the host font, bold or italic by the font's name. `TextBounds` is the
  size of the text as the host measures it (wrapped at the box, less its `UIPadding`, when `TextWrapped`), and
  `AutomaticSize` grows a text object to its text, so a wrapped label in a `UIListLayout` takes the height of its
  lines. Where the host has no measurement (a `TextBox`, the first frame of a new text) an estimate stands in, and
  a new text may change its size once on the next frame (DEV-74). `TextScaled` estimates the size from the box
  and the character count; `TextFits` raises `NOT_IMPLEMENTED`; `TextService:GetTextSize` is not built.
  `RichText` draws the host's tags (`<b> <i> <u> <s>`), not Roblox's `<font ...>` or `<stroke>`.
- **Images.** `Image` is a URL or path the host loads; `rbxassetid://` ids are never downloaded and draw
  nothing. Nine-slice (`SliceCenter`) and `UIGradient` are not drawn; `HoverImage`/`PressedImage` are recorded.
- **Stacking.** `ZIndexBehavior.Global` is recorded and drawn as `Sibling` (elements nest like the instances).
- **Scrolling.** A `ScrollingFrame` scrolls with the wheel, a touch drag and its scroll bar within its canvas, and
  `CanvasPosition` follows the player: its signal fires, and the player's scrolling is never charged to the
  write budget (a script's write is). `ScrollingEnabled = false` and `ScrollingDirection` stop the player on an
  axis, never a script; a script's `CanvasPosition` moves the canvas even when no bar is drawn (DEV-92).
  `CanvasPosition` is kept between 0 and `AbsoluteCanvasSize - AbsoluteWindowSize` at the next layout (DEV-91),
  and `AbsoluteCanvasSize` is never smaller than the window (DEV-90). `AutomaticCanvasSize` grows the canvas to
  the children (a layout's `AbsoluteContentSize`) plus `UIPadding`, already on the first frame. The bars are flat
  bars of `ScrollBarImageColor3` at `1 - ScrollBarImageTransparency`, `ScrollBarThickness` wide (0 draws none),
  without arrow buttons, drawn over the canvas unless `VerticalScrollBarInset`/`HorizontalScrollBarInset` take
  their strip from the window (`ScrollBar` while the bar shows, `Always` always), with the vertical bar on the side
  `VerticalScrollBarPosition` names; `TopImage`/`MidImage`/`BottomImage` and their `*Content` twins raise
  `NOT_IMPLEMENTED` (DEV-88). `ElasticBehavior` raises `NOT_IMPLEMENTED` too: the canvas always stops at its
  ends (DEV-89). `GetScrollVelocity`/`ResetScrollVelocity` are backlog stubs.
- **Input.** A GUI object whose `MouseEnter`/`MouseLeave` a script listens to takes the pointer, so input over
  it is `gameProcessed` as over an `Active` one. A focused `TextBox` is what `UserInputService.TextBoxFocused`
  and `TextBoxFocusReleased` pass and `GetFocusedTextBox()` returns (see "Input focus and the pointer").
- **Not yet.** `InputBegan/InputChanged/InputEnded`, `MouseMoved`, the wheel, `MouseButton1Down/Up`,
  `MouseButton2*`, `SecondaryActivated`, the Touch signals and `TweenPosition`/`TweenSize`/`TweenSizeAndPosition`
  raise `NOT_IMPLEMENTED` (planned MVP15); gamepad selection, `BillboardGui`, `SurfaceGui`, `ViewportFrame`,
  `VideoFrame` and `CanvasGroup` are backlog.

### `PointLight`

`Instance.new("PointLight")` (an `IsA("Light")`; `Light` itself is not creatable) has `Brightness` (1),
`Color` (white), `Enabled` (true), `Shadows` (false) and `Range` in studs (8, held to [0, 60]: the dump's
`ExtendLightRangeTo120` flag names the 60-stud cap). It lights while it is the direct child of a `BasePart` in
the Workspace (PointLight.yaml); anywhere else it gives no light. `RbxWorldHost` draws each one as a Unity
point light on a child of the part's GameObject (`UnityRbxLightBackend`, replaceable through
`IRbxLightBackend`), reconciled once a frame by `RbxLightReconciler`. The light budget keeps the nearest
lights to the camera on: 64 on desktop (the PC renderer is Forward+, clustered per tile, so no per-object cap
applies), 8 in a WebGL player (the Mobile renderer is plain Forward). Plain Forward also caps the lights per object:
the pipeline asset's `m_AdditionalLightsPerObjectLimit` (`Assets/Settings/Mobile_RPAsset.asset`) is the source of
truth for that number. When the budget switches
lights off, the world log says so once, with the counts. `Brightness`, `Color` and `Range` are tweenable.

### `Sound`, `SoundGroup` and `SoundService`

```lua
local SoundService = game:GetService("SoundService")
print(table.concat(SoundService:GetSoundIds(), ", "))  -- the sounds this game ships

local coin = Instance.new("Sound")
coin.SoundId = "coin"            -- a key from GetSoundIds(), or a path under a Resources folder
coin.Parent = workspace.Coin     -- in a part: heard from the part; anywhere else in game: heard everywhere
if not coin.IsLoaded then coin.Loaded:Wait() end
coin:Play()
coin.Ended:Wait()
```

`Instance.new("Sound")` has the dump's defaults: `SoundId` empty, `Volume` 0.5 (held to [0, 10]), `Looped` false,
`PlaybackSpeed` 1, `TimePosition` 0, `TimeLength` 0 until loaded, `Playing` false, read-only `IsPlaying`, `IsPaused`
and `IsLoaded`, `RollOffMinDistance` 10, `RollOffMaxDistance` 10000, `RollOffMode` `Inverse`, `PlayOnRemove` false and
`SoundGroup` nil. `Play()` starts from the last `TimePosition` a script set (0 if none) and fires `Played`; `Stop()`
returns to 0 and fires `Stopped`; `Pause()`/`Resume()` keep the playhead and fire `Paused`/`Resumed`; writing
`Playing` continues or holds without either event. A sound that is not looped stops at its end, returns to 0 and
fires `Ended`; a looped one fires `DidLoop(soundId, timesLooped)` and never `Ended`. Every event passes the
`SoundId`. Destroying a playing sound silences it and fires no `Stopped`; with `PlayOnRemove` a destroyed or
unparented sound plays once more as a copy. `SoundService:PlayLocalSound(sound)` plays a once-only copy (never
looped) and leaves the original alone. A `SoundGroup` multiplies the volume of each sound whose `SoundGroup` is
set to it. `Volume`, `PlaybackSpeed`, `TimePosition` and the roll-off distances are tweenable (fade out with
`TweenService:Create(sound, TweenInfo.new(1), {Volume = 0})`).

Where a sound comes from (DEV-134): `SoundId` names a key the game registered (`RbxWorldHost.Sounds.Register(key,
clip)` or `RbxWorldHost.RegisterSound`) or a path under a `Resources` folder without its extension (`"Sounds/click"`).
CoreAI ships no sounds and downloads nothing: a `rbxassetid://` id loads only if the game
registered that exact id. An id that loads nothing behaves as a failed Roblox load (`IsLoaded` stays false,
`TimeLength` 0, `Loaded` never fires) and the mod log says so once per id, with the fix. `GetSoundIds()` (a CoreAI
extension, DEV-133) lists the registered keys. A sound outside `game` (parent nil) neither loads nor plays, and the
mod is told once.

When a sound is heard (DEV-135, DEV-136): the clock is the game's, so `TimePosition`, `DidLoop` and `Ended` keep
time whether or not anything is heard. In a WebGL page the browser keeps audio off until the player's first click
or key press: until then sounds play silently on their timelines, and afterwards each one is heard from where its
clock is. `RbxWorldHost` plays the sounds through pooled `AudioSource`s (`UnityRbxAudioBackend`, replaceable through
`IRbxAudioBackend`), reconciled once a frame by `RbxSoundReconciler`: a sound whose parent is a part in the
Workspace is heard from that part with the `RollOffMode` curve against the camera; any other sound is heard
everywhere at its volume. The loudest 32 sounds are heard on desktop and 16 on WebGL. A volume above 1 plays at the
clip's full level, a speed above 3 sounds at 3, and there is no Doppler, no reverb and no occlusion. Not
implemented: `PlaybackRegion`/`LoopRegion`, `PlaybackLoudness`, the listener properties (the listener is the
camera), `SoundEffect`s, the audio-instance API (`AudioPlayer`, `Wire`). Not saved yet: a saved world keeps its sounds,
but their properties return to the defaults when it loads.

### `ParticleEmitter`

```lua
local sparks = Instance.new("ParticleEmitter")
sparks.Rate = 0                                   -- only bursts
sparks.Lifetime = NumberRange.new(0.8, 1.2)
sparks.Speed = NumberRange.new(8, 12)
sparks.SpreadAngle = Vector2.new(360, 360)        -- every direction
sparks.Color = ColorSequence.new(Color3.fromRGB(255, 210, 60), Color3.fromRGB(255, 60, 20))
sparks.Size = NumberSequence.new({ NumberSequenceKeypoint.new(0, 0.6), NumberSequenceKeypoint.new(1, 0) })
sparks.Transparency = NumberSequence.new(0, 1)
sparks.Acceleration = Vector3.new(0, -20, 0)
sparks.Parent = workspace.Anvil                   -- emits from the part's box
sparks:Emit(40)
```

`Instance.new("ParticleEmitter")` has the dump's defaults: `Enabled` true, `Rate` 20 a second, `Lifetime`
`NumberRange.new(5, 10)`, `Speed` `NumberRange.new(5)`, `Color` white, `Size` 1, `Transparency` 0, `Texture`
`rbxasset://textures/particles/sparkles_main.dds`, `SpreadAngle` (0, 0), `Acceleration` (0, 0, 0) and
`EmissionDirection`
`Top`. `Emit(count)` (16 by default, at most 1,000 at once) bursts on the next frame and `Clear()` removes the live
particles. It emits only while it is the direct child of a part in the Workspace: particles start anywhere in the
part's box, leave by the `EmissionDirection` face, then fly in world space; elsewhere, or over the budget, it draws
nothing and drops `Emit`/`Clear`. `Rate` and `Acceleration` are tweenable.

The datatypes are real: `NumberRange.new(min[, max])` (`Min`, `Max`), `NumberSequence.new(n)`, `.new(n0, n1)` or
`.new({NumberSequenceKeypoint.new(time, value[, envelope]), ...})` (`Keypoints`), `ColorSequence.new(c)`, `.new(c0, c1)`
or `.new({ColorSequenceKeypoint.new(time, color), ...})`. A keypoint list needs two to 20 keypoints in time order, the
first at 0 and the last at 1. They are immutable, compare by value and print as the dump does (`"5 10 "`). A
`ColorSequence` property refuses a bare `Color3` with the fix to wrap it.

`Texture` follows the sound rule: a key the game registered (`RbxWorldHost.ParticleBackend.RegisterTexture`) or a path
under a `Resources` folder; an empty, Roblox or unresolved id, Roblox's default included, draws CoreAI's soft dot.
`RbxWorldHost` draws each emitter as a pooled Unity `ParticleSystem` on its part (`UnityRbxParticleBackend`, replaceable
through `IRbxParticleBackend`), reconciled once a frame by `RbxParticleReconciler`: the nearest 64 emitters of at most
1,000 live particles each on desktop, 16 of 200 on WebGL (DEV-139). `SpreadAngle` is drawn as a random-direction share
(the larger angle over 180 degrees), keypoint envelopes are ignored, and a gradient keeps at most 8 keys. Not
implemented: `LightEmission`, `LightInfluence`, `Brightness`, `Drag`, `LockedToPart`, `Rotation`/`RotSpeed`, the
shapes and flipbooks, `Squash`, `TimeScale`, `ZOffset`, `FastForward`. Not saved yet, as for sounds.

### Luau `math` extensions

The sandbox adds Luau's `math.noise(x, y?, z?)` (Ken Perlin's improved noise in single precision, bit for bit
the mirror's values: `math.noise(1.158, 5.723)` is 0.48397532105446; 0 at whole-number points, repeating every
256 units on each axis; omitted or nil axes are 0), `math.clamp(x, min, max)` (`max` below `min`, or a NaN
bound, is the bad-argument error "max must be greater than or equal to min"), `math.round(x)` (halves away from
zero, the sign of zero kept) and `math.sign(x)` (-1, 0 or 1; NaN gives 0). Numeric strings convert like
`tonumber`; anything else raises the sandbox's `bad argument #n to 'name' (number expected, got type)`. The
same noise is `RbxPerlinNoise.Noise` for C# generators.

### The Luau standard library

Every mod and `execute_lua` chunk gets Luau's libraries as the mirror lists them (`reference/engine/libraries`),
pinned member by member by `LuauLibraryInventoryEditModeTests`. Arguments convert by Luau's `luaL_check*` rules (a
numeric string is a number, an integer argument is truncated); errors keep the sandbox's `bad argument #n to
'name' (...)` wording (Luau says "invalid argument", DEV-112) and every other library error is one clean line on
`pcall`, `xpcall`, `coroutine.resume` and C# alike.

| Library     | What a script has                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
|-------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `table`     | `concat`, `insert`, `pack`, `remove`, `sort`, `unpack`, and Luau's `find` (raw reads from `init`, stops at the first nil, compares as `==` does, so `table.find(list, part.Material)` finds the `EnumItem`), `clear` (keeps the metatable), `create(n, value)`, `clone` (shallow, keeps the metatable, never frozen; a `__metatable`-protected table is refused), `freeze`/`isfrozen`, `move` (raw, overlap-safe), `maxn`, and the deprecated `getn`, `foreach`, `foreachi`                                                          |
| globals     | `unpack` (= `table.unpack`, at most 8,000 values: "too many results to unpack"), `newproxy`, `gcinfo` and `collectgarbage("count")` (the process heap in KB, DEV-107; any other option: "collectgarbage must be called with 'count'; use gcinfo() instead"), `ypcall` (= `pcall`), `getfenv` (the script's environment for no argument, a level or a function, DEV-108)                                                                                                                                                              |
| `string`    | the Lua 5.2 functions, `split(s, separator = ",")` (plain separator, the empty one splits into characters, the mirror's corner cases), and `format` with Luau's `%*` (any value, as `tostring`) and C's numeric output: `%d`/`%i` truncate a fraction, `%x %X %o %u` print a negative number as its 64-bit two's complement, `%e %f %g` are rounded from the exact binary value as glibc rounds them (`%.2f` of 2.675 is `2.67`), `inf`/`nan` are lower-case; a malformed conversion is Luau's "invalid conversion '%y' to 'format'" |
| `utf8`      | `char`, `charpattern`, `codes`, `codepoint`, `len`, `offset`, and Roblox's `graphemes`, `nfcnormalize`, `nfdnormalize`, over this VM's strings (DEV-109, below)                                                                                                                                                                                                                                                                                                                                                                      |
| `bit32`     | every Luau member, `countlz`, `countrz` and `byteswap` included; an argument converts by Luau's `(unsigned)(long long)` cast, so `bit32.band(5.7)` is 5 and `-1` is `0xFFFFFFFF`                                                                                                                                                                                                                                                                                                                                                     |
| `math`      | the Lua 5.2 functions, the members above, `log10`, `lerp` (exact at both ends), `map`, `isnan`, `isinf`, `isfinite`, and the constants `e`, `nan`, `phi`, `sqrt2`, `tau`                                                                                                                                                                                                                                                                                                                                                             |
| `os`        | `time`, `clock`, `date`, `difftime` (see Clocks)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `coroutine` | `create`, `resume`, `running`, `status`, `yield`, `isyieldable`, `close` (a suspended or dead coroutine; a task thread is refused), and `wrap`, which resumes through the guarded `coroutine.resume`, so its body runs under the same per-resume budget (its error passes unchanged, DEV-114)                                                                                                                                                                                                                                        |
| `debug`     | `traceback`, `info` (`s`, `l`, `a`, `f`; `n` is nil for a Lua function, DEV-111), `profilebegin`/`profileend` (no profiler to feed), `getmemorycategory`/`setmemorycategory`/`resetmemorycategory`; `dumpcodesize` is NOT_IMPLEMENTED (Studio's command bar only)                                                                                                                                                                                                                                                                    |
| `task`      | see "Tasks and coroutines"                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |

Loud stubs, planned for MVP14 (the round trip needs them): `buffer`, `vector` and `string.pack`/`packsize`/
`unpack` raise `NOT_IMPLEMENTED` on any use. `loadstring` answers as Roblox does while `LoadStringEnabled` is
off: `nil, "loadstring() is not available"`. `setfenv` is `NOT_IMPLEMENTED` (unsupported: this VM cannot give
a function another environment). Absent: `require` (MVP4's `ModuleScript`), `plugin` (nil in a Roblox game too),
and the Studio and host globals `settings`, `UserSettings`, `stats`, `version`, `printidentity`, `elapsedTime`.

**Strings and `utf8` (DEV-109).** A string here is UTF-16 text: what a script types, or reads from the engine,
holds one char per UTF-16 code unit, so `#"日本"` is 2 where Luau counts 6 bytes (DEV-13). Text built from
bytes (`"\195\169"`, `string.char`) holds one char per byte. `utf8` reads both: a char below 0x80, a run of
chars 0x80-0xFF that is valid UTF-8 (Luau's decoder rules), any other char 0x80-0xFF as Latin-1, a surrogate pair
or a single char is one code point, and only an unpaired surrogate is invalid. Its positions are char positions,
the ones `string.sub` takes, and `utf8.char` builds the text a literal is, so `utf8.char(233) == "é"`.
`utf8.charpattern` is the mirror's pattern extended to UTF-16 chars, so `s:gmatch(utf8.charpattern)` yields
every character of typed text. `graphemes` keeps combining marks, variation selectors, emoji modifiers,
zero-width-joiner sequences and flag pairs with their base; Hangul jamo sequences are not joined.

**`table.freeze` (DEV-106).** A frozen table refuses `table.insert`, `table.remove`, `table.sort`,
`table.clear`, `table.move` into it, `rawset` and `setmetatable` with Luau's "attempt to modify a readonly
table"; a plain assignment `t.k = v` still writes, because the Lua 5.2 VM has no read-only tables.

**Budgets.** A library function that loops is charged the instructions of the Lua loop it replaces (`table.find` 4 per
element, `table.create` 2 per slot, `clone`/`clear` 3 per entry, `move` 5 per element,
`maxn` 8 per entry, `string.split` 20 per piece, `unpack` 1 per value), so a handler cannot do a loop's work
for one instruction: once a charge exhausts the run's step budget the run ends as soon as the call returns,
with the same uncatchable trip a loop would get. One call builds at most 1,048,576 elements (`table.create` with a
value, `table.move`, `string.split`; DEV-113): "sandbox: table.create would fill N slots, ...".
`table.create` without a value only reserves room and is never refused. The calls stay 4-19 times faster than
the Lua loops they replace (`dev-docs/PERF_BASELINE_2026-11.md`, "Luau standard library").

**Export to Roblox.** `LuauExportLint.Check(source)` (`Assets/CoreAIMods/Runtime/LuauDownlevel`) lists, with
line and column, every construct Roblox does not accept or does not have: `goto`, labels, `_ENV`, hex float
literals, CoreAI globals (`hooks_*`, `report`, `coreai_world_*`, `unity_*`, `mods_*`, `UserInputService`, ...),
CoreAI library members, `AIService`/`UxmlService`, elevated members (DEV-14) and the `@coreai` header. The
MVP14 exporter will run it before writing a place.

### Physics: gravity, raycasts, contacts

`workspace.Gravity` is studs per second squared and defaults to Roblox's 196.2. It is applied per
body, so a world that changes it never touches the host scene's own `Physics.gravity`.

`workspace.GlobalWind` is a `Vector3` in studs per second, `(0, 0, 0)` (no wind) by default, readable, writable
(WorldEdit) and watchable with `GetPropertyChangedSignal`; a non-finite vector raises BAD_ARGUMENT. Terrain leaves
sway with it (its horizontal direction, full sway from 20 studs per second); it does not push bodies, particles or
clouds yet, and world packages do not save it yet, so a world that wants wind sets it when it loads.

`workspace:Raycast(origin, direction, raycastParams?)` returns a `RaycastResult` (`Instance`,
`Position`, `Normal`, `Material`, `Distance`) or `nil`. The direction's **length is the range** and
may not exceed 15,000 studs — a longer one is refused rather than clamped. `RaycastParams.new()`
carries `FilterDescendantsInstances`, `FilterType` (`Enum.RaycastFilterType.Exclude`/`Include`),
`RespectCanCollide`, `IgnoreWater`, `CollisionGroup`, `BruteForceAllSlow` and `AddToFilter`. A ray skips a part
whose `CanCollide` and `CanQuery` are both false (BasePart.yaml: `CanQuery` only takes effect on a non-colliding
part); `RespectCanCollide = true` skips every non-colliding part instead. `CollisionGroup` (default `"Default"`)
skips parts whose group does not collide with it; an unregistered group collides with every group, as
PhysicsService.yaml says. `BruteForceAllSlow = true` ignores all part collision properties (CanCollide, CanQuery,
groups) and keeps the instance filters.

A ray hits `workspace.Terrain` in every world (`Instance` is the Terrain, with the cell's `Material` and the
normal of the face it entered): a host with a physics engine answers from the Terrain's chunk colliders, and a
server or a headless tool without one answers from an engine-free march through the voxel grid. Terrain passes
`Exclude`/`Include` like any instance and always collides, so `RespectCanCollide` changes nothing for it, and the
nearer of a part hit and a Terrain hit wins.

The Unity physics port reuses a hit buffer for filtered and unfiltered casts. Each Lua hit is an
independent snapshot, and repeated reads of its `Position` and `Normal` reuse their immutable
values. A custom C# physics port can implement `IRbxRaycastQueryPort` to receive the filter as a value.

`BasePart.Touched(otherPart)` and `BasePart.TouchEnded(otherPart)` fire on **both** parts, and only
from physical movement: at least one part must be unanchored, and a part moved by assigning
`Position` or `CFrame` (or by a tween) fires nothing that step — the same rule Roblox documents.

`CanCollide = false` works as in Roblox: other bodies pass through the part, but it still fires
`Touched`/`TouchEnded`, and `workspace:Raycast` still hits it unless `RespectCanCollide` is set — so a
coin pickup or a trap zone is a `CanCollide = false` part with a `Touched` handler. Cylinders are hit
by raycasts and fire `Touched` too. Only parts under the Workspace are physical. `RaycastParams`
also carries `ExcludeInstances` and `IncludeInstances` (exclusion wins; `IncludeInstances = nil`
means everything, `{}` means nothing), and `AddToFilter` accepts one instance or an array.

`BasePart.CanTouch = false` stops the part's `Touched`/`TouchEnded` on both sides of a pair, disconnects the
handlers already connected, and makes a new `Connect`/`Once`/`Wait` on them raise (BasePart.yaml); a touch that
began while a side could not be touched ends without a `TouchEnded` on that side. `CastShadow = false`
turns its shadow off, and `CollisionGroup` names a group of `game:GetService("PhysicsService")`
(`RegisterCollisionGroup`, `UnregisterCollisionGroup`, `RenameCollisionGroup`, `IsCollisionGroupRegistered`,
`CollisionGroupSetCollidable`, `CollisionGroupsAreCollidable`, `GetRegisteredCollisionGroups` returning
`{name, mask}` tables, `GetMaxCollisionGroups` = 32 including Default). Any non-empty name of up to 100
characters can be assigned; an unregistered or renamed-away group collides with everything. A non-colliding pair
is invisible to each other's rays and overlap queries. Touches ignore groups unless the host sets
`RbxWorldPhysics.TouchesUseCollisionGroups` (Roblox's NotScriptable `Workspace.TouchesUseCollisionGroups`,
default false; not saved in world packages yet). `part:GetTouchingParts()` lists the parts touching it now (a
`CanCollide = false` part with no touch handler touches nothing, as BasePart.yaml says) and
`part:CanCollideWith(otherPart)` answers from the two groups, raising when the argument is not a BasePart.
In the Unity world two parts of non-colliding groups pass through each other: the physics port keeps a
`Physics.IgnoreCollision` per affected collider pair, updated when a part's group, a pair rule or a part's
colliders change, whole-bundle writes included (one call per affected pair; 10,000 pairs for 1,000 x 10 parts measured at about 5 ms, paid on
the change, never per frame). Known difference: Unity reports no contact for an ignored pair, so such parts fire
no `Touched` even while `TouchesUseCollisionGroups` is false. Writing `CanTouch`, `CanQuery` or `CollisionGroup`
changes only that flag or the pair ignores, never the part's transform, body or material. The groups and their
pair rules are saved in the world package (`collision_groups`) and restored with it; a host write that turns
`CanTouch` off disconnects the touch handlers as a Lua write does.

`workspace:Blockcast(cframe, size, direction, raycastParams?)`, `workspace:Spherecast(position, radius, direction,
raycastParams?)` and `workspace:Shapecast(part, direction, raycastParams?)` sweep a shape and return the first hit
as a `RaycastResult` (`Distance` is how far the shape travelled, `Position` the contact point) or nil. As
WorldRoot.yaml says, a part the shape starts inside is not reported. Travel is at most 1,024 studs, a block axis
at most 512 and a radius at most 256; `Shapecast` sweeps a Block or a Ball part's own shape and never hits the
part itself; a Wedge, CornerWedge or Cylinder part raises NOT_IMPLEMENTED instead of sweeping its box (use
`Blockcast(part.CFrame, part.Size, direction)` for its bounding block). With a physics engine the casts run through
`Physics.BoxCast`/`SphereCast`; without one they sweep analytically over the parts and the Terrain cells in the
swept box (exact for blocks against blocks and wedges and for spheres against blocks and balls; a sphere against a
wedge is sampled and bisected, so a grazing touch can be missed but no hit point lies outside the wedge; a headless cast
whose swept box holds more than 65,536 cells skips Terrain, and Terrain water stops no shape cast).

`workspace:GetPartBoundsInBox(cframe, size, overlapParams?)`, `workspace:GetPartBoundsInRadius(position, radius,
overlapParams?)` and `workspace:GetPartsInPart(part, overlapParams?)` return arrays of parts. The two bounds
queries test each part's bounding box (its `Size` at its `CFrame`, a Ball included); `GetPartsInPart` tests the
part's volume, a Ball as its sphere, a Wedge as its wedge and every other shape as its box (corner wedges,
cylinders and meshes are not modelled exactly yet), and never returns the part itself. The queries walk the
world's parts with a bounding-sphere early-out; each returns a new array (measured: four radius queries over 64
parts cost 1,856 B per frame in Lua, params reads 0 B). Parts that only share a face do not overlap.
`OverlapParams.new()` carries the RaycastParams filters (`FilterDescendantsInstances`, `FilterType`,
`ExcludeInstances`, `IncludeInstances`, `AddToFilter`, `RespectCanCollide`, `CollisionGroup`, `BruteForceAllSlow`)
plus `MaxParts` (0 = no limit) and `Tolerance` (clamped to 0..0.05 studs; grows the queried volume). The queries
walk the world's parts engine-free, so a headless world and a Unity world answer alike; a warm query allocates
nothing in C# (only the returned Lua table) and costs about 0.1 ms over 1,000 parts (measured in
`C5OverlapQueriesEditModeTests`). `workspace.Terrain` is not a BasePart in CoreAI and is never returned.

`workspace.Terrain.MaxExtents` is the read-only `Region3int16` of the cells writes may touch, both corners
inclusive (the desktop default is -8192..8191 across and -1024..1023 up). `Enum.Material.Pebble` stays a
Part-only material, as Material.yaml says, so Terrain refuses it like every other Part material.

### `BasePart.Material` and `Part.Color`

`Material` takes an `Enum.Material` item and **every one of the 45 enum items renders**.
`RbxTextureMaterialProvider` is catalog-driven: the packaged `RbxMaterialTextureCatalog` ships 36 CC0
texture-backed surfaces at 1K, so every material the catalog describes renders from the package alone
with nothing imported. A project-local override catalog
(`Assets/CoreAIRbxTexturesLocal/Resources/CoreAIRbxTextureCatalogOverride`,
written by the Editor menus `CoreAI/Materials/Download CC0 texture sets (ambientCG)...` and
`CoreAI/Materials/Import Bridge-Megascans folder...`) can give **any** of the 45 items a PBR set (the
ambientCG download offers 1K, 2K or 4K, default 2K) with normal, roughness, optional AO and metalness
maps; the override wins per material. Items without a catalog entry are procedural surfaces from
`RbxProceduralMaterialProvider`: a surface shader (opaque, metallic and organic modes), a neon shader
and a transparent shader (`Glass`, `Ice`, `Water`, `ForceField`, …). A catalog entry with a missing
texture falls
back to the procedural surface with one logged error, never to Unity's pink error shader, and a
material id that is not in the catalog resolves to an opaque **magenta diagnostic material** instead of
failing quietly, so a wrong value is visible on the first frame. Quixel Bridge / Fab (Megascans) sets
may be imported into your own project this way, but their licence forbids redistributing them inside a
package — only the CC0 sets ship with CoreAI.

```lua
local slab = Instance.new("Part")
slab.Material = Enum.Material.Cobblestone   -- textured PBR surface
slab.Anchored = true
slab.Parent = workspace
```

`Color` stays an independent Roblox-style **tint**, exactly as in Roblox. A part whose `Color` was
never assigned renders the material's own albedo (the stored Roblox default stays medium stone
grey); assigning `Color` marks it explicit and modulates the material's albedo from then on. The
tint rides a `MaterialPropertyBlock`, so parts sharing a material never clone it. `Neon` is the one
material with no palette of its own: its emission *is* `Part.Color`, so a default grey part glows
grey and a red one glows red — the same as Roblox.

Catalog detail lives in
[`PROCEDURAL_MATERIALS.md`](../../CoreAIMods/Runtime/RbxApi/Unity/PROCEDURAL_MATERIALS.md) and
[`TEXTURE_MATERIALS.md`](../../CoreAIMods/Runtime/RbxApi/Unity/TEXTURE_MATERIALS.md).

### `MaterialVariant` — your own materials, swapped at runtime

The 45 `Enum.Material` items are CoreAI's defaults, not your limit. A game built on this framework
brings its own surfaces through Roblox's own answer to that problem: a `MaterialVariant` instance
parented to `MaterialService`, selected per part by the string property `BasePart.MaterialVariant`.
No CoreAI-specific API, no additions to `Enum.Material` — the same script runs in Roblox.

```lua
local variant = Instance.new("MaterialVariant")
variant.Name = "MossyBrick"
variant.BaseMaterial = Enum.Material.Brick      -- inherits everything you do not override
variant.ColorMap = "MyGame/Textures/mossy_brick_color"
variant.NormalMap = "MyGame/Textures/mossy_brick_normal"
variant.RoughnessMap = "MyGame/Textures/mossy_brick_rough"
variant.StudsPerTile = 8
variant.Parent = game:GetService("MaterialService")

wall.MaterialVariant = "MossyBrick"   -- swap it on
wall.MaterialVariant = ""             -- and back to plain Enum.Material.Brick
```

The map strings are `Resources` paths inside your own project, so shipping a texture pack is
dropping files under any `Resources/` folder and naming them from Lua. A map you leave empty keeps
the base material's own texture, so a variant that only recolours a surface is three lines.
`StudsPerTile` is the variant's own tile width in studs — it always applies, exactly as in Roblox, so
a variant inherits its base material's *textures* but not its tiling.

Assignments take effect on the frame they are made. So does editing a variant that parts are already
wearing: changing its maps, its `BaseMaterial` or its `StudsPerTile` repaints every part using it, and
so does renaming, destroying or reparenting the variant itself — the shared material is mutated in
place rather than reallocated, so no part has to be touched. Naming a variant that does not exist
renders the plain `Material` instead; it is not an error, and nothing goes magenta. Variants and the
parts referencing them both survive a world save and load.

Supported: `BaseMaterial`, `ColorMap`, `NormalMap`, `RoughnessMap`, `MetalnessMap`, `StudsPerTile`.
Roblox's other `MaterialVariant` members (`AlphaMode`, `MaterialPattern`, `CustomPhysicalProperties`,
the emissive properties and the `*Content` accessors) are not implemented; using one raises
`... is not a valid member of MaterialVariant`.

## A working mod

```lua
local RunService = game:GetService("RunService")
local uis = game:GetService("UserInputService")

-- Own everything under one Folder: destroying it removes the whole mod's world state.
local root = Instance.new("Folder")
root.Name = "MyGame"
root.Parent = workspace

local block = Instance.new("Part")
block.Name = "Player"
block.Size = Vector3.new(2, 1, 3)
block.Color = Color3.fromRGB(60, 140, 255)
block.Anchored = true            -- no physics; the script owns the position
block.Position = Vector3.new(0, 1, 0)
block.Parent = root

local cam = workspace.CurrentCamera
cam.CameraType = Enum.CameraType.Scriptable
cam.CFrame = CFrame.lookAt(Vector3.new(0, 9, 14), Vector3.new(0, 2, -18))

RunService.Heartbeat:Connect(function(dt)
    -- dt is seconds, so motion is frame-rate independent (speeds in studs/second).
    block.Position = block.Position + Vector3.new(0, 0, -8 * dt)
end)
```

Parent every object you create under one `Folder` you own. When the mod is disabled or unloaded the
runtime destroys the instances it created (tracked through the `OriginTag` ownership ledger), and a
single owned root makes that deterministic.

## Bundled sample mods

Five mods ship inside the Mods package at
`Assets/CoreAIMods/Runtime/Resources/CoreAIMods/` and are the reference for idiomatic usage:

| Mod                 | Ships      | What it demonstrates                                                                                                                            |
|---------------------|------------|-------------------------------------------------------------------------------------------------------------------------------------------------|
| `sample_welcome`    | **active** | Minimal mod: header manifest, `print`, a tick counter                                                                                           |
| `sample_lane_racer` | disabled   | `RunService.Heartbeat`, `UserInputService` rising edges, scripted camera                                                                        |
| `sample_tetris3d`   | disabled   | Grid logic in plain Lua tables, smooth part motion, restart                                                                                     |
| `sample_clicker`    | disabled   | `ClickDetector` 3D click-picking, no UI at all                                                                                                  |
| `sample_castle3d`   | disabled   | A castle built from every `Enum.PartType` shape and 25+ `Enum.Material` values — a reference scene for materials, tiling and `Part.Color` tints |

The four opt-in ones ship `active: false`; the player turns them on from the **Hub → Mods** tab.

**Reloading cleans up the previous run.** A reload — **Save & run** on the Hub, `manage_mods reload`,
`ILuaModRuntime.ReloadMod` — removes the previous run's *startup objects* before the new main chunk runs
(`ModReloadMode.CleanStartupObjects`, the default): the instances that run's main chunk created up to its
first yield and that the mod still owns. A castle-building mod saved five times leaves one castle, not
six. Objects the mod's handlers, tasks or remote calls created later, and objects players or other mods
own, are kept; one of those sitting inside a removed startup object is moved out to its parent first. A
reload that fails puts the previous run's objects back exactly where they were and destroys what the
failed chunk built. `ModReloadMode.KeepObjects` (the Hub's **Keep objects on Save & run** toggle,
`manage_mods` `keep_objects: true`) keeps everything: the new chunk builds next to it. Details:
[`mod-system.md`](../../../Docs/CoreAIMods/mod-system.md) §5c.

## Execution budget and `ScriptContext`

Every resume of mod code runs under a budget with two halves: an instruction-step cap and a
wall-clock cap. A signal handler (`Heartbeat`, `Touched`, `Changed`, …) and a `task.*` thread get
the **per-resume budget**: CoreAI's defaults are 10,000 steps and 500 ms
(`LuaCsCoroutineHandle.DefaultBudgetPerResume` / `DefaultResumeTimeoutMs`). A raw `coroutine.resume`
gets 50 times the steps and twice the time of that budget (500,000 steps and 1 s at the defaults), held
to what the run that resumes it has left. A mod's main chunk (each resume of it), its
`hooks_on`/`hooks_every` handlers and a one-off `execute_lua` chunk run under the larger handler budget:
10 s and 50,000,000 steps. A handler that never yields (`while true do end`) is cut when either half
runs out, and the failure is reported as a budget kill — `BUDGET_EXCEEDED`, with the bound and the
author's line — not as a Lua error. Two budget trips
in a row (no clean call or frame between them) quarantine the mod and suspend its stored package, so a
mod stuck in a loop does not freeze the next start too (`LuaCsModRuntime.MaxBudgetTripsBeforeQuarantine`,
default 2; ordinary errors still quarantine at 8).

A budget trip (steps, time or memory) ends the run it tripped in, and nothing inside that run can
catch it: `pcall` and `xpcall` let it through and `xpcall`'s handler does not run, so a runaway
cannot survive its own budget, and the next run on the same Lua state is guarded exactly as the first.
Only the host, or the code that
called `coroutine.resume` on a raw coroutine that tripped, sees the trip: `coroutine.resume` returns
`false` and the trip line, and that coroutine is dead. A sandbox cap (`string.rep`, `table.concat`,
`string.format`, a `gsub` result) and the per-call string-pattern step cap stay ordinary errors that
`pcall` catches.

An error is one line of text. `pcall`, `xpcall` and a protected `coroutine.resume` all get exactly the line the
failure raised — for a Roblox API call the `[mod:<id> script:<path> line:<n>] CODE: message | fix: ...` line,
for a sandbox cap (`string.rep`, `table.concat`, `string.format`, a `gsub` result) its own one-line text, which
starts with `sandbox: ` — never a CLR type name, a managed stack trace or a path on the machine; the line a
budget trip hands the host or a raw coroutine's resumer is such a one-line text too. A fault that ends a
scheduler thread is reported (to the mod's diagnostics and the auto-repair path) with the host error's own code
under one prefix — an uncaught `UNKNOWN_SERVICE` stays `UNKNOWN_SERVICE`; a budget kill is `BUDGET_EXCEEDED`,
and only a plain Lua error is reported as `BAD_ARGUMENT`.

The per-resume budget belongs to the game, not to CoreAI. Both halves are the **Lua coroutine resume
budget** field on `CoreAiModsLifetimeScope` (`LuaCsCoroutineBudgetSettings`); a value `<= 0` falls back
to the default rather than reading as "no limit". Every signal handler and `task.*` thread in the
composition reads the same instance on every resume, so a change reaches a signal runner that was
created long before — on its next resume — and the raw-coroutine budget scales with it. The main-chunk
and handler budget is a composition setting (`LuaCsModStackOptions.HandlerTimeoutMs` /
`HandlerMaxSteps`) and does not follow it.

`game:GetService("ScriptContext"):SetTimeout(seconds)` changes the wall-clock half of the per-resume
budget at runtime, live, for every subsequent signal-handler and `task.*` resume. Roblox marks the
member `PluginSecurity`; CoreAI has no Studio, so the
member is gated to the host actor instead: host-composed code may call it, an ordinary mod is refused
with `NOT_AUTHORITY` (the same refusal as any other privileged member). A non-finite argument, or one
above about 24.8 days (`int.MaxValue` milliseconds), is `BAD_ARGUMENT`; a value that rounds to zero
milliseconds or below falls back to the default. There is
no readable `Timeout` property and no Lua-facing setter for the instruction half — Roblox has neither.

Instances are budgeted too: one actor may own at most 2,048 registered instances
(`LuaCsModRuntime.DefaultMaxRegisteredInstancesPerActor`), and a world at most its emergency ceiling (16,384; 4,032 in a
WebGL player). A creation past either is `BUDGET_EXCEEDED`, led by the call that
was refused — `Instance.new("Part")`, `cloning Part`, `TweenService:Create`, `restoring Part` — with a
fix hint to `Destroy()` what is no longer needed, for example `BUDGET_EXCEEDED: Instance.new("Part"):
actor '<id>' cannot register instance '<id>': registered instances quota reached (limit 2048) | fix:
destroy instances you no longer need with Instance:Destroy() before creating more`. A refusal that an
admission check writes as plain text stays an `InvalidOperationException` carrying that text.

## RemoteFunction timeout compatibility deviation

Roblox documents `RemoteFunction` invocation as yielding until the recipient responds, and explicitly
warns that an `InvokeClient` recipient which never returns can leave the sender yielded forever. CoreAI
intentionally bounds both `InvokeServer` and `InvokeClient` to **30 scheduler seconds**. A missing or
stalled receiver raises an error in this form:

```text
RemoteFunction invoke refused actor '<actor-id>' for remote '<full-name>': response timed out after 30 seconds
```

This is an explicit compatibility deviation for runtime liveness, especially in a single-threaded WebGL
player where an unbounded loopback request would otherwise leave the Lua caller permanently suspended.
Late responses are ignored. Use `RemoteEvent` when no response is required, and wrap a fallible invocation
in `pcall` when the mod can recover.

## Mutation envelopes, access control and disconnects

Every production path that can mutate the world runs under a **server-generated mutation envelope**:
the `execute_lua` tool (plain and MCP), a mod's main chunk, every scheduler resume (`task.wait`/`task.spawn`/
`task.delay`, `Heartbeat`, `RenderStepped`), deferred signal and
`RemoteEvent`/`RemoteFunction` handler dispatch, and cross-mod calls (which run under the callee's
actor). The AI never supplies an operation id, target instance id or expected revision — the tool
schemas expose only `code`. In an ACL-versioned world a caller that reaches the instance registry with
no envelope at all is refused with `BAD_ARGUMENT`, a duplicate operation id applies once, and the
engine-free `WorldAclAuthorizer` inside `CoreAI.RbxApi.Instances` refuses `SetAccessControl`, parent,
property and `Destroy` mutations by actor identity, so the Lua bindings are not the only guard.

Inbound network input never creates identity: a `RemoteEvent`/`RemoteFunction` message from a sender
that the bridge has not admitted is refused with a structured error before any lookup, decoding or
`Player` allocation.

`RemoteEvent` and `RemoteFunction` argument envelopes have a fixed **65,536-byte UTF-8** wire limit.
CoreAI rejects larger inbound or outbound envelopes with `PAYLOAD_TOO_LARGE` and never truncates
them; inbound size is checked before the UTF-8/JSON string is materialised. Split large application
payloads across several events. An `UnreliableRemoteEvent` carries at most Roblox's 1,000 bytes, and
the in-process loopback refuses a larger one with `PAYLOAD_TOO_LARGE` exactly as the online transport
does, so a script that works in solo does not break online.

What a remote sender's calls start on the server is charged to that sender, never to the handler's
owner, in two budgets that never share threads, both enforced by `ModScheduler`
(`Assets/CoreAIMods/Runtime/RbxApi/Instances/Scheduling/ModScheduler.cs`):

- **Remote admission (32 per sender, 1,024 for all senders together).** Only the `OnServerEvent` handlers
  and `OnServerInvoke` callbacks the sender's own remote calls start count here; at most 32 may be alive
  (suspended) at once per sender, and at most 1,024 across every sender, well below the scheduler's
  emergency ceiling of 4,096 live threads, so many senders that each stay inside their own budget still
  leave the host room. A `RemoteFunction` call over the sender's own limit is answered `the
  RemoteFunction call was refused: threads this caller's earlier calls started are still running on the
  server`; one over the all-senders limit is answered `the RemoteFunction call was refused: the server
  is already running as many remote calls as it allows for all players; try again later`; one refused
  because the server's live script threads, its own included, reached the emergency ceiling is answered
  `the RemoteFunction call was refused: the server is running as many script threads as it can; try
  again later`. An `OnServerEvent` invocation over any of them is dropped, counted and logged once per
  sender, and the host log names the limit that refused it. A composition sets
  both numbers with `LuaCsModStackOptions.MaxRemoteAdmissionThreadsPerSender` and
  `MaxRemoteAdmissionThreadsAllSenders`, and changes them at runtime with
  `ModScheduler.ConfigureRemoteAdmissionBudget` (zero restores the default; the next call sees it).
- **Induced work (128 per sender, 192 for all senders together).** Everything those handlers cause: a
  `task.spawn`, `task.defer` or `task.delay` from a charged thread (and every thread those start in
  turn), the signal handlers a charged thread's writes and fires start (`Changed`, attribute and
  `ChildAdded` signals, a `BindableEvent`, …), and the threads created inside a `:Wait()` that a charged
  fire resumed. The all-senders ceiling is the actor quota (256) minus a host reserve of 64, so the
  host's own work always has room. A `task.*` start over the budget raises `BUDGET_EXCEEDED` inside the
  handler; a handler that ends on that refusal is not charged to its owner's error streak. A signal
  handler invocation that finds the budget full is **deferred**, not dropped: it waits in a queue (256
  per sender, 4,096 in all) and starts, in the order the sender's fires happened, once the sender's
  induced threads end; only past the queue is it dropped, counted and logged once per sender. A `Once`
  connection is used up only when its handler actually starts. The host's own fires never wait. A
  composition sets the four induced-work numbers with the `LuaCsModStackOptions` fields
  `MaxInducedThreadsPerSender`, `MaxInducedThreadsAllSenders`, `MaxDeferredListenerInvocationsPerSender`
  and `MaxDeferredListenerInvocationsAllSenders` (zero keeps the scheduler's value), and changes them at
  runtime with `ModScheduler.ConfigureInducedThreadBudget`.

A flooding client exhausts its own budgets, not the host's thread quota, and an honest player's next
remote is never refused because the host's own listeners are parked on its earlier ones. Two things a
gameplay author may notice: the order is kept per sender only (a host write can overtake a flooder's
deferred one), and a host loop on `OnServerEvent:Wait()` misses fires while a flooder's resume of it is
deferred, as a Roblox `:Wait()` misses fires between two waits.

A `RemoteFunction` caller is answered with a fixed line whenever the callback does not return: `the
RemoteFunction callback was stopped: it exceeded its execution budget` for a budget cut; `the
RemoteFunction callback was stopped before it returned` when its mod was unloaded, reloaded or
quarantined, the host cancelled its thread, or it yielded outside the task scheduler (a callback that
dies before its first wait is answered at once, not after the 30 s timeout); `the RemoteFunction callback
was stopped: the world serving it was shut down`; and `the RemoteFunction callback could not start`. None
of these names a host mod — on a server the caller is a remote client; the host log keeps the details. An
error the callback raises reaches the caller as its error value (`error("boom")` arrives as `boom`,
without the engine's name or the internal chunk name); a host function's error still carries its
`[mod:<id> …]` prefix.

What a client sends cannot flood the server's log either. A malformed client payload is dropped and
counted instead of throwing inside the transport, and a failure text in a network warning is cut to
200 characters. Values a payload names that this world does not have — an unknown `EnumItem`, an
instance the sender cannot see — decode as `nil` and are reported per sender at its 1st, 2nd, 4th,
8th… such payload, with names cut to 64 characters (up to 256 senders are tracked apart, the rest share
one count); a sender is forgotten when its actor disconnects. On a client, a server payload naming an
instance its registry does not hold (a client registry is not a replica yet) decodes as `nil` too and is
reported at the same powers of two.

A mod whose first load fails leaves no `OnServerInvoke` callback, tween or pending wait behind. A load
or reload that fails puts back any `OnServerInvoke` or `OnClientInvoke` callback its chunk replaced or
cleared — another mod's included — as long as the slot is still empty and the callback's owner is still
live; a successful reload replaces the callbacks.

Disconnecting an actor is one production seam: it unregisters the actor from the bridge, fires
`Players.PlayerRemoving` **exactly once** (with the documented `PlayerExitReason`), releases the actor's
chat service, kills the actor's scheduler threads and drops its rate windows and client signals. A
second disconnect is a no-op, and other actors are untouched; 200 connect/disconnect cycles leave no
retained state.

The mods loaded for that actor are **unloaded** too (mods loaded with host authority stay). If mod
code is running at that moment — a mod whose script kicked its own player, from a hook, a timer, a
logic-slot formula or a scheduler thread — the unload waits until that code has returned (or until
the next `Tick`), so nothing it scheduled on the way out ever runs as the host. A mod in quarantine is
unloaded the same way. The stored package keeps its active flag and its source, so the mod starts
again when the world is rehydrated or reloaded; it is not restarted automatically when the actor
rejoins. A load or reload whose main chunk disconnects its own actor fails with an
`InvalidOperationException` ("mod '<id>' did not load: its actor '<actor>' disconnected while its
main chunk ran, …") and leaves nothing loaded.

## Saving and loading a world

A world is one `.world` ZIP container (`manifest.json` + `world.json` + indexed `Mods/NNNN/`
entries) holding the **world-owned** instance tree, world settings including `meters_per_stud`,
optional camera state, and the exact Lua mod sources. Mod-ephemeral subtrees (anything under a node
with an `OwnerModId`) are deliberately excluded: mods restart clean and recreate their own objects
after a load.

**Deviation from Roblox — `Archivable`.** Roblox omits instances with `Archivable = false` when a
place is saved. The CoreAI world package keeps them (the flag round-trips as durable state) so a
runtime restart reproduces the exact world an AI built; nothing is silently dropped on the way to
disk. Filter such instances yourself before `save_world` if you rely on the Roblox behaviour.

Four AI-facing tools on the Agent role live on that format:

| Tool             | What it does                                                                                                                                                                                        |
|------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `save_world`     | Writes a **create-once** manual slot. It never overwrites or deletes an existing slot. A store keeps at most 64 manual slots and 256 MiB of them; past that the save is refused and writes nothing. |
| `load_world`     | Cannot apply a package. It only returns `player_confirmation_required` plus a one-use request id.                                                                                                   |
| `list_autosaves` | Lists the autosave ring: file `name`, `trigger`, UTC `timestamp` and `size` in bytes.                                                                                                               |
| `load_autosave`  | Same confirmation flow as `load_world`, for one autosave file `name` from that list.                                                                                                                |

A manual slot name must be 1-64 letters, digits, `-` or `_` (surrounding whitespace is trimmed) and
must not be a reserved Windows device name such as `CON` or `LPT1`; an autosave name must be exactly
one `.world` file name with no directory part. The tools check the name before they touch the world
service: an invalid one comes back as an ordinary JSON result with `success: false` and an `error`
that names the parameter, states the rule and says the tool was not executed — the load tools also
set `status: "invalid_argument"` — so the model can correct the name and retry. `FileRbxWorldPackageStore`
still throws `ArgumentException` with the same rule text for C# callers that bypass the tools.

No failure crosses the tool boundary as an exception (only cancellation does). `save_world` reports a
capture failure as `capture_failed` and writes nothing. `load_world` and `load_autosave` report
`not_found` (a missing slot, or an autosave that rotated away), `invalid_package` (corrupt, truncated,
over the read limit, or a legacy package refused by a session composed with a world ACL),
`read_failed`, `network_sessions_active` (a load is refused while remote players are connected
through a network bridge, because live sessions cannot be handed to another world yet) and
`session_unavailable` (the game is shutting its world session down); no request is created. A package
the confirmation would refuse — an active `Full`-capability mod, a source store that cannot replace a
source set atomically — is `invalid_package` before the player is asked. `list_autosaves` reports a
store failure as `list_failed`. No tool can choose the startup selection below. An `execute_lua` call
whose world a confirmed load replaced while it waited or ran is told so: none of its changes reached
the live world, and the loaded world's mods are already running.

A world stores at most 256 distinct mod sources, the most one package holds: a load that would add a
257th is refused before its chunk runs, with a hint to `manage_mods` action `forget` (an `unload`
keeps the source), and a load whose source the store did not keep is undone with the reason in the
tool result.

The load flow is deliberately fail-closed: host or UI code subscribes to `ManualLoadConfirmationRequested` (or
reads `GetPendingManualLoads`) and calls `ConfirmManualLoadAsync(requestId, true|false)`. The built-player **Hub
→ World** page renders those pending requests and is the surface where the player accepts or rejects one.
A world the player confirms there also **reopens on the next start**: it is recorded as the durable startup
selection (`Saves/Startup`), restored at boot through the same staged swap, and the default world opens instead
on any failure. While that world stays live, the selection follows it: every change through `execute_lua` or a
mutating `manage_mods` action records the world again, so the changes the AI makes after the confirmation reopen
too. A change to the mod sources is recorded at once — from a tool, the Hub **Mods** page or host code alike —
and a change to the world tree alone at most once every 5 s (`RbxWorldRuntimeSessionController.StartupRefreshInterval`);
a call that changed neither writes nothing, and
physics or the camera moving never counts as a change. A world with an active `Full`-capability mod is not
recorded (the startup restore would refuse it): the previous entry stays, a `manage_mods` result says so in a
`startup_warning` field and `execute_lua` appends the note to its output. A record that fails keeps the previous
one, is logged, and leaves the same kind of note in the tool result and in
`RbxWorldRuntimeSessionController.StartupSelectionNote`. The page shows `Opens on start: <world>` and a **Start
with the default world next time** button. Requests expire after two minutes by default, a newer request for the
same slot replaces the older one, and expired, unknown, rejected, or reused ids never touch the live session.

**Autosaves are separate and automatic.** `ConfirmedWorldMutationGate` sits in front of every
`execute_lua` call that carries code (trigger `execute_lua`; an empty or whitespace-only `code` is
refused with `Lua code is required` before any capture) and every *mutating* `manage_mods` action — `load`,
`reload`, `unload`, `import`, `forget`, `revert` (trigger `manage_mods-<action>`), and `edit`, a reload of the
edited source (trigger `manage_mods-reload`). It captures the
world and writes an autosave *before* the mutation runs; if the capture or the write fails, the
mutation does not happen and the tool returns a structured failure. The one exception is a world that
cannot be encoded as a package at all (past a format limit or a platform budget): `manage_mods forget`
and a confirmed load (`load_world-pre`) still run, because they are the ways back under the limit, and
the `manage_mods` result carries a `backup_warning` field saying the backup was skipped and why. A
confirmed load takes the same
gate, so its `load_world-pre` safety autosave includes an `execute_lua` that was in flight. Read-only
`manage_mods` actions (`list`, `get_source`, `export`, `versions`, `diagnostics`) bypass the gate entirely. The store
keeps one rotating autosave by default and removes older entries only after the new file passes
the first durability check. The store rolls back the rotation if the second check fails. Named
manual slots retain their original contents.

A confirmed load replaces the runtime session rather than patching it: sources are written to an
isolated version directory and flushed to durable storage first, then a fresh registry, Rbx binding
layer, and Lua stack are staged and published atomically. `ILuaModRuntime`, `LuaCsModStack`,
`LuaCsLogicSlots`, and `ILuaModSourceStore` are stable facades, so a held reference keeps working
across the swap. An active mod that requests the `Full` capability is rejected before staging,
because arbitrary Unity reflection cannot be transactionally isolated.

On WebGL the durability boundary is `CoreAiWebGlPersistence.SyncAsync()`, which returns immediately
and reports whether the engine's automatic `persistentDataPath` persistence is armed for this page.
It waits for nothing: Unity 6.3 deprecated the manual `FS.syncfs` channel, whose completion callback
never fires. The browser player also refuses to write packages above 4 MiB, more than 4,096
instances, more than 32,768 collection items, or more than 2 Mi characters of text before entering
unbounded work, and to read one above 4 MiB — those are WebGL execution limits, not format limits.

Format, validation limits, capture/ownership rules, and the compatibility policy are specified in
[`Docs/CoreAIMods/WORLD_PACKAGE.md`](../../../Docs/CoreAIMods/WORLD_PACKAGE.md).

## Platform support

The whole surface runs under **IL2CPP**, including WebGL at managed stripping level **Medium** —
verified on a WebGL player where the DI container builds, bundled mods seed, and mod-driven
`Instance.new` spawns visible parts. The stripping protection comes from the `link.xml` shipped in
the CoreAiUnity package; add your own assemblies to your project's `link.xml` if you resolve them
through DI or reflection.

## Related

- [LUA_GAME_API.md](LUA_GAME_API.md) — the mod runtime itself (hooks, store, events, cross-mod exports)
- [FIRST_MOD.md](FIRST_MOD.md) — writing and loading your first mod
- [LUA_ACCESS_MODES.md](LUA_ACCESS_MODES.md) — capability tiers and what each one opens
- [WORLD_PACKAGE.md](../../../Docs/CoreAIMods/WORLD_PACKAGE.md) — the `.world` package format, validation limits,
  autosave durability, and session replacement
- [PROCEDURAL_MATERIALS.md](../../CoreAIMods/Runtime/RbxApi/Unity/PROCEDURAL_MATERIALS.md) · [TEXTURE_MATERIALS.md](../../CoreAIMods/Runtime/RbxApi/Unity/TEXTURE_MATERIALS.md) —
  the `Enum.Material` render catalogs
- [CHARACTER_MOTOR_BRIDGE.md](../../../Docs/CoreAIMods/CHARACTER_MOTOR_BRIDGE.md) — driving `Humanoid` with your own
  character controller via `IRbxCharacterMotor`/`IRbxCharacterMotorProvider`
