# Changelog

## [Unreleased]

## [7.63.1] - 2026-12-02

### Fixed

- CoreAiUnity: a host-supplied chat timeout message is shown as returned, without the endpoint prefix (see the
  `com.neoxider.coreaiunity` changelog).
- CoreAiUnity: NPC speech bubbles are drawn again, and `CoreAiChatPanel.ReloadTranscriptFromStore()` re-renders a
  transcript whose stored history the host changed.

## [7.63.0] - 2026-12-02

### Added
- Characters have a face, as in Roblox: every spawned R6 character's `Head` carries a `Decal` named `face` on the
  front with the default smile, and scripts read and change it as `character.Head.face`.
- `HumanoidDescription.Face`, `Humanoid:ApplyDescription`, `Humanoid:GetAppliedDescription` and
  `Players:GetHumanoidDescriptionFromUserId`. Applying a description retextures the head's face decal.
- A built-in face catalogue with original art: ten faces (`smile` = 0, the default, then `grin`, `wink`,
  `surprised`, `cool`, `sleepy`, `angry`, `joyful`, `smirk`, `tongue` = -1 to -9; negative ids never collide with
  Roblox asset ids), a C# catalogue API and a `faces.json` manifest with English and Russian names next to the PNGs.
- `IRbxAvatarDescriptionProvider` on the Players service: a host supplies each player's chosen face; without one every
  player gets the default smile. Unknown ids fall back to the smile.
- The skill text tells the agent that characters have `Head.face` and how descriptions change it.

### Known limitations
- The binary multiplayer protocol does not carry `Decal.Texture` yet, so a remote replica can show a face decal
  without its texture.
## [7.62.11] - 2026-12-02

### Fixed
- The agent no longer drops a stray part into the world when it starts a task. Its system prompt told it to "add one
  visible part per edit" and showed `Instance.new('Part')` as the API example, so the model placed a part before its
  first real step. The prompt now limits creation to what the task requires, prefers read-only checks, and has the
  agent destroy any temporary object in the same call, even on error. A first-turn regression test covers it.

## [7.62.10] - 2026-12-02

### Fixed
- A world saved before 7.62.7 kept the old 400-stud zoom-out cap, so the player could still pull the camera far
  away in it. Loading such a world now reads that untouched default as today's 128 studs (Roblox's); any other
  saved cap is the author's and stays. A minimum zoom above the new cap is lowered to it; a pair that was saved
  invalid is still refused.

### Added
- The agent skill text has a pressure-plate recipe (`Touched` with a Humanoid check and a cooldown, CanCollide off
  for a walk-through zone). PlayMode tests cover the player's character walking onto and off a solid pad and
  through a trigger pad: `Touched` and `TouchEnded` fire for character parts.

## [7.62.9] - 2026-12-02

### Changed
- WebGL builds carry the material texture catalogue (138 maps, about 93 % of a built player) crunched: every map
  uses crunched DXT on WebGL, and the detail maps (roughness, cavity, metalness) are capped at 512 instead of 1024;
  colour and normal maps stay at 1024. The three metalness maps without a WebGL override get one. Other platforms
  are unchanged.
## [7.62.8] - 2026-11-28

### Added

- Ephemeral role turns can read live or caller-supplied conversation history and return a private
  result without appending transcript entries, persisting summaries or memory snapshots, or
  publishing a game command. Native provider requests retain the matching filtered tool definitions
  with tool choice disabled. Declaration-only bindings prevent execution of unsolicited calls.
- Hosts can capture a normal request's final provider declarations and replay them in an ephemeral
  turn across stage changes, including request-local tools that have since been retired.
- Live-history ephemeral turns use the normal compaction and profile projection policies without
  persisting either result.

### Fixed

- Hosts can attach a turn commit guard to prevent a late or unstarted AI turn from changing a retired
  conversation's transcript, rolling summary, or game commands. Tool dispatch checks the same lifetime
  after host-thread marshaling.

## [7.56.0] - 2026-10-28

## [7.62.7] - 2026-11-28

### Fixed
- The default camera no longer zooms out absurdly far: `StarterPlayer.CameraMaxZoomDistance` (and so each `Player`'s
  copy) now defaults to 128 studs, Roblox's own default, instead of 400. At 400 a mouse wheel or pinch could take the
  view so far out that the world shrank to a speck in the fog. A mod that wants a wider view still sets
  `CameraMaxZoomDistance` itself.

## [7.62.6] - 2026-11-28

### Fixed
- The composed display capture is no longer upside down on graphics APIs whose texture origin is at the top
  (Direct3D, Vulkan, Metal): `CaptureScreenshotIntoRenderTexture` lands the display flipped there, so the capture is
  flipped back while it is scaled. With 7.62.5 an agent in the Editor sees the game the right way up; WebGL is
  unchanged.

## [7.62.5] - 2026-11-28

### Fixed
- The 7.62.4 Editor capture fix was not enough: the texture capture at the frame-finish hook still read the Game view
  window. In the Editor the composed display capture now waits for the end of the frame, where the back buffer holds
  the game image, overlays included; players and WebGL keep capturing at the hook, and the hook path the Editor tests
  exercise is unchanged.

## [7.62.4] - 2026-11-28

### Fixed
- An agent looking at the screen in the Editor saw a black frame with a tiny upside-down game in a corner: the
  composed display capture read the Game view window's back buffer there (`CaptureScreenshotIntoRenderTexture`). The
  Editor now captures the game image itself (`ScreenCapture.CaptureScreenshotAsTexture`), overlays included; players
  and WebGL keep the render-texture path.

## [7.62.3] - 2026-11-28

### Fixed
- Block World inventory (`blockworld_inventory` 1.6.1): opening a bag of new blocks, a full bag and a reload no
  longer run out of the sandbox step budget. The painted block cubes share one precomputed row layout (a few hundred
  steps a cube instead of thousands), are warmed at start and painted two per frame; a slot waiting for its cube
  stays empty for a frame. A block whose cube cannot be painted falls back to its colour square again, while tools
  and torches keep no square behind their pictures. The cube image is named `ItemCube`, the picture stays `ItemIcon`.
- Default touch controls (`coreai_player_controls` 1.4.3) appear on a phone at spawn, as in Roblox: they follow
  `UserInputService.PreferredInput`, so a touch-only device shows the stick and the jump button before its first
  tap, while a touch laptop still waits for a touch.
- Block World HUD (`blockworld_hud` 1.6.2) on a phone: the status chips start right under the host's inset instead
  of half way down the screen, and the coordinates line no longer overlaps them (a stale offset from the time the
  phone hotbar sat at the top).

### Changed
- CoreAI's UI Toolkit panels (mod UI, chat, chat overlay, NPC speech, Hub, hints) blend see-through colours in gamma
  space (`PanelSettings.forceGammaRendering`, new `CoreAiPanelBlending.ApplyTo`), as browsers and Roblox do. In a
  Linear project a mod's `BackgroundTransparency` and CSS-styled overlays no longer come out far too transparent or
  washed grey; opaque colours are unchanged.
- Touch buttons look like Roblox's: `ContextActionService` buttons and the jump button are translucent dark discs
  with a white ring and a bold title; the jump and descend buttons show arrows instead of English words.
- Block World's Fly and Sneak touch buttons follow the Russian locale (`blockworld_build` 1.13.1).

## [7.62.2] - 2026-11-28

### Added
- `CoreAiMobileUi.TouchOverride`: a host can lay CoreAI's panels (mod UI, chat overlay, NPC speech, Hub hints) out for
  a phone or a desktop regardless of the device, for example an editor's phone preview; null follows the device.

## [7.62.1] - 2026-11-28

### Added
- `UiScreen:GetSize()` returns a UXML screen's size in its layout units, so a mod can line up pixel GUI (ScreenGui
  images) with UXML that scales with the window.

### Fixed
- Block World's hotbar pictures sit on their slots at any window size and on phones: they follow the UXML hotbar's
  scale, and the phone hotbar stays one row at the bottom instead of wrapping into two.

## [7.62.0] - 2026-11-27

### Added
- Block World's key legend folds into an "F1 · Controls" chip and opens with F1; the legend lists F1 itself.
- Every game starts with a finished look: the default look profile has more contrast (14), saturation (12), a little
  more exposure (+0.15 EV) and a soft bloom (0.5 from brightness 1); a game changes them in its own profile.

### Changed
- Block World's inventory and crafting screen: a dark rounded panel, painted cube icons for blocks (as in the hotbar),
  counts in the corner of each slot, recipe rows with the icon beside the name and a "needs a table" tag, a larger
  recipe list with a thin scroll bar, and every text in the host's language (Russian or English).
- Third person (V) is Minecraft's: four blocks back and over the right shoulder, so the crosshair stays free of the
  character.
- Sneaking leans a little further over a block's edge, and a block can be placed under that edge even when the round
  foot has settled into the cell below.
- A villager without AI says so in the player's language ("AI is off in this game"); the framework's reason goes to
  the output.

### Fixed
- A Lua `ScrollingFrame` scroll bar is as thin as its `ScrollBarThickness`; Unity's own 13 px thumb drew a thick bar.
- The block under a new player's spawn can be broken and built on: the invisible spawn pad no longer takes the
  crosshair.
- Block World's HUD translates the health counter and its "Building the world" veil.

## [7.61.3] - 2026-11-27

### Fixed
- Block World's changed mods (HUD, hand, world, inventory) bump their header versions, so worlds that already hold
  them receive the 7.58-7.61 fixes; before, the seeder kept the stored copies because the versions were unchanged.
- A portable guard (`bundled_mod_versions.lock`) fails when a bundled mod's source changes without a version bump.

## [7.61.2] - 2026-11-27

### Fixed
- Block World's HUD speaks the host's language: clock (Day/Night), mode, placed and broken counter, facing and the
  held item name follow `LocalizationService.RobloxLocaleId`; the key column of the help panel fits Russian keys.
- Hotbar pictures are 32 px so the slot number and the count stay readable above them.

## [7.61.1] - 2026-11-27

### Fixed
- Block World's torch icon stands upright inside its hotbar slot instead of lying corner to corner.

## [7.61.0] - 2026-11-27

### Changed
- CoreAI needs Unity 6000.6 or newer. Code paths for older Unity versions are gone; UI is always hosted by
  `PanelRenderer`. `CoreAiHubWindow.UiRoot` exposes the Hub's panel root.

## [7.60.0] - 2026-11-27

### Changed
- CoreAI needs Unity 6000.5 or newer: every UI surface is hosted by `PanelRenderer` (runtime UI and Lua ScreenGuis,
  chat overlay, Hub window, Play World hint, NPC speech bubbles, editor scene setup). The demo scenes and the
  `CoreAiHub` prefab now carry a `PanelRenderer` instead of a `UIDocument`. `CoreAiHubWindow` still reads a
  `UIDocument` left in an older scene.

## [7.59.0] - 2026-11-27

### Changed
- Unity 6.5+ hosts CoreAI's runtime UI and the chat overlay in a `PanelRenderer` instead of a `UIDocument`
  (`RuntimeUiDocumentSurface`, `CoreAiChatOverlaySurface`); older Unity keeps `UIDocument`. The surfaces keep `Root` and
  `RootChanged`; the root arrives through the renderer's reload callback. `CoreAiChatOverlaySurface.Document` is
  `Renderer` on Unity 6.5+.

## [7.58.3] - 2026-11-27

### Changed
- `HubModEditorPage.OnDestroyed` is public, so a host that shows the script editor in its own panel releases it.

## [7.58.2] - 2026-11-27

### Added
- `GuiService:GetGuiInset()`, `TopbarInset`, `ScreenGui.IgnoreGuiInset`/`ScreenInsets` (Roblox 1:1): a host reserves
  its top bar with `RbxGuiService.SetTopbarInset`, and game ScreenGuis lay out below it (Block World's clock and
  coordinates no longer sit under host buttons).
- One locale store: `LocalizationService.RobloxLocaleId` follows `CoreAiLocalization.Current`; Hub and chat captions
  relabel live when the host switches the language; Block World's key help in Russian.

### Fixed
- Block World hotbar blocks show painted isometric cube icons instead of flat colour squares; item icons line up with
  the slots next to the inventory button.

## [7.58.1] - 2026-11-27

### Fixed
- Block World on a phone keeps the hotbar at the bottom (between the thumbstick and the jump button), not at the top.
- An inventory button sits at the end of the hotbar (opens the inventory like E).
- The Explorer opens a script on a double click (as Roblox Studio does) through the host's script action, and its
  expand arrows use a glyph every UI font has (no more boxes).

## [7.58.0] - 2026-11-27

### Added
- Roblox place import (.rbxlx/.rbxmx everywhere; binary .rbxl/.rbxm in the Editor and desktop players only): the
  instance tree, scripts disabled until reviewed, asset placeholders, terrain loss report, world package entry point
  and an `import_rbxl` AI tool (off by default).
- Team arena shooter sample world written as Lua mods with the Roblox API only.
- Face and decal images up to 4096 px and 20 MiB, downscaled to 1024 px on the long side keeping the aspect ratio;
  larger images are rejected before decoding with one warning naming the size and the limit.
- Portable guard that keeps the repository text host-neutral.

### Fixed
- Touch-capable desktops no longer get the phone layout: the Block World hotbar stays at the bottom and the
  ContextActionService touch buttons (Fly, Sneak) stay hidden while keyboard and mouse are the input in use
  (`UserInputService.PreferredInput`, Roblox 1:1).
- The held item no longer floats at the bottom right in first person: it hides whenever the head is hidden.
- Block World hides a template's own spawn pad, so no grey plate stands in the block world.
- A fresh Block World stays unsaved until a real edit (generator bookkeeping no longer dirties a kept world).
### Fixed

- `RbxLocalizationService` and Lua locale reads now use the one `CoreAiLocalization.Current` store, so the documented one-call host path also translates the Block World help panel; locale ids are no longer written into world snapshots.
- Hub page titles and built-in widget captions follow runtime locale changes through `LocalizedCaption` and unsubscribe on destroy.
- `GuiService:GetGuiInset()` reuses its tuple and Vector2 userdata until the reserved area changes, so the Block World HUD heartbeat allocates nothing on an idle frame; `TopbarInset` and both locale ids are no longer saved into world snapshots.
- `GetGuiInset` uses the far edge of a `TopbarInset` whose minimum corner is below the top of the screen.

## [7.57.1] - 2026-11-27

### Fixed

- Missing package metas are restored; binary Roblox files are excluded from WebGL builds (IL2CPP).
### Fixed

- Block World's `BlockWorldLegacyColumns` is sampled as generator bookkeeping, so a fresh world stays saved until a real edit changes it.
### Added

- Host-fillable string tables for CoreAI's own chat command replies, Hub labels and widget captions, with English defaults, per-key fallback and runtime locale switching through `CoreAiLocalization`.
- Roblox 1:1 `LocalizationService`: scripts read `RobloxLocaleId` and `SystemLocaleId` (default `en-us`), and the Block World key-help panel follows the locale at load and while the world runs.
### Added

- `GuiService` is a real Roblox service: scripts read `TopbarInset` and both corners from `GetGuiInset()`, and a host reserves the top bar at runtime with `SetTopbarInset` / `ResetTopbarInset`. ScreenGuis honour `IgnoreGuiInset` and `SafeAreaCompatibility` alongside `ScreenInsets`, and the Block World HUD keeps its top-left text below the reserved area.

## [7.57.0] - 2026-11-27

### Known issue

- A fresh Block World writes `BlockWorldLegacyColumns` at the first streaming step, so `KeptWorld_FreshBlockWorldStreamingStaysSavedUntilARealEdit` still fails until that bookkeeping write is treated as derived terrain data.

### Added

- Agents can ask the player a question with answer buttons through the `ask_user` tool and continue the turn from the chosen answer.
- `UserInputService` touch events and properties, `ContextActionService` touch buttons, `UserSettings` touch preferences, and bundled Lua thumbstick, jump and camera controls make worlds playable on phones.
- `Decal`, `Texture` and `EditableImage` render images from HTTPS URLs, and rbxlx/rbxm world packages carry face images that load in native and WebGL players.

### Changed

- Answer-button choices keep their option descriptions and are budgeted before tool admission, including lifted tool feedback in a question turn.
- Touch gestures track a finger from press to release, respect UI ownership, and reuse cached vectors so warmed held frames allocate nothing.

### Fixed

- Clean streaming eviction and sampled progress no longer schedule autosaves; terrain holds, avatar placement and checkpoint writers survive streaming recovery and safety-pad reuse.
- Block World mining draws pixel cracks through `Decal` and `EditableImage` on all six faces of a cell, with a stable seeded pattern per face and ten stages that reuse one image set.

- Block World generates coal, iron, gold and diamond ore as ordinary Terrain cells (Slate, Limestone, CrackedLava and Glacier, materials the base game never places) in the stone of newly generated columns, with tiered mining drops. Ore is mined, dropped, worn against the tool and saved like stone. A world saved before ore keeps every column it saved (the resident and the edited ones) byte for byte with its old mining rules; land it had streamed out unedited regenerates with ore. Only those old columns are recorded, in one Workspace attribute (`BlockWorldLegacyColumns`), written under the streaming pause and its notice when the Workspace is full. Slate, Limestone, CrackedLava and Glacier placed in new land mine as ore too, and CrackedLava there is a floor a saved player can stand on.

- The Block World hotbar, inventory and recipe results show textured block previews and flat item icons. The recipe list reports missing ingredients, and status chips wrap on narrow screens. Kept worlds receive the newer bundled scripts. Missing images show a swatch. Cached image keys bypass resource path construction.
- Added an explicit image-input capability to LLM endpoint descriptors and HTTP route options.
- A GuiButton under an observe-only GuiObject (a hover overlay, a tap-anywhere listening frame, a listening child) still activates on touch and mouse while the observer receives the input events, touch action buttons included; an empty UI probe keeps the host pointer-over-UI report.
- The bundled player controls walk their movement keys without `pairs`, so a frame with held, unchanged touch input allocates nothing.
- When a modal, the Hub or a focused field takes the input, held GUI and touch-action contacts are cancelled, so the bundled Jump and Down buttons stop climbing or diving. A GuiObject that only listens to hover no longer marks desktop clicks and mouse movement processed.
- Opening a UI panel or modal over a held world finger now cancels its pan, pinch and long-press timer and marks the rest of that contact processed. A world tap released over UI fires `TouchTap` with `gameProcessedEvent` true and no world action, and a finger that began a pinch or rotation can no longer long-press. `Active = false` GUI objects receive `InputBegan` without sinking 3D input, non-interactable touch action buttons cannot be pressed, and host C# code can connect `(InputObject, gameProcessedEvent)` signals without a per-delivery argument array. The bundled controls cache their climb and descent directions, and `UserInputService` method reads from Lua no longer allocate a closure.
- Kept touch ownership through buffered delivery and cleared contacts on input source changes. Independent fingers can long-press and pan. GuiButton activation carries the live touch, and camera rays use device-safe viewport coordinates.
- Propagated captured UI input to world-tap flags, routed desktop mouse lifecycle events to Roblox GUI objects, and refreshed live touch input each frame. Long press starts as soon as a finger qualifies.
- Added touchscreen input and gestures, Lua thumbstick and jump controls, touch action buttons, and Block World touch building.
- Buffered touch samples by device time, added grouped gestures, and resolved touch buttons against the visible UI before world interactions.
- Tracked UI ownership through each touch, separated default Jump and Down from the seven action slots, and added touch preferences and Block World torch placement and ledge protection.
- Removed warmed Lua touch dispatch allocations for raw touch and context actions, and reduced subscribed gesture allocation with smaller point tables and immutable vector reuse.
- Used Roblox touch taps for Block World fallback, corrected pinch and rotation velocity units, and reused vacant touch-action slots.
- Reported touch rotation angles in degrees, kept CAS buttons available alongside other input devices, and cleared held movement and jump timing across touch mode and device changes.
- Preserved the finger-down control through buffered delivery, measured long presses from each finger's own start, and made Camera.ViewportSize report the logical device safe area. CAS GetButton can wait for PlayerGui.
- The Agent prompt again names the exact `read_skill('Rbx API')`, `read_skill('Lua Modding')` and `read_skill('Full Lua')` calls with a section example, and again forbids the invented `game.rules`-style APIs; both were lost when the project-file rules were added (448 of 500 prompt tokens).

- Publish copied Explorer branches after source registration, start eligible copied scripts through the ordinary lifecycle, and bind new source editors by instance identity.

- Match Studio clipboard root semantics, register copied modules for lazy require, and preserve unsaved skill documents across Explorer refreshes.

- Add an Explorer clipboard, world undo, script creation from the hierarchy, and mod management inside Explorer.
- Add an optional world Skills branch with gated document editing and session-scoped availability controls.
- Preserve the previous WebGL checkpoint and journal for background, explicit and pause or quit saves.
  Prune older files after exact browser readback and an idle mount. A missing receipt has a two-minute
  deadline even if Unity keeps flushing, and the HUD offers a retry. Confirmed loads without a receipt
  owner can replace or clear selections while cleanup waits for global IndexedDB idle. A tracked busy scan
  gets a five-second grace period. Hosts that hydrate untracked storage before their first sync can
  authorize startup cleanup. Exact receipts confirm kept saves even when flush telemetry is unknown.
- Block World moves avatars the host created before the world mod, the local player's and other players', onto the selected SpawnLocation and clears their velocity where the host supports `AssemblyLinearVelocity`, keeping the same character and Backpack. Characters spawned while the world runs carry `BlockWorldSpawnedHere` and keep their place on re-enable or reload unless terrain covers them. A startup timeout after the character was released still uses the safety SpawnLocation. `Humanoid.FloorMaterial` ignores colliders the body cannot touch (triggers, collision groups, ignored layers) and colliders the probe starts inside. `LoadCharacter` clears the Backpack and resetting PlayerGui children only on a respawn, as in Roblox, decided per player even after an unload; the first spawn keeps what scripts placed there before it. `Humanoid.FloorMaterial` is read-only to scripts.
- Collidable `SpawnLocation` pads support Block World startup immediately. Noncollidable pads wait for their terrain column. The loader waits for `Humanoid.FloorMaterial` or the startup timeout, and reloading the world mod preserves a live character and its Backpack.

- Enabled mods start by header or category priority, with install order breaking ties. Block World loads the local character once the spawn column is ready and starts remaining mods with HUD progress. Startup faults and the 20-second ceiling open the loader and provide a safety platform. A late world publication starts its own check, a stopped spawn owner returns respawns to the host on every stop, and transient startup diagnostics stay out of saves. Confirmed replacement starts server producers before clients.
- Retire checkpoint buffers on world changes, age out unused buffers after three checkpoints, and reuse the encoding pacer for unchanged checkpoints.

- Checkpoint buffers grow to the observed working set, including large source entries, and evict excess buffers in paced units.

- Mod source caches detect size changes in timestamp-preserving external edits. Checkpoint entry buffers return to a bounded private pool without clearing their capacity on the player loop.

- Reuse unchanged stored Lua sources and parsed manifests, keep scheduler-driven Lua resumes independent of Unity synchronization context copies, and reuse warmed checkpoint entry buffers. Terrain reads that discard all results skip building Lua snapshots.

- Characters use concrete `SpawnLocation` parts. Enabled neutral or team-color-matching pads are picked uniformly. Auto-assignable teams balance new joins, team roster events report checkpoint changes, and wire v2 replicates spawn pad settings and player team state. `Player.RespawnLocation`, timed ForceFields, and world-package round trips are supported.
- Worlds carry UTF-8 project documents through saves, undo and project archives. New worlds start with an editable English root `AGENTS.md`. Agents resolve nested instructions, use permission-gated file tools, and follow the project language for agent-facing files. The public encoder filters private files. Attachments follow instance identity, kept worlds journal project edits, and earlier world-stored skills open in the same file namespace. Lowering write limits keeps saved documents loadable.

- The Lua editor reports inherited Roblox members according to the observed receiver when availability varies by class, including properties kept in Seat and VehicleSeat state.
- The interaction frame pump resolves the sole local player without allocating a player list.
- Zeus closes every round on teardown, and while it is on it removes a Folder recreated under an id it issued in this session for a closed round (only that class and only ids kept in its own state, never ids read from Workspace attributes: a Model, a stale id from a saved world or another mod's instance stays; with Zeus off it does not watch the Workspace at all). Its round list no longer grows by one closed round per trial. Still open: a trial source or draft written after Zeus stops stays, disabled by its guard, until the next Zeus cleanup pass. The sliding after an off-centre landing (TODO 117) is not fixed; an earlier attempt was reverted.
- `ReplicatedFirst:RemoveDefaultLoadingScreen()` works as in Roblox: it lifts the platform's default loading screen (the WebGL page loader); the rest of `ReplicatedFirst` stays a data stub. It returns no values, as in Roblox. The Block World calls it when the first view is built, so a WebGL player sees one loader instead of the page loader followed by the in-game "Building the world" veil, which stays under the page loader and shows on its own only without one (native player, Editor). `BlockWorldDemoModule` carries the world mod's column counts onto the page bar ("Building the world 2 of 4") and lifts the loader at the first view also for an installed older world mod; `blockworld_world` 1.6.9 and `blockworld_god` 1.1.1 reach existing installs and saved worlds.
- Reconciled the 2026-11-20 bug backlog for Block World Lua mods, Build and WebGL, and Documentation. Rewrote MoonSharp-era Lua XML summaries, clarified the Rbx API coverage claim and the ChatOnly memory recipe, and documented that remembered keys live in unencrypted PlayerPrefs.
- `Players` never gives two live players one UserId: the session counter skips a UserId a transport-admitted account holds, and an account whose durable UserId a player on the server already holds, or a join still building its player has claimed, is refused with `NotAuthority` (TODO 2795).
- `LuaCsModStackOptions` forwards the remote scheduling ceilings (per-sender and all-senders remote admission, the four induced-work numbers) to the scheduler, and the per-sender remote admission budget is now a runtime setting (`ModScheduler.ConfigureRemoteAdmissionBudget`) instead of a fixed 32 (TODO 2836).
- A disconnect reached from a scheduler thread releases the departed actor's mods at the end of that scheduler frame, so a host that pumps only `ModScheduler.Advance` (never `Tick`) no longer keeps them loaded (TODO 2632).
- `ModScheduler` caps remote-admission handler threads of all senders together (default 1,024, runtime-changeable with `ConfigureRemoteAdmissionBudget`), so many senders inside their per-sender budget can no longer fill the emergency thread ceiling (TODO 2841).
- `typeof` reads the typed tag of the datatypes the bindings box (`Vector3`, `CFrame`, `Color3` and the other Rbx datatypes) and of the `TweenInfo`, `RaycastParams` and `RaycastResult` carriers, so a renamed or host-supplied metatable cannot change their answer; untagged boxes such as `Region3`, `Content` and `EditableImage` still take it from the metatable's `__tostring` name (TODO 2792).
- Raw LuaFunction registrations translate CLR failures into Lua errors without leaking host exception text (TODO 2629).
- `LuaCsModStackOptions` exposes the emergency registered-instance ceiling so a host can lower it at composition time (TODO 2636).
- The tag store enforces the saved-world per-instance tag cap; clone still copies existing tags verbatim (TODO 2724).
- A replication patch that swaps tags on a replica already at the tag cap applies its additions after its other members instead of being refused as a protocol violation. Members still apply in order up to a refusal, so a refused patch removes only the tags listed before the member that refused it, as before, never one listed after it (TODO 2724).
- `Vector3:Lerp` interpolates in double precision, so large finite coordinates stay finite, including Roblox extrapolation with alpha outside [0, 1]; only a result outside float range is infinite (TODO 2769).
- `execute_lua` renders a returned table at every level (to 64) as plain JSON; a function or live value is described in place and a cycle is marked, instead of the whole table turning into its address past four levels.
- Self-repair keeps the whole answer of a repair turn through either runner (`ChatOverlayHostTurnRequest.MaximumAnswerCharacters`, 0 keeps the whole answer; the default stays 4,000) and whole errors in its log lines and history note. `LuaModSelfRepairCoordinator.MaximumHistoryNoteCharacters` is obsolete and read by nothing.
- A lead-chosen sub-agent task id is kept whole; `OrchestrationPlan.MaxTaskIdChars` is obsolete. A task journal keeps a world change's whole result for replay within `SubAgentTaskJournal.RetainedChangeResultChars` (runtime, default 1,000,000; past it the oldest results keep a preview and an evicted note), shows a change's arguments whole in the recap and names the repeat that replays its result.
- `NpcText.Clamp` marks a cut with an ellipsis; Full tool history deduplicates by normalized text only up to 256 characters.
- `AgentConfig.AskWithCallback` no longer calls back for a failed turn, and an overload with a `CancellationToken` never calls back after the caller ends. A stopped streamed turn releases serialized tool calls waiting behind one that ignores the stop. An `execute_lua` summary stays within its 200,000-character budget across all return values: a wide table stops with a note, a table with holes is an object, a long string is cut before it is escaped, and a cut value names its exact count. A journal receipt of a dropped change keeps a hash and a bounded argument preview, never the call, and receipts count against the same `RetainedChangeResultChars` cap (the oldest go last, after every whole result).
- `CoreAISettings` override getters read under the reset lock. Token calibration no longer learns from a tool turn's cumulative prompt total when the client reports no last-roundtrip prompt size.
- Self-repair keeps the whole player instruction by default. An opt-in `MaximumCharactersLimit` cuts with a marker naming the chat-history retrieval path; the old `MaximumCharacters` constant (0) is kept for source compatibility.
- A leaf GUI rotation updates its cached transform without laying out the screen; a parent's rotation still relayouts its children.
- A player can delete a confirmed manual world slot from the World page, freeing the create-once cap without overwriting a save. `IRbxWorldManualSlotDeleter.DeleteManualSlotAsync` reports Deleted only once the store's persistence confirmation (WebGL: armed browser storage) covers it; an I/O failure is a failure with its reason, not "not found".
- World capture records a live Workspace.Gravity write instead of the host's startup gravity.
- A script's `workspace.Gravity` write advances the Workspace revision as other saved properties do, so a kept world records a gravity-only change; a capture spread over frames reads gravity when it ends (`RbxWorldPackageCaptureContext.LiveGravity`).
- `ILuaModSourceReservation` (implemented by `FileLuaModSourceStore` and the world session's store): a first load holds room for its new source until it ends, so two first loads running at once cannot both take the last place under the world-package mod limit. Holds are counted per id (a refused duplicate never gives back the original's room), each load gives its hold back exactly once, and a release never throws or waits for the store's root.
- A world package accepts any finite Workspace.Gravity (negative ones included, as Roblox allows), and a load or restore applies the saved gravity to the new world before its mods start; a build before this one refuses a package with negative gravity.
- A bare `LuaCsModRuntime` asks its source store's admission rule (`ILuaModSourceAdmission`) before a first load runs its chunk, so a mod past the world-package mod limit is refused with the store's reason instead of running without a stored source.
- `manage_skills update` with a blank `tool_names` keeps the skill's tools; only an explicit `[]` clears them.
- A migrated earlier-version rolling summary is stored within the summary budget, its cut line included (it was up to a few tokens over).
- A kept world's day-cycle sample (`ClockTime`/`TimeOfDay` only) no longer shows "Unsaved changes" or raises the leave guard, and the browser readback of a clock-only record shows no "Saving..."; it is still recorded every 15 s. Any other Lighting edit (Brightness, Ambient, fog) is an unsaved change until recorded, volatile per property; restoring a saved Lighting block is no edit, and an appearance edit batched with a clock write in one mutation still counts (`RbxLighting.TakeChangesSinceLastTake`).
- A kept-world checkpoint whose last sliced capture was invalidated goes straight to one consistent pass, instead of paying a wasted sliced pass first, only when the current world (at most 4,096 instances and 1,024 Terrain chunks) fits 8 ms at the last measured cost per unit.
- `ProximityPrompt`, `ProximityPromptService`, `Seat` and `VehicleSeat` are real Roblox instances in the headless and Unity Lua runtimes: range, line of sight, hold, exclusivity, occupancy, seat axes and dismount cleanup work from unchanged scripts.
- ClickDetector, prompt and seat members are covered by portable engine-free and Lua-tier regression tests, with the pinned runtime surface and skill sources updated.
- A Seat is a Part (`IsA("Part")`, `Touched`), and `humanoid.Sit = false`, a jump, death or a destroyed seat frees `Seat.Occupant` before `Seated(false, nil)`, so the next rider can board; `Occupant` and `SeatPart` fire their property signals.
- ProximityPrompt follows the Roblox payloads (`PromptShown(inputType)`, service `PromptShown(prompt, inputType)`, hold events only for a positive HoldDuration), honours Exclusivity, `ProximityPromptService.Enabled` and `MaxPromptsVisible`, adds `InputHoldBegin`/`InputHoldEnd`, needs a new key press, and works before any script asks for the service.
- Prompt line of sight is cast from the camera with the prompt's parent and the character excluded and is clamped to the 15,000-stud ray limit, so a huge `MaxActivationDistance` no longer throws from the frame pump.
- `Style = Default` prompts get a built-in screen card (key or gamepad button, ObjectText, ActionText, hold bar) on the runtime UI host (`CoreAiProximityPromptBindings`), one card per shown prompt.
- Worlds keep interaction state: Seat, VehicleSeat and ProximityPrompt save their scripted properties (a disabled seat reloads disabled), and worlds saved while these classes were data stubs still load, their seats' BasePart members becoming Part state.
- `seat:Sit(humanoid)` returns nothing in Lua, as Seat.yaml declares; read `seat.Occupant`. Destroying a seated Humanoid frees its seat.
- Worlds saved while Seat and VehicleSeat were data stubs load even with out-of-range part values (a Transparency of 2 is clamped to 1, a NaN size axis takes the default); members these classes do not model yet (CastShadow, UIOffset, the surfaces) stay readable and writable as before and are saved.
- Prompts and seats ignore keys typed into a TextBox or the chat, and a key still held when the field closes needs a new press; OnePerButton groups by the gamepad button for a gamepad player, and the button that switches the device presses at once; a press held on a Default prompt card holds the prompt (a quick click triggers only one without HoldDuration); past the host's element limit the nearest prompts keep the cards that fit. Startup with 10,000 prompts tracks them through a set (perfbench `prompt-startup-10000`).
- `ClickDetector.RightMouseClick` fires on a right click, and ButtonR2 activates a ClickDetector at the centre of the view, also while the mouse pointer rests on a panel.
- `PromptShown` reports the player's last input type (Keyboard, Gamepad, Touch); Attachment prompts use the attachment's world position; choosing the shown prompts is linear (1,000 in-range prompts: 116 us per frame, 0 B, perfbench `prompt-thousand-frame`).
- VehicleSeat axes are written only for the local player's rider (W/A/S/D and arrows); the interaction frame tracks prompts and seats by registration and allocates nothing (1.3 us for 8 prompts in perfbench `prompt-and-seat-frame`).

- Added engine-free thread-pool and host-pumped schedulers for managed work items and unmanaged range kernels.
- Work schedulers pool submissions, deliver managed range faults through the awaitable, and publish sliced completions outside the compute pump.
- Host-pumped work dispatches late continuations and subsequent yields through the same queue.
- A throwing continuation is reported and the queue continues delivering callbacks.
- Native world package checkpoints perform detached package validation and encoding on the worker.
- Forced-slice native checkpoints advance validation, size proof, and encoding in PlayerLoop units. An urgent native encode finishes on the calling thread. Web checkpoints keep the existing frame pacer and finish-now path.
- The lightweight chat send path refuses an over-limit line with `ArgumentException` instead of silently sending a cut one; its XML contract states this and in-repo callers precheck the limit before starting a turn.
- Hub Mod Logs labels are focusable for Ctrl/Cmd+C but use `tabIndex = -1`, so selected diagnostics copy to the clipboard without adding a Tab stop per line.
- Mod tree Up/Down navigation moves focus between row actions even though the recycled ListView wrapper is out of the tab order.
- Mod tree rows keep the ListView wrapper out of the tab order, so keyboard focus lands on an actionable row button.
- Default mod compositions accept an explicit mod-source root; a PlayMode or host composition can keep mod sources out of the player's save folder.
- Warmed Lua reads of Instance members and methods allocate nothing: the AI, DataStore and HttpService surfaces answer their own members through hooks on the mod context instead of wrapping the instance metatable (each wrapper forwarded every other read through `CallAsync` with fresh arrays, 120 B per read), `ContextActionService`, `UserInputService` and `Camera` readers no longer build a closure or a `Class.Member` string per read, `Enum.Type.Item` no longer allocates its error-suggestion closure, and `Part.Shape` no longer formats its enum name.

## [7.56.5] - 2026-11-25

- Record a live kept-world checkpoint that changes every frame: a sliced capture invalidated by concurrent edits now falls back to one consistent one-pass capture instead of failing after three retries.
- Deliver an asynchronous MCP `execute_lua` result in a WebGL player: the tool and the RPC dispatcher now publish the result with the host context cleared, so their context-free continuations resume instead of waiting on a thread pool the browser does not have.
- CoreAIMods reuses unchanged spatial userdata, pivot and hierarchy scratch, and raycast hit buffers.
  Warm Lua Heartbeat and contact delivery use typed arguments, and the standard tween host writes
  interpolated values without boxing. Thin `ReadVoxels` snapshots use smaller array storage, and
  fixed single-result calls skip the occupancy table.
- Apply the archive import policy's owner and capabilities when replacing a running mod, and restore the exact live authority when an import rolls back.
- Run the production G10 composition outside Unity with an owned temporary storage root and deny-all HTTP policy; remove the root on disposal.
- Stop paced Lua startup on script disable while preserving the objects already built.
- Mod-log pages advance their cursor only through delivered entries. Polls at the latest cursor avoid allocating query results.
- Stopping a live mod chat applies the same session background-job policy as overlay chat.
- Runtime Lua repair keeps complete diagnostics and source lines in its repair prompt.
- Delegated task context and reports are delivered whole by default; hosts can still set runtime caps.
- A forwarding world-history provider keeps the bound world ID, so a copy from another world is refused.
- A source-line refusal keeps its line number and a typed flag when the context safety net cuts its text.
- A defaulted context window no longer overrides the host's tool budget; an enforced ChatOnly role refuses per-call tools.
- Tool parameter schemas escape names and descriptions; agent memory exposes separate chat and long-term clear APIs.
- Role-id guards cover builder construction, tool lookup and history configuration.
- An NPC turn's timeout is now idle-based: provider chunks re-arm it instead of cutting active output.
- `get_mod_logs` accepts the documented `runtime_error` severity alias.
- Slice kept-world snapshot capture across player frames and retry when the world registry changes during it.
- Give the gated-edit backup capture its own browser budget so a large world no longer runs out the 2 s preparation deadline.
- Confirm kept-world browser writes while the mount is busy and report a real receipt timeout through automatic retries.
- Keep save encoding within a fixed frame budget on WebGL, encode on a worker on threaded players, and reuse segmented Terrain output.
- Compact covered Terrain journal edits periodically and stage the journal tail before replacing a checkpoint.
- Block World sand reacts to build edits and checks loaded columns for direct terrain writes. Sneaking holds at
  ledges, and terrain placement probes keep low roofs out of the ground search.
- Block World reuses minimap strips and pixel geometry, caches targeting and lighting data, and reduces temporary
  tables and formatting in the streaming and UI loops.
- Zeus assigns distinct trial kinds, persists the next kind across saves and logs the real reach/place kind of
  talk-only trials. Marlow can quote a one-order discount that expires on time or with the next order; Brick and
  Torch bulk orders already sit at their floor.
- Fix the ground probe's two-block hill case, keep the sneak edge probe allocation-free on warmed frames, hold
  ledges on touch by latching the motor's last direction, and bound the falling sweep's height. Report distant
  terrain edits through `BlockWorldCellChanged` from build, autopilot and the building skill.
- Assert allocation budgets for warmed sneak frames, the minimap step and the many-column falling sweep. The
  falling sweep now uses about 27 KB/frame instead of 160 KB; the minimap's Lua side adds no geometry per warmed
  frame, while the remaining ~246 KB per step belongs to the one ReadVoxels bridge call s2-perf owns.
- Add inert Roblox data stubs with typed properties, signals, clone and world-package persistence,
  plus every pinned Roblox enum and enum item.
- Explain `Instance.new` refusals with a class-specific support status and the live creatable-class list.
- Add data-only `Axes`, `Faces`, `Vector2int16`, `Vector3int16`, `Region3int16` and `PathWaypoint` constructors.
- Add a runtime World Explorer with recycled instance rows, script controls, editable properties and
  attributes, and the existing script, log, and save tools.
- Bind a newly authored source to the unbound script opened in the Explorer, including LocalScripts, and
  copy the stored source with a fresh id and inactive manifest when duplicating a bound script.
- Keep About, Edit, Export, enable, capabilities, mod enable/disable and bundled update reachable from the
  Explorer row menu, with mouse, touch long-press and keyboard routes.
- Measure idle Explorer ticks at 0 bytes/op on 2,048 and 16,384-instance fixtures, and check the Mods row
  focus fixture against the row that actually holds focus under Unity's ListView composite.

## [7.56.4] - 2026-11-20

- Zeus surveys Block World and authors a new Lua mod for each trial, with HUD progress, a timed outcome,
  a single reward on success, and immediate prop teardown.
- Preserve pending trial cleanup across saves and distinguish authoring errors from player outcomes.
- Keep new trials running through cleanup backlogs and remove trial props and scripts after reparenting.
- Dispatch Lua SubAgent and TextGenerator requests after the calling coroutine yields, keeping cold model and tool setup outside its resume budget.

## [7.56.3] - 2026-11-20

- Let sub-agents call the exposed functions of a tool wrapper granted by the host, including `camera_capture`.
- Extend the Block World WebGL shader recorder to cover procedural Parts, block terrain, water and torches.
- Flush pending kept-world terrain and retained instance changes together on pause, quit or scene disposal.
- Keep the selected model across Chat Completions and Responses retries. Apply the selected GPT model's
  reasoning schema through compatible proxies and report sanitized provider errors with their HTTP status.
- Allow routing profiles to override endpoint Thinking for each request.
- Use Responses for native tools on GPT-6.2 Sol and Astra when the API surface is Auto. Explicit Chat Completions
  pins can send native tools through a compatible proxy. GPT-6.2's lowest supported Thinking level is Low.
- Lua API warnings use the host's live AI settings and the mod's effective capabilities. The catalog now recognizes
  the composed `TextGenerator` and `DataStoreService` APIs.
- Lua mod starts report each statically identifiable unsupported API with its source line and runtime
  workaround in the first result, including failed startups.
- Lua availability analysis reuses lexer buffers and writes startup diagnostics directly to JSON.
- Startup diagnostics yield between scan batches outside the mod authorization lock. Mod tools return a
  report receipt when the model's result budget requires a compact reply.
- Startup API recovery guidance follows the report receipt. Source reads keep their pagination guidance.
- The default build agent allows required planning, delegation and checks before its first small, safe edit.
  It makes visible progress that turn or names the blocker. Prompt tests budget the assembled Agent prefix
  and common build and NPC skill reads.
- The Rbx API skill checks terrain support at the requested elevation and probes the full box in bounded
  tiles, including parts in nested models. It also covers dimension planning, vehicle boarding and
  timer-driven AI characters.
- Lua examples cache grid positions and checkpoint scores on landing. The GUI and lighting examples
  explain how to profile dirty-strip voxel reads and timed property writes.
- Verify installed effects through live observations and mod logs. Check HUD additions against existing
  ScreenGuis for overlap and clipping, and check moving signs from stock third person.
- Scope worker continuation to the admitted world lifetime. Reserve shared worker tokens against the prompt estimate
  and finite output cap before every provider dispatch, including retries.
- Validate `finish_task` without coercion. Append queued reminders and live mod diagnostics to the request tail.
  Refresh the live log cursor before publishing the lead's answer after mod writes through either tool surface.
- Workers submit typed outcomes with `finish_task`. Reported blockers pause automatic continuation and reach
  the lead with the next action. Text outcome markers are a fallback for endpoints without native tool calling.
- Strip worker outcome markers from presented reports, remaining work and blockers while preserving the task state.
- `agent_start` returns a stable `task_id`. Team controls use the ID to resume or close a task, and a same-world
  label conflict identifies the paused task. Plan retries also carry work forward by ID.
- Lead chat turns ask for immediate delegation of independent mid-turn requests and repeat an unacted line
  once after the configurable request count. Lead replies can use live errors from mods changed by the lead or
  its workers. Sub-agent status uses one row per task with expandable details.
- Plan and Team workers reserve shared token capacity before dispatch and settle each step against provider usage.
  Streaming adapters can mark tool-batch boundaries independently of when they send tool traces.
- LuaTools turns offer only Lua handlers and validate raw native arguments. Queued asks keep the configuration
  accepted with the turn, and each Lua agent has an independently encoded memory key. Trusted bundled sources can
  receive their requested Ai capability through host composition. Block World trades require verified chat input.
- Lua agent polling reuses its buffers, and each mod environment reuses the Lua tool callbacks. The Block World AI
  samples cache scene references and reuse the lightning effect. Trial checks run on a 100 ms timer and the
  merchant reuses the encoded listing while the inventory is unchanged.
- Lua mods can create and reconfigure private AI agents while a game runs. LuaTools agents call the mod's validated
  Lua handlers. Hosts can also grant SubAgent mode for in-game tools, isolated memory, cancellable runs and attributed
  world changes. Lua sub-agent runs report completion through `finish_task`, with a text fallback for text-tool
  routes. Block World includes two opt-in AI samples.
- Kept worlds drain queued mod source edits on pause or quit when the mutation gate is idle. The last confirmed save time stays
  available during later writes and failures, and healthy saves leave the HUD warning field empty.
- World capture avoids temporary child and attribute copies. Save timing scopes no longer allocate,
  and package writes yield before a flush when their frame budget has been spent.
- The MCP bridge rejects polls, replies and detaches from earlier attachments of the same player.
  Use the bridge script shipped with the player build.

- Repeated world-history checkpoints reuse stable paths and member lists while preserving earlier published entries.

- WebGL day and night transitions keep the directional light enabled at zero intensity, avoiding
  a main-light enable change at the horizon. Hosts can configure this on the Roblox lighting sink.

- Roblox lighting updates expose a Profiler marker for measuring day and night transitions alongside saves.

- Kept-world saves coalesce agent source changes, batch package writes, and move WebGL autosave encoding
  behind edits. The save state reports a bounded browser readback failure and the last completed save time.
  Runtime timing logs are available for history and persistence.

## [7.56.2] - 2026-11-19

- Failed Lua mod loads, writes and edits keep a bounded local draft under `drafts/`. Editing a draft retries the
  load. Installed source stays under `mods/`, and paced starts publish source and revisions after startup succeeds.
  Drafts reopen with their save slot and remain available when source storage or draft removal fails.
  Mod-only archive imports wait for paced startup before replacing the installed source and keep a draft on failure.
  The Hub stores a paced enable and its capability grant after successful startup, including with runtime auto-persistence off.
  Tool-loop compaction retains verified draft locations. Header errors show a template, and unknown Roblox enum
  items suggest up to five valid names.
- Sub-agents confirm completion with `DONE:` and describe remaining work with `NOT DONE:`. Team mode continues
  incomplete work on the same member within the no-progress budget and shows unresolved work as paused. Plan
  delegations return `done: false` and the remaining work to the lead. An unmarked reply gets one clarification
  when automatic continuation is enabled. The lead uses the hand-off to continue the work or take it over.
- The Hub chat uses the in-world chat's sub-agent status rows and keeps lead wake instructions out of player bubbles.
- Sub-agent outcomes come from the final assistant message. Incomplete tasks have a total retry limit and stay
  open across failed attempts. Leads can record a takeover or abandonment. Hub-only chats dispatch lead wakes
  and persist wake provenance separately from player input.
- Chat shows unresolved tasks immediately after the lead's reply. Tool-disabled wakes wait for the next
  tool-enabled lead turn. Closing a worker's task stops its background jobs, and only observed Lua world
  changes reset the unfinished-work progress budget.
- A repeated Team start resumes the worker when exactly one unfinished member in the same world
  matches the label. Plan retries carry forward the previous report and tool work within the same world.
- Buffered completions preserve visible prose with tools disabled and return empty final assistant text
  when a successful tool ends the turn.

## [7.56.1] - 2026-11-19

- The chat role offer list controls player selection. Hosts can still run known roles they configure explicitly.
  Removing a selected role stops its player turn and restores the configured default.

- Player chats offer only Agent by default. Hosts can offer or withdraw registered custom chat roles with
  `AgentMemoryPolicy.SetPlayerChatRoleOffered` while the game is running.
- Agents share a `world_history` tool for recent gated edits and paged details, including partial failures and undo.
  New copies get the eight latest changes in their brief. `delegate_task` returns the IDs and summaries
  of edits the copy made, including when its run fails.
- Tool result delivery uses the normal window reserve when the output ceiling spans the context window.
  Refused bodies stay out of replay history across compaction recovery and later transport failures.
  A context rejection after only uninvoked tool calls remains eligible for provider fallback.

- A new `file` tool reads and changes text by path, the way a coding assistant works with files: `mods/<mod_id>.lua`
  is a mod's source, `skills/<name>.md` a skill's main document, `skills/<name>/<document>.md` a further one, with
  `list`, `read`, `search` (the lines that hold a text or a regular expression), `edit` (exact replacement of part
  of the text), `write` (the whole text; it creates a mod or a skill that does not exist), `delete`, and for mod
  folders `mkdir` and `move`. Its arguments are named as in the file tools of coding assistants (`file_path`,
  `old_string`, `new_string`, `replace_all`, `offset`, `limit`, `content`, `pattern`).
  Each call is carried out by the `manage_mods`, `manage_skills` or `read_skill` of the same request, so the same
  permissions, per-agent gates, limits, live reload and revisions apply, and a read-only turn or an allowlist that
  leaves the owning tool out leaves it out of `file` too. `list skills` shows every skill the agent can read, the
  game's own included, and marks the ones it may change. A path that names a folder the mod is not in is refused.
  The tool is not offered over MCP and refuses a call that does not come from an agent's request.
- `manage_skills` gains `edit` (change part of a skill by exact text) and `update` with `section` (write one
  further document of a skill). An agent no longer resends a whole skill to change a word. A skill's main document
  cannot be left empty, a change that would make the stored skill too large to load is refused, and an edit that
  leaves a further document empty removes it.
- Tool batches reserve room for delivery notices before sending. A context rejection can retry the latest
  results with a smaller budget without rerunning any calls. Role history replays context-limited deliveries
- Tool batches reserve room for delivery notices before sending. A route with no known window uses the
  configurable 32,768-token assumption for tool delivery. Role history replays context and hard-cap cuts
- Tool batches send minimum results when estimated room is tight and let the provider decide. A zero or unlimited
  window reaching delivery uses the configurable 32,768-token assumption. Role history stores receipts for
  provider refusals and replays accepted context and hard-cap cuts
  and the execution trace retains the original. Source pages fit a smaller configured hard cap and context-cut
  pages tell the model to retry from the same line. Line-specific refusals survive the hard cap whole.

- Tool result advisories preserve JSON, and the context-window safety net shares room across a batch.
  Structured cuts carry a partial delivery object or delivery error. The execution trace keeps the full body.

- Tool results and full tool history preserve the complete output by default. Results above `ToolResultWarnChars`
  (32,000 characters) carry a cost advisory and a gated host diagnostic. `MaxToolResultChars` is an optional hard cap
  with a default of 0. `read_skill` skips the advisory text and the hard cap. A finite model context budget can cut
  an oversized result with a context-window notice. Memory reads are complete at the tool, and the default source page
  budget is 8,000 serialized characters.

- Kept worlds detect frequently changing retained values and sample them with the next checkpoint. Streaming
  bookkeeping leaves the quiet period and leave guard alone once its cadence is recognized.

- Chat distinguishes HTTP key refusal from a server that did not answer. Endpoint errors give one setup action.

- Stale summary snapshots fail an explicit commit, and the chat compactor reports the conflict as an outcome.
  Buffered tool loops keep reasoning from accepted responses and discard it with rejected attempts.
- Failed paced mod starts switch off and report the failure even below the progress display threshold.

- Restored project-archive import for older terrain journals. A failed startup restore keeps its warning without
  arming the leave guard for the temporary world.
- Background job completions retry a wake when the outgoing chat turn still holds the slot.
- HTTP readiness preserves caller cancellation. Chat with no configured backend tells the player to press F2 and
  choose a model in AI Settings.

- Background Lua Undo protects independent player edits. Failed reloads and background Lua jobs report
  surviving world edits. Reloads persist the source before advancing revision history, and enabling a
  quarantined mod reports how to resume it.
- Kept worlds checkpoint mixed terrain and retained instance changes together. Retained attributes schedule
  saves, while driven Lighting is sampled on the checkpoint cadence. Older terrain-only journals reopen
  from their last full record with an explanation.

- Sub-agent skill calls check permission on resolved targets. Chat Stop preserves independent asks, per-call
  ReadOnly holds after orchestration, and worker jobs and Lua budgets use the conversation and full member path.
- Active worker limits cover queued and reactivated members. Parallel capacity changes admit waiting work
  immediately. Unresponsive requests release their slots, and unchanged observations no longer sustain stalled
  tasks. Plan roundtrip and automatic lead wake limits are optional.
- Mod edit refusals no longer add undo or backup records. Partial edits report live effects, snapshots keep
  the live source across storage failures, and Undo or world replacement expires affected task receipts.
  Kept-world changes arm the page-leave guard as they apply. MCP Lua execution uses the shared Lua limiter.
- Background tasks can report useful progress independently of their display text. WebGL queue signals can
  complete for a caller without a synchronization context.

- Auto confirms an advertised alternate API only after a usable reply and releases a learned route after repeated
  failures. Native readiness and Test use the same route and authentication as chat.

- Provider problems are redacted after decoding. Test connection checks for a model response on the
  resolved API surface, and readiness does not treat rejected valid requests as successful.

- Named HTTP endpoints retain the API surface, reasoning adjustments and tool capabilities learned from the server.
  Readiness checks use the declared or learned API surface when falling back from the model list.

- Chat errors give the failure category, mask echoed credentials while keeping the provider's explanation, and say
  how to recover. The player assistant exposes restored-session status to mod-drawn chats.
- Project archives apply their mod trust policy to manual saves, autosaves and startup saves. The import report
  identifies mods whose ownership or capabilities changed. Archive reads and local save staging run across player
  frames, with the complete save inventory published together and restored on failure.
- MCP `execute_lua` accepts `background` and returns the shared job receipt when a job context is available.
  It reports a refusal when background execution is unavailable.
- Failed paced mod starts discard their deferred work. Scheduled Lua threads can wait for an asynchronous host
  callback while the player loop continues.
- Persistent mods have a per-mod retained Lua memory budget across frames. Concatenation metamethods count
  toward the sandbox's native call-depth limit.
- `Workspace:Raycast` includes terrain water unless `IgnoreWater` is set. `Humanoid.FreeFalling` and
  `Jumping` fire their exit edge, and `Swimming` reports the character's swim speed.
- Block World conserves crafting overflow, refuses table pickup when the bag is full and checkpoints item transfers
  for live inventory reloads. Window blur cancels drags through the Roblox `UserInputService.WindowFocusReleased` event.
- Block World streams distant generated terrain out and reapplies edits when it returns. Streaming retries refused
  writes and follows actual travel. Falling sand validates and moves a pillar section in one terrain write.
- Block World uses the current placement face, keeps blocks and tables clear of villagers, and spreads torch light
  selection across frames. The hidden minimap pauses its work, autopilot runs in creative, and sleeves and Part
  mining crumbs are more visible.

- Reverting a disabled mod commits the selected source without enabling the mod or changing its grants.
- In-world chat handles synchronous replies and sends queued player lines separately and in order. Rejected
  oversized input stays in the draft, retained conversation gets a startup notice, and `/stop` reaches idle jobs.
- Kept worlds confirm browser writes by reading the latest record or journal stamp from IndexedDB. Unknown
  storage stays unconfirmed, timed-out writes show a failure, and `/save` can retry the same record.
- Roblox GUI geometry and offsets use screen pixels at any runtime panel scale. Graphics saves can be retried
  with the same settings after a write failure.
- The Hub chat starts on the Agent role, with its Lua tools, instead of SmartChat: `HubChatPage` hands the panel
  its runtime options before it enables role switching, which latched the panel's own default (SmartChat).
- Request history uses durable row cursors and retains uncovered rows through compaction and reload. `/compact`
  reports its committed outcome and can be stopped. Oversized streaming tool loops recover from completed work,
  preserve live steering and image feedback, and include summary usage in turn totals.
- Provider errors and recorded reasoning pass through diagnostic redaction. Buffered and streamed think filtering
  agree, and current-turn reasoning replay survives steering or camera feedback. Custom roles inherit an unlimited
  tool-roundtrip budget and hosts retain runtime caps and fallback policy.

- Block World HUD (`blockworld_hud` 1.4.3): the save chip tells changes that wait to be recorded ("Unsaved
  changes", the kept world's `pending`) from a record or browser write in flight ("Saving..."); both read "Saving...",
  so a world that kept changing looked like it never finished saving. "Saved" still means leaving is safe.
- Agent context budget: a sub-agent copy offered the lead's tool list (`SubAgentToolSet.SameAsLead`, the
  default) has the lead's start ceiling (`StartCeilingTokens`, 8000), because it sends the lead's tools and system
  prompt by design; a `Reduced` copy keeps `SubAgentStartCeilingTokens` (6000). `AgentContextBudgetOptions.
  SubAgentStartCeilingFor(toolSet)` picks the ceiling; both numbers stay runtime options.
- Added native Anthropic Messages with streamed and buffered tools, signed thinking, prompt-cache breakpoints
  and separate cache pricing. Auto keeps one route per endpoint and model after any one-time server-directed retry.

- WebGL world mutations keep their undo snapshots and return without waiting for the autosave queue or the kept-world record. `manage_mods edit` and `reload` report the live result and the browser storage status separately. A preparation timeout leaves the source and running mod intact.
- A chat whose endpoint cannot answer names it the way the player knows it: "The endpoint 'gpt'
  (https://api.openai.com/v1) is not answering: <reason>. Open AI Settings > Model to fix it or pick another endpoint."
  with the profile id only trailing; the sentence travels as CoreAI-authored text, so the in-world chat shows it too
  instead of "No assistant backend is configured". The readiness probe says what it asked and what came back
  (`GET /models -> 404, POST /chat/completions -> 500, ...`), checks a 5xx to its empty body once with a one-token
  valid request (llama.cpp answers a missing `messages` with 500), reports a fetch it could not read (WebGL: a
  CORS-hidden answer, a network error, Unity's bodiless 500) as "No reply" instead of an HTTP status, and waits 20 s
  instead of 5 (`LlmEndpointReadinessPolicy.DescribeSteps`, `DescribeNoReply`, `MinimalCompletionBody`).
- AI Settings has one path to a working chat: a **Model** tab (the Endpoints tab is folded into it) whose first line
  says which endpoint, server and model both chats use, a line that says when the form below is not what they use,
  one primary button named for what it does (**Save and use**, **Save**, **Saved**, **Missing: ...**), **Delete** for
  the edited endpoint, an optional name derived from host and model (`LlmEndpointDescriptor.DeriveDisplayName`,
  `DescribeForPlayer`), and inline warnings for a missing model or a key the server refused. An endpoint loaded into
  the form is used on Save unless **Use for chat on Save** is turned off. The chat panel's API button names the routed
  endpoint instead of "Auto".
- The mouse-wheel step of the Hub and the chat's message list is 1.5 times faster (27 on the desktop, 6 in WebGL,
  about the same distance per notch) and runtime-changeable in one place, `CoreAiWheelScroll`
  (`DesktopStep`, `BrowserStep`, `Follow`); `CoreAiHubWindow.MouseWheelScrollSize` still overrides it for one Hub.
- Hub switches: every Toggle in the Hub and the chat panel is a fixed 36 x 20 switch (dark track and grey knob on the
  left when off, accent track and white knob on the right when on, a yellow ring on focus, dimmed when disabled). The
  field rules had styled a Toggle's input as a text box that shrank with the row, so switches rendered as thin
  slivers and the Advanced foldout header as a filled bar; foldout headers keep their arrow. The Controls page has a
  Switches section with every state (`coreai-gallery-toggles`).
- `LlmConnectionCheckResult` reports three facts besides the verdict: `ServerReachable` (anything answered over
  HTTP), `KeyAccepted` (no 401/403) and `ModelAnswered` (the one short completion came back), with `LatencyMs` and
  `TimedOutAfterSeconds`; `LlmConnectionCheck.ShortVerdict` turns a result into a few words such as
  `Answered in 0.6 s by m` or `No reply: 401 wrong key`.
- Scripted vehicles can board through `Humanoid.Sit` and handle dismount through `Seated`. Default
  controls and Block World release input while seated, and Space gets up. `PlatformStand` suspends
  locomotion without a sit pose. The vehicle skill covers input capture, rider motion and camera restoration.
- Block World: the player's character looks like Minecraft's Steve in the view over the shoulder (new
  `blockworld_avatar` in `Samples/Block World/Player`): eighteen anchored parts in a Model in the character - shells over
  the Torso, arms and legs (the teal shirt, skin, blue trousers), short sleeves, grey shoes, a head as wide as Steve's
  with dark brown hair, eyes with whites and pupils, a nose and a mouth - placed from the limbs' pose every rendered
  frame, hidden in first person, the body itself untouched. `BlockWorldAvatar` false takes it off,
  `BlockWorldAvatarLook` picks "Steve" or "Alex" (the `LOOKS` table). The limbs keep R6's lengths.
- Block World (`blockworld_inventory` 1.5.0): drag and drop next to click and click - press on a slot, move past six
  pixels and let go over a slot for what a click there does (put down, add up to a full stack with the rest carried,
  swap), outside the panel to throw the stack on the ground in survival (creative puts it back), anywhere else to put
  it back; the carried stack is drawn at the pointer every frame (also after a click); closing the screen, or a release
  the page never delivered, puts a dragged stack back. It reads the pointer through `UserInputService` and the slots'
  `AbsolutePosition`: a GuiObject's own `InputBegan` and `MouseButton1Down`/`Up` are not built yet.
- Block World (`blockworld_build` 1.12.0): a Part in the world breaks like a block, one part a break - at once in
  creative, in survival in a time by its Material (`PART_BLOCKS`, then `BLOCKS`, or `BlockWorldHardness`) scaled by
  its size and sped up by the right tool, with cracks on the face and crumbs in its colour; it drops only what its
  `BlockWorldDrop` names, counts in `BlockWorldBroken` and raises `CoreAIWorldEdits`, and a model its last part left
  goes too. Bodies (any Model with a Humanoid), the Block World's own folders and `BlockWorldBreakable = false` keep a
  part whole. A block can be placed against a part's face. The gameplay skill tells the agent to build blocks from
  Terrain and to give Parts a Material.
- Block World (`blockworld_build` 1.11.0): a creative flight ends as in Minecraft when it comes down onto the ground
  (Left Shift held, or sinking): the character stands, or swims on at the bed of the sea. Flying low without coming
  down, brushing a wall and rising under a ceiling fly on. The platform's default controls keep flying, as Roblox's
  would.
- Player controls (`coreai_player_controls` 1.2.0): a double-tapped Space toggles flight while swimming too, so a
  character in water can fly out (the first press still swims up, a held Space still rises), and Left Shift dives
  while swimming. `Humanoid.SetFlying(true)` (and `ChangeState(Flying)`) now takes the motor out of its swim: flying
  through water has no buoyancy or swim drag, and a flight that began in water and ended in the air left the motor
  swimming in the air. Block World survival (`blockworld_survival` 1.2.2) keeps a swimmer swimming without the
  "Flying is for creative" notice.
- Block World: a blocky character look with clothes, hair and a face for the player in the view over the shoulder
  (new `blockworld_avatar` 1.1.0 in `Samples/Block World/Player`): eighteen anchored parts in a Model in the character -
  shells over the Torso, arms and legs, short sleeves that cover the shoulders, shoes, a big square head with hair and
  a fringe swept to one side, two tall eyes with pupils and a small mouth - placed from the limbs' pose every rendered
  frame, hidden in first person, the body itself untouched. Three looks of our own (the `LOOKS` table):
  `BlockWorldAvatarLook` "Rook" (the default), "Wren" or "Finch"; `BlockWorldAvatar` false takes it off. The limbs keep
  R6's lengths.
- Block World minimap: the once-a-second row refresh re-reads the row's chunks while the row keeps its colours; it
  dropped the row first, so a dark "unknown" stripe showed until the chunks came back.
- Block World minimap: it compares two rows a frame instead of four and queues an unread row once per chunk instead
  of once per pixel. Turned on in the Block World it tripped the 10,000-instruction resume budget twice in a row
  (`EXCEEDED_RESUME_STEP_BUDGET` at its `DrawRectangle` line) and was paused within a second.
- Mod code editor: a completion list capped by the editor's height clips its rows instead of squeezing them; the
  squeezed rows changed the measured height, the list flipped between capped and uncapped on every layout pass, and
  UI Toolkit reported "Layout update failed to stabilize".
- Model lists are newest first: `LlmModelListArranger` (behind `ILlmModelListArranger`, shared as
  `LlmModelLists.Arranger`) reads an id as vendor, family, tier, version and snapshot and sorts by family, version
  descending, the tier table (`LlmModelRanking.TierOrder`, default data), then name; unread ids follow alphabetically
  (a list of only such ids keeps its order), special-purpose models come last. With `HideSuperseded` (on by default,
  settable at runtime) an older version of the same vendor, family and tier and a snapshot of a listed alias are left
  out of `LlmModelList.Visible`; the selected model always stays. `LlmDiscoveredModelOrder.Order` now returns that
  order with nothing hidden and no longer puts the current model first.
- Claude through Anthropic's OpenAI-compatible endpoint now works with a thinking effort. That endpoint refuses
  adaptive thinking with HTTP 400. The client learns the refusal for the endpoint and model, retries the request
  once with a fixed `budget_tokens` (1,024, 4,096 or 8,192 tokens by effort, capped below `max_tokens`), and sends
  later requests in that shape. If the budget is refused too, it sends without thinking and raises one warning, so
  the turn never fails. Effort None is unchanged.

- `manage_mods` is the Hub Mods page's switch for the agent: `list` shows every installed mod with a `state` (`on`,
  `quarantined`, `off`, `needs_grant` with `needs`), its version, folder and, when known, why it is off; `enable` and
  `disable` store the switch so it survives a restart (`unload` only stops a mod now); `grant` gives a mod what its
  header asks for, Full and Ai included, starts it and stores the grant, naming the mod and capabilities in its result
  and the log. The framework setting `LuaModAgentOptions.Management` (`Full` by default, `NoGrants`, `ReadOnly`) is
  read on every call; the installer registers one and hands the tool the Hub's source store. The `folder` argument
  now says that `load` without a folder keeps the header's category (or the game's default) and asks for a folder
  for every new mod. Tool definition +66 tokens (680), the Lua Modding core read +126 (1412). MCP `manage_mods` gets
  the same source store and `LuaModAgentOptions` (`CoreAiMcpToolProvider.Build`'s `modSourceStore` and
  `modAgentOptions`), so enable, disable and grant work over MCP under the game's setting, and its description lists
  them.
- Block World: mining is visible and differs by block and tool - ten crack stages on the mined face (reused thin
  Parts; `Decal` and `Texture` are still stubs), crumbs in the block's colour from a `ParticleEmitter` (16 a second
  with the right tool, 5 otherwise, a burst on the break), and a quicker swing of the held item with the right tool
  (`BlockWorldMiningEffective`, `BlockWorldMiningStage`, `BlockWorldHandSwing`). Minecraft fixes: a snow block needs a
  shovel, packed ice drops nothing, `Basalt` never breaks. `BASE_GAME.md` writes down the base game with Done,
  Partial and Planned per rule and the platform API each planned line needs.
- Block World: tools go up to diamond as in Minecraft - iron (speed 6, 250 uses), diamond (8, 1561) and gold (12, 32,
  harvesting only what wood does) pickaxes, axes and shovels with their recipes, the items `Coal`, `IronIngot`,
  `GoldIngot` and `Diamond`, coal torches, and a head colour per tier in the hand (`blockworld_inventory` 1.3.0,
  `blockworld_hand` 1.1.0); the recipe list scrolls, and the recipe check counts the bag once per redraw (with twenty
  recipes it ran out of the step budget). Ores and the furnace stay planned in `BASE_GAME.md`.
- Block World: the twelve mods sit in subfolders of `Samples/Block World` by area - World, Player, Survival,
  Interface, Creatures, Helpers - every mod's version raised so a store or a kept world from the flat folder moves
  each mod once, by id, keeping its on/off choice and load order; the mod map tells the AI where a new mod goes.
- Block World: the O panel (`blockworld_graphics` 1.2.0) has "Leaf sway: Off / On" and a wind row (0 to 40 studs a
  second, 15 by default) and owns `Workspace.GlobalWind`, saved with its other choices (`BlockWorldLeafSway`,
  `BlockWorldWind`); `blockworld_world` no longer sets the breeze. "Leaves: Solid / Cutout" is not in the panel:
  `GraphicsOptions.CutoutLeaves` has no Lua route yet.
- Block World: drops are items on the ground, as in Minecraft (`blockworld_inventory` 1.4.0, `blockworld_build`
  1.10.0 publishes `BlockWorldDropCell`): a small item pops out of a broken block, hovers bobbing and turning, falls
  when its floor goes, and flies into the bag within 1.5 blocks after half a second while the bag has room
  (`NoRoom` otherwise); items of one kind close by become one stack, lie five minutes (`BlockWorldItemSeconds`),
  and at most 64 lie at once (`BlockWorldItemLimit`: a stack first, then the oldest goes); one loop moves plain Parts
  in `BlockWorldItems`, and the world keeps them in `BlockWorldGroundItems`. Q throws the held item, Ctrl+Q the stack
  (the HUD legend shows Q, `blockworld_hud` 1.4.2); the autopilot's gather walks to what it broke
  (`blockworld_autopilot` 1.2.2). Creative drops nothing; `BlockWorldGive` and crafting still fill the bag directly.
- Bundled mod updates: `LuaModManifest.SeededCategory` records the folder a bundled mod was seeded into (written
  only when set), and `BundledModSeeder` keeps the player's folder only for a copy outside it. An edited copy the
  player never moved now follows its bundle to a new folder instead of staying where it was; a manifest written
  before the field counts a copy in a folder that contains the bundle's new one as not moved. Stores, the Hub's
  saves and updates, the runtime's manifests and world packages carry it; a world-package reader that predates it
  refuses a mod manifest that carries it, as it does `LoadOrder`.
- Agents can see the interface they build: the `gui_tree` tool (lua-builder profile, so the Agent and its
  default `agent` sub-agent have it; MCP reaches it through `coreai_tools`) lists every ScreenGui of the player's
  PlayerGui and each drawn element with its screen box, ZIndex, text, colours, image, input and whether the player
  sees it (and why not), paged and filtered, and reports low contrast, text that overflows its box, off-screen,
  edge-crossing and zero-size elements, overlapping siblings, a clickable panel behind a locked cursor and
  ScreenGuis that are not drawn (`RbxGuiInspector`, engine-free).
- `EditableImage` in Roblox's shape: `AssetService:CreateEditableImage({ Size = ... })` (nil past a per-world memory
  budget, `RbxAssetService.MaxEditableImageBytes`, changeable at runtime), `Size`, `DrawRectangle` with the five
  blend modes, `Destroy`, the `Content` datatype (`fromObject`, `fromUri`, `none`) and
  `ImageLabel.ImageContent`/`ImageButton.ImageContent`; the presenter uploads a drawn image once per frame however many
  draws it took. `WritePixelsBuffer` and the other draws stay NOT_IMPLEMENTED (no `buffer` library).
- `blockworld_minimap`, a bundled reference minimap in `Samples/Block World/Interface`: one EditableImage, terrain read
  a strip at a time with `ReadVoxels` and cached per column, only changed pixels redrawn, a fixed budget per frame
  inside the 10,000-instruction resume budget; off until the workspace attribute `BlockWorldMinimap` is true.
- The Rbx API skill's gui section teaches live displays (one image, bulk reads, update on change, spread work) and
  checking a GUI with `gui_tree`.
- Prompt caching: consecutive requests now repeat each other's start, so the provider's prompt cache keeps hitting
  across turns, tool roundtrips, a stopped and continued turn, continued sub-agent steps and sibling sub-agents. The
  new `PromptCacheStableHistory` setting is on by default, has a runtime setter, and off restores the exact sliding
  windows. With it on:
  - the tool-call history of a turn is trimmed to half of `MaxToolCallHistoryMessages`;
  - old tool-result messages are dropped in batches of `MaxRetainedToolResultMessages` and kept when a newer result
    repeats them;
  - the recent-history window before the rolling summary moves in steps of a third of the role's message limit.

  Other changes:
  - Prompts are sent with LF line endings only, so Windows and WebGL builds send the same bytes.
  - A continued sub-agent step starts with the task it continues.
  - `PromptPrefixDiff` measures the shared start of two requests and names the part, line and column where they
    differ. `LlmChatMessageAssembly` is the core message assembly and turns a request body into its prompt parts.
  - `PromptPrefixStabilityEditModeTests` drives the real orchestrator, tool loop and OpenAI client without a network,
    covering multi-turn, Stop then continue, sub-agent timeout, continue and `agent_send`, two sub-agents of one kind,
    and an effort switch.
  - See `dev-docs/PROMPT_CACHING.md`.
- `AgentRequestJournal` records every LLM HTTP request of orchestrator turns, per role and member:
  - the API surface;
  - the effort requested, resolved and sent;
  - the time to the first event and to the first text;
  - usage with cached and cache-write tokens, and cost;
  - where the request stopped repeating the agent's previous request.
- `AgentSessionSnapshot.ToJson()` (schema `coreai.agent_session/1`) and `AgentSessionDiagnostics` (`List`, `Get`,
  `Stats`) expose an agent's session from code:
  - the system prompt and history as sent;
  - tools, skills, budget and context parts;
  - requests and totals;
  - sub-agents and background jobs.

  Message text follows `LogLlmInput`, and credentials are masked.
- MCP: the read-only `agent_session` tool. `list` lists roles, sessions and members. `get` returns the snapshot, with
  sections and history paging. `stats` returns the usage and cache table, with an explanation for every cache miss.

- OpenAI API surface fixes found with the new live smoke tool (`tools/live-smoke`): a Chat Completions refusal of
  function tools with an effort ("use /v1/responses or set reasoning_effort to 'none'") is recognised when a router
  wraps it, no longer teaches the endpoint that `reasoning_effort` is unsupported (which removed thinking from every
  later request), and on the `ChatCompletions` setting retries with none once and keeps none for later tool requests
  of the session, also in OpenRouter's `reasoning` object; `Auto` keeps switching to Responses. A provider body with a
  non-array `tools` value no longer throws while the client reads a refusal.
- Tool calls can return their value later: a tool starts a background job (`ToolJobRegistry`, `ToolJobScope`) and
  answers at once with a short id; the job steps once per frame, WebGL included, and its completion reaches only the
  agent that started it, once - in its running turn through the turn inbox, by a bounded wake of the idle lead, or on
  a sub-agent's next turn while its parent is told. The one `jobs` tool reads, waits for and cancels; Stop cancels the
  turn's jobs. First users: `wait` and `execute_lua` with `background=true` (frame-paced, a failed or cancelled job
  removes what it built). A foreground `execute_lua` that trips a budget or holds the game says to use the background
  mode. The Agent pays 170 more tokens per request (`jobs` and the `background` argument). See
  `dev-docs/BACKGROUND_TOOL_JOBS.md` and `Assets/CoreAI/Docs/LLM_TOOLS.md`.
- `execute_lua` with `background=true` works in play worlds: the session controller's Lua executor now forwards the
  background start to the active world. Before this, it was refused ("not available here") in every world a
  `RbxWorldRuntimeSessionController` hosts, the Block World included.
  a sub-agent's next turn while its parent is told. The one `jobs` tool reads, waits for and cancels, and lists each
  job's age and last progress, marking `no progress for N s`. First users: `wait` and `execute_lua` with
  `background=true` (frame-paced, a failed, cancelled or timed-out job removes what it built). A foreground
  `execute_lua` that trips a budget or holds the game says to use the background mode.
  - **Stop.** The player's Stop cancels the session's running jobs by default (`StopPolicy = CancelJobsOnStop`;
    `KeepJobsOnStop` keeps them running, as Claude Code does). Each owner gets one record on its next turn
    (`[background job j3 cancelled: the player pressed Stop] ...`, with what it had done and undid), and the chat's
    Stopped line names the jobs. Nothing wakes the agent until the player's next message.
  - **Failed turns and Team steps.** A failed turn cancels its own jobs as "the turn failed". A Team member's step
    that fails or is cut keeps them for its next step (`AiTaskRequest.ToolJobStopToken`), which now reaches them as
    the same member.
  - **Lifetime.** A job past `MaxJobLifetimeSeconds` (600) ends as `timed out` with its cleanup, and its owner is
    told.
  - **Undo.** The player's undo after a background `execute_lua` takes the whole job back. It was refused as "the
    world changed": the undo entry described the world after the job's first frame. A gated mutation may now continue
    after the gate releases (`ConfirmedWorldMutationGate.ContinueCurrentMutation`,
    `IRbxWorldContinuingMutationObserver`), and the undo history follows it to its end.
  - **Cost.** The Agent pays 178 more tokens per request (`jobs` and the `background` argument).
  - See `dev-docs/BACKGROUND_TOOL_JOBS.md` and `Assets/CoreAI/Docs/LLM_TOOLS.md`.

- Mods: a script's `Enabled` and `Disabled` behave as in Roblox. A disable or `Destroy` ends the script's threads,
  handlers and exports at the write (the resume of a script that disables itself runs on to its next yield), the
  runtime finishes the stop at its next tick, `Enabled = false` then `true` restarts the script, an enabled script
  restarts where it is, and a stop during a paced start cancels the start and keeps what it built. A mod without
  `@coreai context:` now follows its synthetic script's `Enabled` and `Destroy` too (it did not stop before), so a
  one-shot script that ends with `script:Destroy()` loses its connections as in Roblox. New:
  `ModScheduler.BeginOwnerTermination`, `IScriptInstanceHost.ScriptRunStopRequested`; differences in the roadmap
  (DEV-125 narrowed, DEV-152 to DEV-154) and `dev-docs/SCRIPT_ENABLED_PARITY.md`.
- Early warnings for API that is not available here: a static, conservative check (`ILuaApiAvailabilityCheck`,
  `LuaApiAvailabilityChecker`) finds stub classes, services and members, unavailable globals and libraries, and enum
  names or items that do not exist. `manage_mods` load/reload/edit append `Warning: uses API not available here:
  ViewportFrame (line 12); it raises NOT_IMPLEMENTED when reached.` to the message, `execute_lua` adds a `Warning`
  field, and the mod editor underlines the uses; nothing is blocked. `LuaApiAvailability.Options` (on, 10 issues,
  deprecated off) changes at runtime; `RegisterLuaApiAvailabilityCheck` attaches the registered check to the mod
  runtime. The Lua catalog builder moved into `CoreAI.Mods` (`CoreAI.Mods.CodeEditing.RbxLuaEditorApi`), and members
  of classes the surface lock never probes (`DataModel`, so `game:GetService`) are no longer dimmed.
- Mods editor (Lua): IDE-style completion. The list opens as you type (`pr` shows `print` first), after `.`/`:` on
  an inferred value and inside `game:GetService("` / `Instance.new("`; ranking by exact-case prefix, any-case prefix,
  camel humps and subsequence, recent picks first on ties; Up/Down, PageUp/PageDown, Enter, Tab, Esc and click; rows
  with a kind badge, detail and description, and loud-stub API dimmed as "not available here". Sources: keywords,
  document identifiers and fields, the Lua and Luau libraries, Roblox globals, datatypes, classes, services and enums
  from the pinned reference, CoreAI's mod helpers, and snippets (`fori`, `foripairs`, `forpairs`, `localfunction`,
  `ifthen`, `touched`, `getservice`). A one-line parameter hint shows inside call parentheses. Highlighting is
  incremental and colours escapes, long strings, block comments and built-in names. Everything is configurable at
  runtime (`CodeEditorView.SharedCompletionOptions`, `LuaCodeLanguageProfile.DefaultSnippets` / `DefaultCatalog`,
  `CodeEditorSurface.DefaultProfiles` / `SetLanguageProfile`); the engine-free parts (`CodeCompletionEngine`,
  `LuaCompletionProvider`, `LuaCodeHighlighter`, `CodeApiCatalog`, `CodeSnippetTable`) are in `CoreAI.CodeEditing`.
  The editor tables are generated by `tools/generate_code_editor_lua_api.py` from the pinned files. A keystroke in a
  3,000-line mod costs about 0.8 ms in the engine-free benchmark. `CodeCompletionEngine.MaxItems` is now the default
  cap of 50 (`CodeCompletionOptions.MaxItems`).
- Graphics options carry the terrain choices "Leaves: Solid / Cutout" (`CutoutLeaves`) and the terrain mesh memory
  (`TerrainMeshBudgetMegabytes`, 0 is the platform default), stored with the other options and kept across preset
  changes; `RbxTerrainGraphicsOptions.Follow` applies them live to `RbxTerrainPresenter`.
- Graphics options carry "Leaf sway: Off / On" (`LeafSway`, JSON key `leafSway`, `GraphicsOptionsResolver.ResolveLeafSway`),
  shown on the Graphics page, kept across presets and stored like the other terrain choices, and applied live to
  `RbxTerrainPresenter.LeafSway` without a re-mesh. One default: On (`GraphicsOptionsResolver.DefaultLeafSway`, which the
  presenter starts with too); an unset choice means that default, so only Off is stored.
- Block World: portable tests hold Space, Left Shift, W and Left Control with W in flight through the real control
  script and compare the requested flights; the scene playtest records what the Humanoid was asked for during
  each hold. The demo hands the world's skills to the Hub's project archives (`ProjectArchiveSkillSource`), exposes
  `terrainSettleFrames` (`RbxTerrainPresenter.SettleFrames`, off by default, `SetTerrainSettleFrames`), and its
  sub-agent description asks for the captured target cell. Light-limit texts name the pipeline asset's
  `m_AdditionalLightsPerObjectLimit` as the source of truth.

- Mods page: a long mod start shows a bar, its stage and Cancel on the mod's row (`IHubModStartProgress` on
  `LuaCsModRuntimeHubService`; the world session facade now forwards `ILuaModStartControl`), and a cancelled start
  is stored switched off. Switching a mod on stores its granted capabilities, so an archive-imported mod the player
  enabled keeps its grant after a restart. On a very narrow Hub a row's buttons go behind a "⋯" menu instead of being
  clipped. The Lua T chat (`coreai_chat` 1.1.3) keeps its status line one cut line above the usage rows.
- Block World: the HUD shows the player's block coordinates and facing (`BlockWorldShowCoordinates` switches them);
  `blockworld_build` publishes `BlockWorldPlayerCell` and `BlockWorldPlayerFacing` on a change only; a waypoint
  protocol (`BlockWorldWaypoint`, `BlockWorldWaypointLabel`) stands a beam at a cell with an on-screen label and
  distance, or an edge arrow out of view, cleared on arrival or nil; the agent's per-turn context says where the player
  is, to keep the target it read for the whole job, to report where it built and to set a waypoint when that is far,
  and to pass the target cell when delegating. Torches share their PointLights by a runtime light budget (8 by default,
  nearest the camera, spread out, with hysteresis), so a crowd of torches no longer darkens the rest; up to 256 torches.

- Roblox API: `Humanoid.CameraOffset` moves the default camera's subject in the root part's object space;
  `Humanoid.AutoJumpEnabled` jumps a walking Humanoid onto an obstacle its jump clears, through a host probe over the
  world's physics (OURS: every input, off by default; `LuaCsRbxApiBindings.AutoJumpLookAheadStuds` and
  `AutoJumpStepClearanceStuds` change at runtime); `GuiButton.MouseButton2Click`, `MouseButton2Down` and
  `MouseButton2Up` fire from the runtime UI's right button (`IRbxUiElement.SecondaryPressed`/`SecondaryReleased`, with
  default bodies for host backends). The runtime surface lock records the eight rows as bound.
- Block World: sneaking lowers the eye 0.35 blocks through `CameraOffset`, auto-jump is the Humanoid's property
  (`BlockWorldAutoJump` still switches it), the inventory takes half a stack or puts down one item on a right click as
  in Minecraft, a new `blockworld_hand` shows the held item in the right hand and swings it, the build and torch mods
  see the inventory only while its live marker exists (not from saved slots), the autopilot's gather breaks through
  the build mod into the inventory, and the HUD says how to get crafting in a world saved before the inventory mod.
- A Lua member write (`part.Position = v`) allocates nothing again (finding N10): `InstanceRegistry` hands its
  parked `RevisionAdvanced` events to the flush in a pooled list instead of copying them into a new array, and
  rebuilds the subscriber list only when the subscription changes. Delivery order and per-subscriber isolation are
  unchanged.
- The Unity-free gates are trustworthy again after the 2026-11-17 named-argument sweep (tooling and tests only):
  the test data it rewrote is restored, source-scanning tests accept named and positional call shapes (several
  bans had silently stopped matching), `tools/unity-compile-check` compiles every CoreAI assembly of any worktree
  with Unity's own compiler for the editor and the WebGL player without starting Unity (it replaces
  `tools/perfbench/UnityCompileCheck`), `CrossRuntimeNamedArgumentTests` stops a named argument whose name differs
  between Unity's libraries and .NET 8, and CI also runs the replication wire and perfbench suites.
- A solution-wide reformat is safe (tooling only): the team-shared `CoreAI: safe cleanup` profile only reformats C#,
  `.editorconfig` turns the built-in Full Cleanup and Reformat & Apply Syntax Style into Reformat Code for C# and keeps
  vendored code, packages, generated files, fixtures, benchmark runs, shaders and Lua out of formatting and cleanup,
  and `tools/check_format_safety.py` (CI, `hooks/pre-commit`, `FormatSafetyTripwireTests`) catches changed fixtures,
  vendored files, JSON Lines and, with `--literals-since`, any changed literal.

- Endpoint provider templates are data: `LlmProviderTemplate` (id, name, base URL, kind, reasoning dialect, key need,
  optional default model and effort, hint; never a key or a price) in a runtime-editable `LlmProviderTemplateCatalog`
  with `AddOrReplace`, `Remove`, `ReplaceAll`, `ResetToBuiltIn`, `Changed` and `RequiresApiKey(baseUrl)` (false for
  loopback and private addresses). The built-in preset covers OpenAI, Anthropic, OpenRouter, DeepSeek, Groq, Kimi,
  Gemini, LM Studio, llama.cpp server, Ollama and a custom OpenAI-compatible server.
  `LlmDiscoveredModelOrder.Order` lists a server's models with the current model first, chat families by a
  replaceable `LlmModelRanking` with newer versions first, then dated snapshots and special-purpose models;
  `Filter` keeps a long list searchable.

- Voxel Terrain re-meshing (`dev-docs/TERRAIN_OPTIMIZATION_2026-11.md`): an edit on a chunk edge or corner now
  refreshes the corner shade of the chunks across it (`TerrainChangeSet.ShadeChunks`; before, 36 of 40 checked edits
  in the edit benchmark left a stale chunk), a snapshot restore re-meshes the neighbours of the chunks it changed, and
  a colour-only refresh that moves a quad's split diagonal rebuilds the mesh. A re-mesh whose solid faces did not
  change keeps the chunk's cooked MeshCollider (`RbxTerrainRenderer.ReuseUnchangedColliders`, on; 25 % of cooks on
  break/place edits, all of them on repaints). `BlockyTerrainChunkMesher.SeeThrough` (empty by default) draws the
  faces behind and between cells of materials such as a cutout leaf, with `RbxTerrainRenderer.RequeueAll()` to redraw;
  `SkipEnclosedChunks` (on) answers a buried chunk in 2.5 instead of 70 µs. `RbxTerrainRenderer.Settle` /
  `RbxTerrainPresenter.SettleFrames` (off) holds a far chunk still being written until a quiet frame: a column streamed
  one slice a frame re-meshes 17 chunks instead of 84. `tools/perfbench --terrain-report` prints the numbers.
- `workspace.GlobalWind` is a real property (a Vector3 in studs per second, `(0, 0, 0)` by default, watchable, finite
  only; `RbxWorldPhysics.GlobalWind`). Terrain leaves sway with it: `RbxTerrainPresenter.LeafSway` ("Leaf sway: Off /
  On", On by default) bends LeafyGrass up to 0.04 of a cell, a vertex offset of world position and time applied in
  the colour, shadow and depth passes of `CoreAI/Rbx/Terrain Cutout`, pinned where a leaf touches a block that does not
  sway (the vertex colour's blue, `TerrainSwayAnchors`); solid leaves take a swaying twin while it is on. Toggling it
  or a new wind re-meshes nothing; colliders and picking do not move. The Block World sets a light breeze.
- Voxel Terrain chunk meshes have a memory budget (`RbxTerrainRenderer.MeshBudget`, `TerrainMeshBudget`; 48 MiB in a
  WebGL player, 192 MiB elsewhere, `RbxTerrainPresenter.MeshBudgetMegabytes`): far chunks unseen for two seconds give up
  their meshes and colliders, least recently seen first, and are rebuilt when the viewer returns or a body needs them; a
  flight across 624 columns kept 46.5 MB instead of 134.8 MB. Cutout leaves: `RbxTerrainPresenter.CutoutLeaves`
  ("Leaves: Solid / Cutout", Solid by default) draws LeafyGrass with holes between its leaf clusters through the new
  alpha-tested `CoreAI/Rbx/Terrain Cutout` shader (shadows and depth cut too, coverage-kept mips) and the faces behind the
  leaves; collision and picking are unchanged.

- The Lua T chat (`coreai_chat` 1.1.2) shows cost and context by default and has live `ShowCost` and `ShowContext`
  attributes beside `ShowUsage` on `PlayerGui.CoreAIChat`; each drops its row of the host usage text.

- OpenAI function tools and thinking work together: `MeaiOpenAiChatClient` speaks the Responses API
  (`POST {base}/responses`, streamed and buffered) beside Chat Completions and maps both onto the same MEAI text,
  reasoning, tool-call, usage and finish-reason contents. `LlmApiSurface` (`Auto` / `ChatCompletions` /
  `Responses`) on `IOpenAiHttpSettings`, `OpenAiHttpOptions` and `LlmEndpointDescriptor` chooses the API and changes
  at runtime; `Auto` uses Responses on OpenAI's own API for tool turns of reasoning models with an effort, and a
  Chat Completions 400 naming `/v1/responses` switches that endpoint and model for the session. Other
  OpenAI-compatible servers stay on Chat Completions, and the `ChatCompletions` setting keeps the previous fallback.
- Long Team-style sub-agent tasks no longer fail at a fixed 300 s. A turn runs in steps: a step is cut only when its
  request shows no progress for `SubAgentStallTimeoutSeconds` (180 s, re-armed by every chunk, tool call and retry
  countdown), ends at its next safe point when it reaches its step budget (the definition's `Deadline`, or
  `SubAgentStepTimeBudgetSeconds`), and the task continues by itself (`MaxSubAgentAutoContinues`, 5) with what it
  did. A task that reaches a budget pauses with its work kept (`SubAgentMemberState.Paused`, `agent_send` continues
  it). A per-task `SubAgentTaskJournal` and `ToolCallJournalScope` let the tool policy answer a repeat of an applied
  edit instead of applying it twice, and the mods world gate reports whether an interrupted call's change reached the
  world. The status line shows the step, tool calls, elapsed time, the running tool and `continuing after a timeout
  (2/5)`; Stop also ends the wait before a continuation. Every limit is runtime-settable and applies from the next
  step. Plan-style delegations use the same progress-aware deadline.
- A large mod no longer freezes the world when it is enabled while the game runs. The Hub's enable and `manage_mods
  load` start a mod under a frame budget (`LuaModStartPacing`, 8 ms a frame by default, changeable at runtime, `Off` to
  turn it off): a top-level chunk that runs longer is paused between two instructions like a `task.wait()` and resumed
  next frame, while the mod's own handlers and threads wait for it, and its slices share the main chunk's budget. A
  long start reports progress and can be cancelled, which unloads the mod and removes what it built
  (`ILuaModStartControl`). See `Docs/CoreAIMods/MOD_START_BUDGET.md`.
- Block World survival milestone (Lua mods only): a new `blockworld_inventory` mod holds 36 slots kept with the world,
  data-driven `ITEMS` and `RECIPES` tables, an inventory screen of Roblox GUI objects on E with a 2x2 grid, crafting
  tables (Parts) with a 3x3 grid, tools (wooden and stone pickaxe, axe, shovel) with durability, and `BlockWorldGive`
  for scripts and the AI. `blockworld_build` mines in survival by a `BLOCKS` hardness/tool/drop table (stone needs a
  pickaxe), places from the hand, and moves as in Minecraft: survival reach 4.5 blocks, place cadence 0.2 s, auto-jump
  onto one-block steps (`BlockWorldAutoJump`), no walking off an edge while sneaking, sprints that end at a wall, and
  10.9 blocks/s flight. `blockworld_survival` keeps health with the world, heals slowly and allows flight only in
  creative; `blockworld_world` respawns a dead player at the spawn instead of the last checkpoint. The HUD shows the
  inventory hotbar, tool wear and a mining bar; E talks only to a villager under the crosshair, and right click talks
  too. Tested by `BlockWorldSurvivalLoopEditModeTests` and `BlockWorldMovementEditModeTests` in the portable Lua tier.

- Chat/Hub context occupancy uses the latest measured request prompt and actual window, independently of turn/session
  totals. Provider-managed windows show tokens without a percentage. Mod HTTP/HTTPS uses explicit runtime access
  settings and a browser-safe Unity transport, with saved controls in the Mods page.

- Effort controls now offer Off through Max on a discrete slider, with Medium as the framework default and serialized
  inheritance preserved. Adaptive Claude and Gemini wires retain supported effort semantics; unsupported high-end/Off
  mappings fail explicitly, and exact controls survive capability learning.

### Fixed

- A request allowlist now holds through `call_skill_tool`: the orchestrator confines the wrapper to the request's own
  tools, so a restricted sub-agent cannot reach a role tool its list leaves out, in every tool loop and client.
  `call_skill_tool` is offered only while a skill of the role has tools, authoring roles included (an authoring role
  pays 248 instead of 396 estimated tokens per request), and the authoring prompt line is sent only with
  `manage_skills`. Live skill catalogs read their store again only after a skill write or a world switch, not on
  every tool listing. New `SkillAuthoringArchive.ExportAsync/ImportAsync` read and write a scope's agent-written
  skills outside an agent turn under the authoring rules, for project archives. The Rbx API building section teaches
  building big things in `os.clock()`-timed slices with `task.wait()`.
- Agent-written skills no longer outrank the host or the role's tools. Ownership follows the skill registered under
  a name now, so a host skill installed after the agent wrote that name is read-only; `call_skill_tool` re-resolves an
  authored skill's tools on every call against the role's current tools (only the request's own tools when bound
  per invocation), so a revoked tool never runs and a replaced one runs as its new instance; names that only pass for
  a host skill are refused; `read_skill` labels authored skills `agent_authored`. Limits (including a new description
  bound) apply to create, update and every record read back from a store, and a malformed record no longer hides the
  others. `AgentMemoryPolicy.SetSkillAuthoringEnabled/SetSkillAuthoringLimits/IsSkillAuthoringEnabled` switch a
  builder role at runtime from its next turn; scoped authoring keeps `NullSkillStore` session skills per scope and
  `ScopedSkillAuthoring.InstallReader` adds the read side alone. `manage_skills` costs 226 instead of 361 estimated
  tokens per request, and a disabled role pays nothing for authoring.
- Project archives (export/import of a game or of mods): an import that touches the world or mods is one
  transaction under the shared world mutation gate; it verifies the safety autosave it promises and stops,
  changing nothing, when none was written. A world import stages the new world, applies saves and settings and
  publishes last, so a failure keeps the live session, its mod data, sources, saves and settings; a mods-only
  import installs into the live session (unrelated mods keep running) with undo. Settings travel only through an
  explicit `ProjectArchiveSettingsSchema`; credential-bearing settings values and mod manifest fields are removed
  and reported on export and import. Archived capabilities, owners and host authority are never trusted
  (`ProjectArchivePolicy.ImportedModCapabilities` ceiling, importer owner, over-asking mods imported off).
  Manifests travel byte for byte; optional future part versions are skipped whatever their metadata shape;
  payloads are decompressed once and shared, and the Hub dialog reads `ProjectArchivePolicy.Limits`. Breaking for
  custom source stores: `IProjectArchiveSourceBytes` gained `ReadArchiveManifestBytes` and `WriteArchiveExact`.
  The Mods page exports a mod pack by default (**Export mods...**), the World page the whole game.

- Project archives gained two optional parts: **Skills** (a world's agent-written skills, previewed and imported
  under the authoring rules into the imported or live world's store, one refusal never failing the import) and
  **Mod data** (the selected mods' `store_set` values). A mods-only import now restores the data of every mod it
  touched when it fails. In WebGL a mod row's Export and the toolbar Import use a one-mod ZIP download/upload
  instead of the page-only clipboard (`HubModsPage.ShareModsThroughArchives`). Hosts provide the skill store
  through `CoreAiModsHubBinder.ProjectArchiveSkills` (`ProjectArchiveSkillSource`).

- Official API fallbacks preserve host global metatable chains and rebound constructors. Incomplete official enum
  enumeration now refuses explicitly, and imports reject malformed engine tag/type shapes and duplicate Creator
  declaration signatures while preserving real overloads.
- The Lua chat now displays shared measured token usage, labelled cost estimates and provider retry status through the
  existing chat sender. Runtime visibility/pricing options apply without reloading, host turns share the status, and
  failed/cancelled turns clear backoff without replaying requests or counting usage twice.
- Held Space now sustains swimming ascent, preserves vertical movement between fixed steps and cannot accidentally
  toggle flight underwater. Surface exit jumps retain their impulse and compensate for submerged feet to clear a bank.
  Live Roblox/Minecraft swim presets and individual water settings are exposed through host APIs and Workspace
  attributes; the framework defaults to Roblox and `blockworld_world` selects Minecraft.
- Block World keeps the local player's position, facing and flight in throttled world-attribute checkpoints, restores
  safe terrain positions on reload, and resets to spawn in a new world. Ctrl sprint-swim and Shift land-sneak are Lua
  gameplay. Hotbar and creative mode retain their existing world attributes.
- Input delivery retains a fast press/release between polls and prevents GUI-consumed clicks reaching world
  ClickDetectors. ContextActionService priority/Sink/Pass, owner-isolated binding lifetimes, Player:GetMouse, live GUI
  insets, device flags and input queries have targeted Lua/adapter coverage. Remaining Roblox/browser differences are
  tracked as DEV-143–150.

- Hub API keys stay masked across edits and tabs. Remember key on this device (on by default) stores each endpoint key
  separately in PlayerPrefs; disabling it removes the stored key, and Forget key clears storage and the live client.
  Endpoint/export JSON stays credential-free.
- OpenAI-compatible requests resolve cloud dialects before model families, without exact model allowlists. A named
  unsupported optional parameter on HTTP 400 triggers one bounded recovery, cached per endpoint URL/model for the
  session; token-cap errors can select the replacement field. DeepSeek tool follow-ups preserve reasoning_content
  separately from visible text.

- Hub AI Settings uses saved endpoints as the model source when a runtime registry is available. One Apply updates the
  chosen endpoint without adding another; picking an inactive endpoint activates it for both standard chats. Controller
  replacement, stale saves and field edits cannot restore an obsolete draft/key. Endpoint save failures, including
  disabled WebGL automatic persistence, are reported in the UI.
- OpenAI reasoning requests normalize a bare API root to `/v1`, use `max_completion_tokens` independently of reasoning
  effort, omit incompatible sampling/local thinking fields, and resolve legacy thinking controls to the OpenAI dialect.
  GPT-6 Chat Completions sends function tools with `reasoning_effort: "none"`; a reasoning-related HTTP 400 retries once
  with thinking off. Both chat paths show a readable HTTP 400 reason while keeping authentication bodies redacted.
  Endpoint reload preserves routing and tries missing credentials keyless; only a real 401/403 requests a key. Invalid
  parameter values do not disable later valid values, and native Anthropic streams accept `message_stop` without an
  OpenAI sentinel.
- Hub Thinking is visible for plain HTTP and saved endpoints, persists independently of credentials, and updates
  connected endpoint settings between turns without reactivation. It explains the GPT-6 function-tool restriction. Hub
  scroll views share a smaller WebGL wheel step, including nested/contributed page scroll views; hosts can override the
  window's wheel distance.

### License

- Everything after 7.56.0 is under the [PolyForm Noncommercial License 1.0.0](LICENSE.md) again
  (`PolyForm-Noncommercial-1.0.0` in all seven `package.json` files): non-commercial use is free, and commercial use by
  a company of any size or by a solo developer needs a commercial licence from neoxider@gmail.com. Releases 7.55.0 and
  7.56.0 were published under PolyForm Small Business 1.0.0 and keep it; earlier releases keep the license they were
  published under.

### Breaking

- **The history is append-only and compacted like Claude Code.** Between compactions the conversation sent to the model
  only grows at its end: no moving window, no tool-result eviction, no superseded-result drop, no per-request summary
  clipping. When the next request reaches `ConversationCompactionTriggerRatio` (0.8) of the role's context window, or
  the messages since the last summary pass the role's `MaxChatHistoryMessages`, one summarizing request (through the
  session's own route, repeating the conversation's prefix with `tool_choice` none) writes a frozen summary under four
  headings plus the last user request verbatim; the conversation continues from it and the prompt cache breaks once per
  compaction. The summary is stored with an anchor as a checkpoint (`ConversationCheckpoint`, one
  `[checkpoint:v2:...]` line in `IConversationSummaryStore`) that survives repeated identical messages and a store that
  evicts its oldest messages; a rolling summary written by an earlier version is migrated once. The sliding window is
  only the fallback when the summary fails or automatic compaction is off: one large step, a warning, a snapshot note,
  and the next compaction summarizes what it dropped. `CheckpointConversationContextManager` replaces
  `DeterministicConversationContextManager`, `LlmAssistedConversationContextManager`,
  `SelectingConversationContextManager` and `ConversationContextManagerFactories`; `LlmContextCompactionOptions`,
  `ConversationRolledSummaryLimiter` and the auxiliary compaction role's request shape are gone.
- **Removed settings:** `EnableLlmContextCompaction` (the summary always goes through the session's route, or
  `ConversationCompactionRoutingProfileId`), `ConversationHistoryRecentTokenBudgetOverride` (no recent-history window),
  `MaxRetainedToolResultMessages` (tool results are bounded once when written, `MaxToolResultChars`),
  `PromptCacheStableHistory` (the history is append-only) and `MaxToolCallHistoryMessages` (the tool loop compacts at
  its threshold). Their asset fields, `Set*` methods, static properties and options properties are removed; an asset
  that still holds them loads without them.
- **Settings with a new meaning:** `EnableConversationHistorySummarization` is the automatic-compaction switch;
  `ConversationRolledSummaryMaxTokens` is the summary budget, the summarizing request's output cap (0 = an eighth of the
  window); `ConversationCompactionTriggerRatio` (and the role's `CompactionTriggerRatio`) is the share of the window the
  next request may reach, also in the tool loop; `EnableContextPruning` only leaves exact consecutive duplicates out,
  a decision that never changes once made; the role's `MaxChatHistoryMessages` compacts after that many messages since
  the last summary (0 = tokens only) and cuts nothing; the role's `UseLlmContextCompaction` says whether the role
  compacts automatically, now true for the built-in Agent too.
- **The tool loop only appends.** `SmartToolCallingChatClient` and the streaming loop in `MeaiLlmClient` compact the
  loop at its threshold (`ToolLoopCompaction`): one summarizing call through the loop's own client replaces the older
  exchanges with a `## Tool loop summary` message, keeping the turn's own message (a sub-agent's task), the newest
  exchange and the player's lines verbatim; the fallback drops whole exchanges in one step with a warning.
  `ToolCallHistoryTrimmer.Trim(messages, maxToolMessages)` is gone (`ToolLoopCompaction.TrimOldest`).
- **Reasoning never goes back to the model.** The orchestrator splits reasoning off where a turn's final content is
  decided (`LlmReasoningText.Split`, before validation): the stored answer, the published command, the returned text and
  every later request carry the visible answer; an answer that is only reasoning is an empty response.
  `ConversationHistoryPruner.StripStaleThinking` is gone; a position-independent strip covers histories stored by
  earlier versions.

- **A sub-agent copy sends the lead's tool list; what it may call is decided at call time.** What a role offers is
  fixed per role; what an agent may call is policy at call time. With `OrchestratorModeOptions.SubAgentToolSet =
  SameAsLead` (new, the default) a copy's request offers the role's whole tool list and the lead's controls (Team
  `agent_*` bound to the member, Plan `declare_tasks` and `delegate_task`) instead of its allowlist, so it shares the
  lead's cached start (8,195 bytes against 48 before; its first request reads about 4,170 of 4,377 tokens from the
  chat agent's cache). Its definition allowlist is a call-time gate (`AiTaskRequest.ToolCallGate`): a tool outside it
  (`memory`, the world save and load tools) returns a typed refusal the model reads and the turn goes on; nothing it
  refuses runs. A host that read `AiTaskRequest.AllowedToolNames` of a sub-agent request reads `ToolCallGate`
  instead; `SubAgentToolSet.Reduced` restores the former shape, at runtime.
- **No default limit on parallel model requests.** `OrchestratorModeOptions.MaxParallelSubAgents` defaults to 0 (no
  limit; was 1), `AiOrchestrationQueueOptions.MaxConcurrent` and the settings asset's `maxConcurrentOrchestrations`
  to 0 (was 2; the shipped `CoreAISettings`, `CoreAISettings 35b`, `CoreAISettings_OpusApi` and `QwenDemoSettings`
  assets too). Both stay as optional limits, read live; set 1 for an endpoint that answers one request at a time (a
  one-slot local server). Its queued requests otherwise time out after the response wait (180 s by default, 900 s in
  the shipped assets), and the error and a one-time warning name these settings.
- **The sub-agent run budget is a runaway guard out of the way: 64 runs per player message** (was 8;
  `OrchestratorModeOptions.MaxSubAgentCallsPerPlan`, starts, continuations and extra turns together; `0` is now no
  cap, where it read as 1), so one message reaches all 16 sub-agents. The lead add-on and the plan instructions
  name the number only while there is one.
- **The Lua world-change rate limit is per agent.** `LuaGenerationRateLimiter` (Instant Edit, 20 per 60 s) keeps
  one window per calling agent (new `AgentToolCallerScope`, the session and member path the tool policy sets for
  every tool body; `ToolExecutionPolicy.ToolCaller` / `SmartToolCallingChatClient.ToolCaller`, filled from
  `LlmCompletionRequest.AgentMember`), so 16 builders each get 20; calls with no agent (a reply's Lua, MCP) share one
  window. An optional ceiling over every agent together (`SharedMaxPerWindow`, Instant Edit
  `rateLimitSharedCeiling`) is off by default and changes at runtime. A refusal says "per agent" or "for all agents
  together".
- **No per-parent sub-agent limit by default.** `OrchestratorModeOptions.MaxSubAgentsPerSubAgent` defaults to 0,
  none (was 3); it stays an optional cap, read live, and it never applied to the chat agent. The one limit by count
  is the 16 of the whole tree; the position line drops the per-parent count while there is no cap.
- **A healthy long sub-agent task is never ended by a count or a clock** (Team style); only a lack of progress,
  Stop or a budget the host sets ends one. `MaxSubAgentAutoContinues` (5) now counts steps in a row that finished no
  tool call (a step with progress resets it; the pause says "it made no progress in N steps in a row");
  `SubAgentTaskTimeBudgetSeconds` defaults to 0, none (was 1800); a step no longer inherits the definition's
  `MaxToolCallRoundtrips` (12), which ended the task with a summary after 12 calls, and new
  `SubAgentMaxToolRoundtripsPerStep` (0, none) is the optional step cap; the definition's value bounds Plan-style
  delegations. `ToolJobSettings.MaxJobLifetimeSeconds` defaults to 0 and new `MaxJobIdleSeconds` (600) ends a
  background job only after that long without progress. The task journal keeps its first 8 records, retells the
  head and the newest calls, counts dropped world changes, and answers a repeat of a change whose full record was
  dropped (`MaxRememberedChanges` 4096). A provider error's Retry-After delays the next step. A player's Stop tells
  the lead's next turn what was stopped and what it had done, without a wake. Proof on a virtual clock:
  `SubAgentLongTaskEditModeTests` (68 minutes, 320 tool calls, 14 steps, a slow reply, a 429, a 503, a dropped
  connection, a stall, 35 in-step compactions, a background job, a player message; every change applied once).
- **16 sub-agents at once over a session's whole tree.** `OrchestratorModeOptions.MaxTeamMembers` defaults to 16
  (was 8) and counts the sub-agents queued or working at every depth; the refusal names the count ("16 of 16
  sub-agents are working in this session: wait for one with agent_read or do it yourself."). Mod agents
  (`CoreAiLuaAiOptions.MaxAgentsPerMod`, 16) and NPCs (`NpcDirectorOptions.MaxAgents`, 64) are counted apart.
- **The universal agent's role id is `Agent`, no longer `Programmer`.** `BuiltInAgentRoleIds.Agent` and
  `RoleId.Agent` (display name "Agent") replace `BuiltInAgentRoleIds.Programmer` and `RoleId.Programmer`;
  `ProgrammerResponsePolicy` is `AgentResponsePolicy`, `ProgrammerLuaResponseParser` is `AgentLuaResponseParser`,
  `BuildProgrammerPromptSection` is `BuildAgentPromptSection` (script and data-overlay version stores),
  `LuaModAutoRepairPolicy.CreateProgrammerRepairTask` is `CreateAgentRepairTask`, and a Lua assistant names the role
  `"Agent"` (`assistant:SetRole("Agent")`, `{ Role = "Agent" }`). It is a clean rename: no aliases and no key
  migration, so chat history, memory, routes and scene fields stored under `Programmer` are not read. One line keeps
  an agent under the old id, a copy of the Agent's definition with the Agent's prompt:
  `policy.ApplyRoleDefinition(BuiltInRoleDefinitions.CreateAs(BuiltInAgentRoleIds.Agent, "Programmer"));`.
- **The default sub-agent is `agent`.** `CoreAiDefaultSubAgents.AgentId = "agent"` (members `agent-1`, `agent-2`,
  ...) replaces `worker` and its alias `scripter`: a copy of the Agent over the Lua tools, without the world save and
  load tools, with the WORKER add-on (`CoreAiDefaultSubAgents.WorkerInstructions`) in its request tail. A scope
  without the Lua tools has no default sub-agent; a game adds a `DefaultSubAgentSpec` in one line. The legacy
  `builder` preset over the native world tools is gone: `CreateBuiltIn(includeLegacyBuilder)`,
  `SetLegacyBuilderEnabled`, `IsLegacyBuilderEnabled`, `CreateWorkerSpec` and `CreateLegacyBuilderSpec` no longer
  exist (`CreateAgentSpec` is the shipped spec), and `SubAgentRegistry` has no aliases.
- **Built-in roles are Agent, Analyzer, AINpc, PlainChat and SmartChat.** The built-in `Merchant` is removed
  (`BuiltInAgentRoleIds.Merchant`, `RoleId.Merchant`); a shopkeeper is a game's own role, for example
  `new AgentBuilder("Merchant").WithTool(new InventoryLlmTool(provider)).WithMemory().Build()`, and `get_inventory`
  reaches any role that lists `BuiltInToolProfileIds.Inventory` (no built-in role lists it).
- **The former built-ins Builder and CoreMechanicAI are gone; the example pack keeps only Creator.**
  `ExampleAgentRoleIds.Builder/CoreMechanic`, `ExampleAgentRolePrompts.Builder/CoreMechanic`,
  `ExampleAgentRoles.CreateBuilder/CreateCoreMechanic` and the `BuiltInAgentRoleIds.Creator/Builder/CoreMechanic`
  constants are removed, and so are the statics `RoleId.Creator/Builder/CoreMechanic/Merchant`. The Creator stays an
  example: `ExampleAgentRoles.Apply(policy)` (or `Apply(policy, ExampleAgentRoleIds.Creator)`, `ApplyIfMissing`)
  registers it; the Roguelite Arena does that for its wave planner.
- **`CoreMechanicResponsePolicy` is `NumericJsonResponsePolicy(roleId)` and is no longer registered by default.** A
  game registers it for its own role: `composite.RegisterPolicy("Crafting", new NumericJsonResponsePolicy("Crafting"))`.
- **A request for a role nothing defines fails loudly.** `AiOrchestrator` returns `Ok = false` with
  `LlmErrorCode.InvalidRequest` and "Unknown agent role 'X': nothing registers it. Register it before sending: new
  AgentBuilder("X").WithSystemPrompt(...).Build().ApplyToPolicy(policy), policy.ApplyRoleDefinition(new
  RoleDefinition("X")) or an AgentRoleDefinitionAsset. Built-in roles: Agent, Analyzer, AINpc, PlainChat,
  SmartChat." (an id that differs only in case gets "did you mean 'Agent'?"), logged once per role, instead of running
  with a generic prompt and the defaults. A role counts as defined when the policy configures it in any way
  (`AgentMemoryPolicy.IsRoleConfigured`), a prompt provider (manifest, Resources, built-in) has a prompt for it, or
  the request carries its own `SystemPrompt`; `new RoleDefinition("X")` registers a role with the defaults. A
  request without a role id is the Agent's (it was "Creator").
- **Orchestrator mode is on by default in a CoreAI scope.** `CoreAISettingsAsset.EnableOrchestratorMode` defaults to
  true (an asset that never serialized the field reads true), and `CoreAILifetimeScope` without a settings asset turns
  it on too; the bare core (`OrchestratorModeOptions.Enabled`) stays off. Turn it off in the asset, or at runtime with
  `OrchestratorChatDriver.IsActive`.
- **The Agent's chat session persists by default.** The built-in Agent has `RoleDefinition.PersistChatSession`: its
  chat-source turns read and write their history through the memory store (a file, IndexedDB on WebGL), and the
  conversation is restored when the game starts again, bounded by the role's compaction on the next turn. Non-chat
  turns (self-repair, MCP, non-chat Lua `AIService` calls) never touch it. A game that wants every chat to start empty
  calls `policy.SetChatSessionPersisted(BuiltInAgentRoleIds.Agent, false)`.
- **The chat overlay without a role answers with the Agent when the Lua tools exist.** The T overlay uses
  `DefaultChatRole.For(policy)` when its options name no role: the Agent when the `lua-builder` profile holds a tool,
  SmartChat otherwise, read on every turn so Lua tools registered later count. `HubChatPage.DefaultRoleId` stays
  Agent; `CoreAiChatOptions.DefaultRoleId` (a standalone panel without a composition) stays SmartChat.

- Official Roblox APIs omitted by earlier bindings now raise explicit `NOT_IMPLEMENTED` errors, including
  deprecated/restricted names and formerly absent documented globals. Unknown names remain invalid. No
  privileged/platform behavior is enabled by the new inventory.

- **World packages that use a block added in this release are refused by 7.56.0.** 7.56.0 refuses any unknown key in
  `world.json`, in an instance or in `manifest.json`, so a package that carries a PointLight `light` block, the
  `lighting` day-cycle block, `starter_player`, `mod_folders`, a mod's `context`, Terrain cells (`Terrain/voxels.bin`,
  which also raises `minimum_reader_version` to 2) an entry above 16 MiB or a `format_version` 2 package (refused by its
  version; a world with a declared mod or a saved script instance is written as version 2) is refused by 7.56.0 with a
  reason instead of being read in part. A package without these blocks and within 16 MiB per entry is written
  byte-identical to before and both versions read it; every older package still reads unchanged.
- **`LuaCapabilities.All` includes the new `Ui` capability.** A mod granted `All` can build screens through
  `UxmlService` and create Roblox GUI instances; a host that must keep the previous grant masks it with
  `All & ~LuaCapabilities.Ui`. `(LuaCapabilities.All | LuaCapabilities.Full).ToString()` now prints `"Full, All"`;
  parsing is unchanged. The new `LuaCapabilities.Ai` (`1 << 6`) is outside `All`.

### Added

- **Call-time tool gates for any agent.** `ILlmToolCallGate` (`Check(toolName)` returns null or an
  `LlmToolCallRefusal` with a code and a sentence) on `AiTaskRequest.ToolCallGate`, `LlmCompletionRequest.ToolCallGate`,
  `SmartToolCallingChatClient.ToolCallGate` and `ToolExecutionPolicy.ToolCallGate`, asked after a call resolved and
  before the tool runs. A refusal is the call's result (`{"ok":false,"refused":true,"tool":...,"code":...,
  "message":...}`), recorded like any failed call: the failure event, the trace (`source` "refused"), the call log and
  the task journal (failed, never replayed). The first refusal of a tool in a turn is not counted as an error; a
  repeat is. `SubAgentToolCallGate` is the sub-agent one (code `not_this_agents_tool`).
- **One tool order for every request.** `AiToolOrder.Of(tools, requestToolNames)`: the role's tools by name, then the
  tools only this request carries by name (`LlmCompletionRequest.RequestToolNames`). The native tool array, the
  printed tool contract and the test transports use it, so a per-request tool never moves the shared start.
- **Each agent knows where it stands.** A sub-agent step's tail ends with its position ("Your position: depth 1 of 1;
  sub-agents of your own are off here, so do the whole task yourself.", or how many of its own and of the session's
  are working); the lead's says "Sub-agents working now: 4 of 16." (about 8-25 tokens). The nesting refusals name the
  depth ("Nesting is off here (depth 1 of 1): do this part yourself with your own tools."), the per-parent and
  per-message refusals the count ("3 of 3 of your sub-agents are working: ...", "64 of 64 sub-agent runs of this
  player message are used. ..."). `SubAgentTeam.CountWorking()` returns the session's working count.
- **Block World runs nesting 2 as an experiment** (`MaxSubAgentDepth = 2` through `CoreAILifetimeScope.OrchestratorMode`;
  the package default stays 1: the lead may start sub-agents, a sub-agent may not start its own).
- **`CoreAi.Agent`: one front door to the player's agent.** The same role, history and orchestrator session as the T
  overlay and the F2 chat, from code (`CoreAiAgent` in the core, `OrchestratorAgentPort` for plain C#,
  `CoreAiChatServiceAgentPort` in Unity). Three lines:
  `string answer = await CoreAi.Agent.AskAsync("Build a red tower next to me");`,
  `await foreach (string text in CoreAi.Agent.StreamAsync("Explain the last mod")) Debug.Log(text);`,
  `string idea = await CoreAi.Agent.AskAsync("Name this level", new AgentAskOptions { UseSession = false });`.
  Members: `AskAsync` (throws `LlmRequestFailedException` on a failed turn), `AskResultAsync` (never throws for a
  failure), `StreamAsync`, `Send` (fire-and-forget, results through `StatusChanged`), `Stop`, `IsBusy`,
  `StatusChanged` (`AgentAskStatus`: `Started`, `Completed`, `Failed`, `Stopped`), `Session` (`History`, `Clear`,
  `Snapshot`), `Mode` (the role's runtime tool mode) and `Thinking`. `AgentAskOptions` sets per call `UseSession`
  (false is a one-off: no history read or written, no long-term memory writes, its own cancellation scope), `Mode`,
  `Thinking`, `RoutingProfileId`, `Attachments` and `SystemPromptAddition`. Without a model `AskAsync` throws
  `AgentNotConfiguredException` and `AskResultAsync` returns `Ok = false`, both with "No model endpoint is configured:
  open F2 > AI Settings and choose a model, or set the backend, base URL and model on the CoreAISettings asset (or call
  CoreAi.GetSettings() and configure it from code)." Session turns are the chat's turns, one at a time (the
  orchestrator queues a second); a one-off runs beside them (the orchestrator has no default cap on concurrent
  runs, `MaxConcurrentOrchestrations` 0). Everything is async, WebGL included. The role-addressed
  `CoreAi.AskAsync/AskResultAsync/StreamAsync/SmartAskAsync/OrchestrateAsync(..., roleId)` stay as they are for NPCs
  and other agents.
- `DefaultChatRole.For(policy)`: the Agent when the composition has the Lua tools, SmartChat otherwise.
- `RoleDefinition.PersistChatSession`, `AgentMemoryPolicy.SetChatSessionPersisted(roleId, bool)` and
  `IsChatSessionPersisted`, also the **Persist Chat Session** field (`persistChatSession`) of the role definition
  asset: whether a role's chat-surface conversation survives a restart.
- `BuiltInRoleDefinitions.CreateAs(roleId, newId)`: a copy of a built-in role under another id with the original's
  prompt.
- `AgentContextReportRecorder` fills the session snapshot's `context_report` slot: `AiOrchestrator.ContextReports`
  measures each turn's request part by part (system prompt, tail blocks, user message, each tool definition) and keeps
  the latest per role, so `agent_session` and `AgentSessionSnapshot.ToJson()` show what the agent's turn costs at its
  start. The CoreAI scope registers it; nothing is measured without it.
- `AgentMemoryPolicy.IsRoleConfigured(roleId)` and `DescribeUnknownRole(roleId)`: whether the policy configures a role,
  and the refusal text for one it does not.
- Tool mode per role (`AgentToolMode`: `Full`, `ReadOnly`, `NoTools`): `RoleDefinition.ToolMode` and
  `AgentMemoryPolicy.SetToolMode`, applied from the next request to the role's tools and to the request's own tools.
  `ReadOnly` keeps only tools that change nothing (no `IsMutating`, none of `AgentToolModes.MutatingToolNames`, no
  control that starts sub-agent work), `NoTools` sends none; each adds one replaceable prompt line
  (`SetToolModePromptNote`), and `SetReadOnlyModeTool` classifies a host tool by name.
- Sub-agents may start sub-agents when a host allows it: `OrchestratorModeOptions.MaxSubAgentDepth` (default 1, off;
  hard ceiling 4) and `MaxSubAgentsPerSubAgent` (3), read at every start and step. A sub-agent below the deepest
  level gets its own team controls bound to it; a child reports to its parent, never to the lead; Stop cascades;
  one budget window and `MaxTeamMembers` bound the whole tree. `SubAgentMemberSnapshot` gains `ParentName`, `Depth`
  and `Path`; the status line names a child's parent once (`agent-3 (for agent-1) working`).
- `AgentOwnerId` (conversation key + sub-agent path) and `AgentOwnerContext.Current` (set for each sub-agent step):
  the owner identity background work reports to.
- `AgentContextReport` measures a request's context per part on the shared meter, and `AgentContextBudgetOptions`
  holds the start ceilings (8000 chat agent, 6000 sub-agent copy, 4000 report-only target) that the start budget
  tests pin.
- The universal agent's live checklist: `CoreAI.Tests.PlayMode.UniversalAgentLiveChecklistPlayModeTests`
  ([Explicit], category `LiveLlm`) runs the production Agent against one OpenAI-compatible endpoint
  (`COREAI_TEST_BASE_URL`, `COREAI_TEST_MODEL`, optional `COREAI_TEST_API_KEY`): a plain question, a small Lua build, a
  skill read, a delegated task the lead answers while the copy works, and a background job; it prints one Markdown
  row per case (result, tool calls, tokens, seconds). See `Assets/CoreAiUnity/Docs/RUNNING_LIVE_TESTS.md`.

- Offline Roblox API accounting pins the full engine dump and Creator datatype/library/global reference, including
  constants and empty datatype documents. Existing catalogs and final Lua dispatch provide explicit fallbacks after
  concrete bindings. Generator negative tests, exact enum checks, actual Lua namespace probes and a reviewed runtime
  read lock distinguish unverified bindings from real behavior tests. The dedicated RBX API TODO tracks gradual
  implementation; inventory coverage is not feature parity.

- **F2 AI Settings: Current / Endpoints / Statistics.** Endpoint-first selection, one Fetch models / Test connection /
  Apply row, secondary copy drafts, and endpoint management with one removal confirmation. Provider-local model
  discovery uses Anthropic headers or compatible Bearer auth and clears stale lists. Provider-reported streaming usage,
  session/last-turn/persisted endpoint totals, reset and player-entered USD prices share replaceable device stores.
  Thinking, Remember, prices and deduplicated setup-failure navigation have runtime APIs; navigation waits until text
  input is idle and opens Current without resending the turn.
- **Chat usage and transient auto-continue.** CoreAI/F2 chats show last-turn/session tokens and estimated dollars only
  with entered prices; visibility, cost display and currency symbol change live. `ICoreAiUsageTracker`, detached
  snapshots/events and `CoreAiChatService.GetUsageSnapshot()` support other chat surfaces. The existing retry decorator
  owns streaming and buffered provider requests, including rate-limited tool follow-ups without rerunning earlier tools:
  six total attempts by default, Retry-After/body hints plus 250 ms or 1/3/7/15/30-second backoff, retry status, Stop
  cancellation and runtime policy setters. Permanent 400/401/403, expired total deadlines and already-streamed content
  are not replayed; the bounded parameter repair remains independent.

- **Runtime-toggleable, per-world skill authoring.** `WorldSkillStoreProvider.Apply(policy, options, currentWorldId)`
  opts configured roles into shared persistent skills; `Enabled` defaults off in the framework and every built-in role.
  The Block World opts its chat agent and its sub-agents in. Reapplying options enables/disables `manage_skills` and its one prompt
  line on the next turn without rebuilding agents; off preserves stored skills for reading. Hashed per-world directories
  reuse file-store/WebGL persistence, with read-only host skills, known-tool validation, count/size/name limits and
  reload/world-switch regression coverage. See `Docs/LLM_TOOLS.md` for layout and token cost. Live player/browser
  verification remains pending.

- **Project ZIP archives in F2 Mods and World.** Export/import all mods or a picked pack, the live world, local saves
  (including startup records and journals), and portable Hub/Graphics settings. Mods + World are selected by default;
  import previews versions and replacements before one confirmation, uses the existing world mutation gate and safety
  autosave, and preserves source bytes and on/off states. Named independently versioned parts skip/report unknown
  optional content and refuse unknown required content; corrupt/newer archives fail before mutation and credential
  fields are excluded. Public runtime policy changes defaults, enabled parts and overwrite decisions for the next
  operation. Desktop paths and a WebGL browser download/file picker share an engine-free C# ZIP API and replaceable host
  adapters. Skills remain a future archive part.

- **The Hub's World page: Save, Load and New world together.** The World Loads page is the **World** page now (page id
  `coreai.hub.world-loads` unchanged): **Save** writes the live world to a create-once manual slot (`SaveManualAsync`,
  the path `save_world` takes), **Saved worlds** lists the slots with **Load...**, which asks for the same one-use
  player confirmation as `load_world`, and **New world...** asks once more and then replaces the live world now with an
  empty one: the services and the Camera, no Terrain cells, no builds, no saved state, and a new `CoreAIWorldSeed` (1 to
  999,999) on the Workspace. The mods that are on start on it as on a fresh start and fill it (with none on it stays
  empty); the replacement runs through the shared world mutation gate with its `load_world-pre` safety autosave, and a
  world kept between starts drops its startup record and change journal and records the new world at once, so the next
  start opens it. From C#: `IRbxWorldPlayerActions` (`ListManualSaves`, `OpenNewWorldAsync(playerConfirmed)`) on
  `RbxWorldRuntimeSessionController`; `OpenNewWorldAsync(false)` changes nothing, and no AI tool is given it.
- Block World: `blockworld_world` 1.6.2 takes the Workspace's `CoreAIWorldSeed` as its seed when `BlockWorldSeed` is not
  set, so a new world from the Hub is new land; a world that has its own seed keeps it.
- **Send a message while the model's turn runs.** `LlmTurnInbox` (`AiTaskRequest.Inbox`, `LlmCompletionRequest.Inbox`,
  `ChatOverlayTurnRequest.Inbox`) takes the player's lines without touching the running stream or thinking. The tool
  loops (`SmartToolCallingChatClient`'s MEAI loop and its WebGL twin, `MeaiLlmClient`'s streaming loop) append them as
  user messages after a tool batch's results, before the next model request; a line that arrives during the final answer
  makes one more round, and the turn's text keeps both answers. The orchestrator records the delivered lines right after
  the turn's own message; a stopped or failed turn also records the lines it never delivered, and nothing starts by
  itself. The in-world chat (T) shows such a line at once as the player's and posts it to the running turn instead of
  refusing it as busy; a line typed during a host turn or another chat's turn waits and starts its own turn when the
  slot is free (`ChatOverlayController.WaitingLineCount`). The Lua chat (`coreai_chat` 1.1.0) does the same:
  `AIService:GetAssistant()` turns take another line through `turn:Post(text)`, `result.Undelivered` hands back lines
  the model answered before taking (the chat sends them as the next turn), and `/stop` hands the waiting lines to the
  stopped turn's history instead of starting a turn.
- **A save that waits too long names where it waits.** The mutation gate, the autosave behind a change, the kept world's
  record and the package store's transaction (its holder and its waiters) mark the step they are in; a step running past
  20 s is logged once by the frame pump ("World save work is waiting far longer than a save takes: ..."), so a hang in a
  player is read from its log.
- **A kept world saves a block at once.** A Terrain change in land the last record holds is appended to a change journal
  next to the startup entry in its own frame (29 bytes a block) and replayed at the next start, so a block survives a
  reload made right after it; the full record compacts the journal, and a torn journal replays its readable part and
  reports the rest. Records now start 2 s after the last change and at most 15 s after the first of a burst (they were 3
  s and 60 s). Not journaled, still on the full record: land the record lacks, writes over 4,096 cells, AI changes,
  instances, mod sources, Workspace attributes.
- **A kept world says how its save stands.** `CoreAIWorldSaveState` on the Workspace (`saved`, `pending`, `saving`,
  `failed`; absent when the world is not kept) and `CoreAIWorldSaveNote` (why, or that another tab of the game is open);
  no save, backup or undo snapshot holds them. The chat says when a record fails and when the world is saved again. In a
  WebGL player the browser asks "Leave site?" while a change is unsaved (`GuardPageLeaveWhileUnsaved`).
- **Orchestrator mode, Team style** (the new default of `OrchestratorModeOptions.Style`): the chat agent keeps answering
  every message and hands big jobs to background sub-agents by its own decision. `agent_start` returns a name at once;
  `agent_send` messages a working sub-agent at its next turn or continues a finished one with its conversation;
  `agent_read` lists them or shows one's state and output after a cursor; `agent_stop` stops one and returns its last
  answer. Sub-agents belong to the conversation and outlive the turn; a completion reaches the agent as `news` in its
  next team-tool result, in the next player turn, or as a wake turn (at most 4 per player message). A player message
  never waits behind sub-agents. Sub-agents cannot use the controls. `/agents [stop [name]]` lists and stops them; the
  status line names the busy ones between turns. Cost: +691 tokens per chat request with two sub-agents registered, 0
  with the mode off. Plan style (`declare_tasks` / `delegate_task`) stays behind `Style = OrchestrationStyle.Plan`. Not
  yet run with a live model.
- **MCP: every tool of the in-game agents is reachable.** Each function a role has, and each tool of its skills, is
  offered over MCP unchanged through `coreai_tools` (the agent camera's `camera_capture` / `camera_look` /
  `camera_orbit` / `camera_list`, `get_inventory`, host tools such as `game_state`, `scene_tool`, custom C# tools): same
  schema and result, images as image content. Not exposed, with reasons: `memory`, `wait`, `call_skill_tool`,
  `manage_skills`, the sub-agent controls. Opt out with `ExposeInGameTools` or `COREAI_MCP_INGAME_TOOLS=0`. A parity
  test fails when a role's tool is neither reachable nor listed. `initialize` returns the in-game Agent's working
  rules and points to the skills (about 290 tokens).
- **MCP: `world_tree` and `instance_get`.** The running world's instances like Roblox's Explorer, read-only: paths,
  class, child counts and key properties in pages, filtered by root, depth, class or name; one instance with its
  properties, attributes, tags and owning mod.
- **Mods: text measuring.** `TextBounds` and `AutomaticSize` of text objects measure the text, from the host's
  measurement or an estimate (DEV-74); text is measured only for auto-sized objects or after `TextBounds` was read.
  `coreai_chat` lines grow to their wrapped text.
- **Block World: W twice sprints in a browser too.** The second press counts within 0.4 s, a key repeat no longer
  cancels the sprint, and it lasts while W is held; a Sprinting mark in the HUD and a 15% wider field of view, eased in
  and out, show it.
- **Block World: the HUD shows whether the world is saved** (Saved, "Saving...", "Not saved: ...").
- **The in-world chat as a Lua mod.** `coreai_chat` (bundled, off by default) is the chat window built from Roblox GUI
  objects (`ScreenGui`, `ScrollingFrame`, `TextBox`, `TextLabel`): typing with the opening key kept out of the field,
  Enter on an empty line closing it, the answer streaming in, the status line with time, tokens and step, `/help`,
  `/agent`, `/model` and `/stop` as `TextChatCommand`s of the mod, villagers' and system lines in the same feed; every
  text, key and colour is in its `CONFIG`. It needs `CoreAiLuaAiOptions.AllowPlayerAssistantFromLua`; while it runs, the
  built-in chat steps aside. `Docs/CoreAIMods/LUA_CHAT.md`.
- **Mods: `AIService:GetAssistant()`** - the player's own agent from Lua (CoreAI's own API, DEV-140):
  `Send(text, {Role})` returns a turn with `TextAdded(delta, startsNewMessage)`, `StatusChanged(status)`,
  `Ended(result)` and `Cancel()`; the status is `{State, Tool, Characters, Tokens, Attempt, MaxAttempts, Step, Detail}`;
  also `IsAvailable`, `IsBusy`, roles and models. Off unless the host allows it (`AllowPlayerAssistantFromLua`), since
  this agent acts with the player's tools. Engine-free core: `ChatAgentTurns`, `ChatAgentStatus`.
- **Mods: `TextChatService` messaging (Roblox shape, DEV-142).** `TextChannels.RBXGeneral` and `RBXSystem`, `SendAsync`
  (a command of the chat's registry runs instead of sending; another line is delivered and offered to the host's
  pre-send hooks; `Metadata` says `CoreAI.Command` or `CoreAI.Taken`), `DisplaySystemMessage`, `MessageReceived`,
  `SendingMessage`, `TextChatMessage`, `ChatWindowConfiguration` / `ChatInputBarConfiguration` with `Enabled`, and the
  host's commands listed read-only in `TextChatCommands`. Host lines (NPC speech, command results) arrive as `RBXSystem`
  messages. Not built: `Timestamp`, translation, bubbles, filtering, `OnIncomingMessage`, `ShouldDeliverCallback`.
- Chat overlay core: `IChatOverlaySurfaceSwitch` (another surface claims the chat) and `IChatOverlayPlayerLineRouter`
  (`ChatOverlayController.OfferPlayerLine`).
- **MCP: a WebGL page and a phone link out to a local bridge.** A browser page cannot listen on a port, so the game
  connects out: `tools/McpBridge/coreai_mcp_bridge.py` (Python standard library) runs on the developer's machine, the
  page is opened as `?coreaiMcp=8591#coreaiMcpKey=<key>`, the game long-polls the bridge through `UnityWebRequest` (no
  browser plugin) and answers with the same dispatcher, and the client connects to `http://127.0.0.1:8591/mcp`. Loopback
  only, a Host check, no `Origin` accepted on `/mcp`, CORS only for loopback pages, a game key, one game at a time
  (`--takeover` lets a reloaded page in). A desktop build or the editor can use the same path with
  `-coreaiMcpBridge [port]` and `COREAI_MCP_BRIDGE_KEY`. Phones use the Hub's MCP tab (address, port, key, Connect):
  Android over `adb reverse tcp:8591 tcp:8591`, iOS or no adb through the bridge's `--lan <address>` (game routes only,
  a key of at least 16 characters). Checked live from a batch-mode editor through the bridge; a WebGL player and a phone
  are written, not yet run.
- **MCP: an MCP tab in the Hub.** `HubMcpPage` (assembly `CoreAI.Mcp.Hub`, attached through the new
  `CoreAiHubWindow.AnyWindowEnabled` event, so the Hub does not depend on MCP): the link's state and mode, the client
  address, sessions, requests, the last error, a start/stop switch, the client command with the token masked (Copy for
  the full one, "Show token" to draw it), and the bridge fields. Nothing is remembered unless "Remember on this device
  and reconnect at launch" is ticked.
- **MCP: `screenshot` with `screen: true`** captures the displayed frame with its interface (UI Toolkit panels,
  overlays) at the end of a frame. It is refused at once in batch mode or with `-nographics`, and fails after 5 s if no
  frame ends.
- **LLM stream: a tool call being composed is reported.** While a model streams a tool call's arguments nothing
  displayable arrives, so a turn that writes a long script looked idle. The OpenAI-compatible client now emits a
  metadata-only update per 256 argument characters or more (`MeaiOpenAiChatClient.ToolCallComposingMetadataKey`,
  `TryReadToolCallComposing`), and `LlmStreamChunk` carries it as `ComposingToolName` and `ComposingToolCharacters`
  together with `GenerationInProgress`, so a consumer that knows only the liveness signal behaves as before. A short
  call (under 256 characters) reports nothing.
- **Chat status: what the agent is doing, and how much it has produced.** `AgentStatusKind.ComposingTool` with
  `AgentStatusTracker.ToolComposing(tool, characters)`: the status line reads `writing a script` (an `execute_lua`
  call), `writing a mod` (`manage_mods`) or `preparing <tool>` (`ChatOverlayOptions.ComposingToolTexts`,
  `ComposingToolFormat`) instead of `thinking`. `AgentStatusTracker.OutputTokens` estimates the turn's output from the
  characters that arrived (answer, reasoning, tool-call arguments; `AddStreamedCharacters`, `CharactersPerOutputToken` =
    4) and the line shows it after the elapsed time: `writing a script · 12s · ~1.1k tokens` (`OutputTokensFormat`;
       empty
       hides it). `BackgroundDetail` is a line shown while no turn runs, for work that goes on in the background of the
       conversation. The chat's own wiring of these calls follows with the chat changes.
- **Block World: the view distance changes while the world runs.** `blockworld_world` 1.6.0 follows
  `BlockWorldViewRadius` live (1 to 16 columns; it used to be 1 to 8 and read once at load) and a host limit,
  `BlockWorldMaxViewRadius`. A longer radius streams the new rings nearest first and moves `BlockWorldViewStuds` (the
  fog) out ring by ring as each becomes whole, so the edge of the world is never seen; a shorter one brings the fog in
  at once and keeps the land already made. The mod publishes `BlockWorldStreamRadius` and `BlockWorldViewRadiusLimit`.
  The search for the next column is spread over steps (120 reads a step, under 3,000 instructions), so radius 16 stays
  inside a resume's budget.
- **Block World: a graphics settings mod.** `blockworld_graphics` (Block World 10 - Graphics): O opens a panel built
  from Roblox GUI objects (`ScreenGui`, `Frame`, `TextLabel`, `TextButton`) for the view distance, `Camera.FieldOfView`
  (50 to 110) and the sun's `Lighting.Brightness`. The choices are workspace attributes, so a world kept between starts
  reopens with them and a script or the AI can set them the same way. The HUD legend (1.2.4) lists O. No native code was
  added for it: the demo stays a set of Lua mods.
- **MCP: debugging a running game.** A debug start-up starts the in-game MCP server without editing a scene:
  `-coreaiMcp [port]` on the command line or `COREAI_MCP=1|port` in the environment (the editor, a desktop build), or
  the editor menu CoreAI > MCP > Debug Server In Play Mode. Off by default; a batch-mode editor honours only the
  explicit command-line switch, so test runs never bind the port. The token comes from `COREAI_MCP_TOKEN` or is
  generated; the debug path grants `manage_mods` and `save_world` unless `-coreaiMcpNoAdmin` or `COREAI_MCP_ADMIN=0`.
  Three new tools: `game_status` (platform and build type, versions, scenes, fps, log totals, every mod with its state
  and error count), `get_unity_logs` (the Unity log, not only mods: a ring of 1,000 entries read with a cursor, a level
  and a text filter, stack traces on request; the MCP token is redacted) and `get_performance` (fps average, minimum,
  p95 and maximum over a window, plus the profiler counters the platform gives, the missing ones listed). The server
  listens before a CoreAI scope exists and publishes the tools when one is built. Checked live against the editor in
  Play Mode on the Block World scene: status, frame rate, logs, `execute_lua`, `manage_mods` load and forget,
  `get_mod_logs`, `screenshot`.
- **Mods: `get_mod_logs` also reads the engine.** `source=unity` returns the engine's warnings and errors with a
  frame-rate summary, where the host composes the engine log (the Unity package does), so the in-game agent can see what
  its change did to the game and not only to its mod. It is one more argument, not one more tool: the Agent's tool
  definitions grow by 28 tokens (2,874 to 2,902).
- **Runtime diagnostics (core).** `IRuntimeLogSource` and `IRuntimePerformanceSource` with engine-free implementations
  (`RuntimeLogBuffer`, `RuntimePerformance`): a bounded log ring with sequence numbers and a frame-time window. The
  Unity package registers the process-wide readers (`UnityRuntimeLogCapture`, `UnityRuntimePerformanceMonitor`) unless
  the host registered its own.
- **Mods (MVP17): particles.** A minimal Roblox `ParticleEmitter`: `Enabled`, `Rate`, `Lifetime`, `Speed`, `Color`,
  `Size`, `Transparency`, `Texture`, `SpreadAngle`, `Acceleration`, `EmissionDirection`, `Emit(count)` and `Clear()`,
  drawn as pooled particle systems on the parent part (64 emitters on desktop, 16 in WebGL; DEV-139). It emits while it
  is the direct child of a part in the Workspace. The datatypes `NumberRange`, `NumberSequence`,
  `NumberSequenceKeypoint`, `ColorSequence` and `ColorSequenceKeypoint` are real (they were stubs; DEV-138). Not saved
  in a world package yet.
- **Mods (P5): `Highlight`, as in Roblox.** A silhouette outline and a tinted fill over a part or a model (`Adornee`, or
  the parent when it is nil; `DepthMode` AlwaysOnTop or Occluded; `Enabled`; `FillColor`, `FillTransparency`,
  `OutlineColor`, `OutlineTransparency`; at most 255 at once). Drawn through the replaceable `IRbxHighlightBackend` (a
  stencil outline shader, or a wireframe box per part where that shader is not supported) and saved in world packages as
  an optional `highlight` block.
- Mods (P5): `ClickDetector.MouseHoverEnter` and `MouseHoverLeave` fire as in Roblox, once when the pointer comes onto a
  detector's part within `MaxActivationDistance` and once when it leaves or goes over UI; in first person the crosshair
  is the pointer. For integrators: `IClickPickSource.TryPickWorld` and `TryGetRay` (default-implemented) give the hit
  point, the face normal and the Terrain cell under a screen point.
- **Mods (MVP17): sound.** Roblox `Sound`, `SoundGroup` and `SoundService`, local playback: `Play`/`Stop`/`Pause`/
  `Resume`, `Played`/`Paused`/`Resumed`/`Stopped`/`Ended`/`Loaded`/`DidLoop`, `Looped`, `PlaybackSpeed`, `TimePosition`,
  positional sound from a part with `RollOffMode`, a group's volume, `SoundService:PlayLocalSound`, `PlayOnRemove`; the
  numbers tween. A game provides its sounds by key (`RbxWorldHost.Sounds` / `RegisterSound`) or as Resources paths;
  `SoundService:GetSoundIds()` lists the keys (a CoreAI extension, DEV-133). CoreAI ships no sounds and never downloads
  `rbxassetid` content: an unknown id is a failed load with one log line naming both ways to provide it (DEV-134).
  Playback runs on the scheduler's clock, so a muted tab or a page before its first click sees the same `Playing`,
  `TimePosition` and `Ended`, and the sound joins at its position once audio is allowed (DEV-135). Output through pooled
  audio sources, 32 voices on desktop and 16 in WebGL (DEV-136). Not saved in a world package yet: a loaded world keeps
  the Sound instances and their properties come back as defaults.
- Mods (MVP4): `LuaCsRbxApiBindings.AddContextRule` lets a package add its side-only members to the script context rules
  before the first script loads.
- **Mods (MVP4): a world for a joining client.** `RbxClientJoinPayload.CaptureForRecipient` captures the world filtered
  for one recipient: nothing under ServerStorage or ServerScriptService, no other player's PlayerGui or Backpack, only
  `client` and `shared` sources, and a server script that stays visible arrives unbound, without its source.
  `RbxClientWorldComposition.Join` stages such a payload into a replica registry, refuses before anything is restored a
  payload that holds a server source, a source that declares no context, or anything under ServerScriptService or
  ServerStorage, creates no Player, and starts client scripts once the replicated local player exists. In process only;
  the transport is MVP5.
- **Mods (MVP4): `require` for shared modules.** `require` takes a ModuleScript (a `context: shared` mod) or a Roblox
  path string (`./`, `../`, `@self/`, `@game/`). The module runs once per requiring script and its value is cached; a
  module that yields makes the requirer wait. It must return exactly one value. A cycle raises `CYCLIC_REQUIRE` with the
  path; a module's error is raised at the `require` line with the module's own chunk and line, and the module stays
  failed for that script until its source changes or the script restarts. Another actor's module is NOT_AUTHORITY, a
  server-only module from a client script is CONTEXT_VIOLATION, and an asset id is refused (DEV-1, DEV-126, DEV-127).
- **Mods (MVP4): a script runs as the side it declares.** A script with `context: server` runs as the server whoever
  wrote it, and a `context: client` script runs as the client and the player at this screen: `RunService:IsServer()`/
  `IsClient()`, `Players.LocalPlayer` and the remote sender follow the context, not the author's grant. A server or
  client script that uses the other side's members (remotes, `UserInputService`, render signals, the camera,
  `ServerStorage`, `store_set`/`store_get`, `mods_call` into the other side) gets `CONTEXT_VIOLATION`, naming the rule
  and the fix. A client script starts once the local player exists (listed `waiting-for-local-player` until then), and a
  client copy of a world never creates players itself. Mods that declare no context are unchanged.
- **Mods (MVP4): `script.Enabled`, `script.RunContext` and `script.Source` are real.** Scripts read `script.Enabled`,
  `script.RunContext` and (deprecated) `script.Disabled`. Setting `Enabled = false` stops a script at the next frame and
  keeps what it built, `Enabled = true` starts it afresh; moving a script where it does not run (ServerStorage) or
  destroying it stops it, moving it back starts it. None of this writes the mod store. The host console (`execute_lua`)
  reads a script's `Source` and writes it (a reload with a new revision) or its `RunContext` (a restart under the new
  context); mods get NOT_AUTHORITY. Before, `Script.Source` answered NOT_IMPLEMENTED.
- Mods (MVP4): cloning a part that holds a running script makes a copy that does not run, and the mod is told once.
- **Mods (MVP4): a script starts only where it can run, and a shared module loads.** A `context: shared` mod now loads
  as a ModuleScript in ReplicatedStorage and is listed with run_state `module`; it never runs on its own (`require`
  arrives with a later step). A declared script starts only on its side: a client script never on a dedicated server, a
  server script never on a pure client, nothing in ServerStorage, a disabled script not at all; such a mod stays loaded
  and is listed with the reason (`not-on-this-side`, `container-does-not-run`, `disabled`). A declared script whose
  instance is missing from the loaded world is listed as `detached`, and a reload places a new instance and starts it.
  Mods that declare no context are unaffected.
- Tool calling: new optional `ILlmToolCallEffects.ChangesState(functionName, arguments)` lets a tool say per call
  whether it changes state; `LlmToolCallArguments` reads the arguments. `manage_mods`, `memory`, `world_command`,
  `component_command`, `camera` and `scene_tool` implement it; other tools fall back to `IsMutating` or the built-in
  mutating names.
- Skills: `BuiltInSkillReadsFitTheToolResultCapEditModeTests` fails when any read of any built-in skill, bare or by
  section, exceeds the default tool-result cap.
- **Mods: the AI can read and change a mod of any size.** `manage_mods get_source` returns pages of whole lines
  (`from_line`, `line_count`; each page carries `first_line`, `last_line`, `total_lines`, `total_chars` and, while lines
  remain, `next_from_line`). Each page is sized so its serialized result fits `MaxToolResultChars` and 16,000 source
  characters, so the pages concatenate to the exact source. Before, every mod over about 7,000 characters (every Block
  World mod but the survival mod) reached the model cut at 8,000 characters: in a WebGL play test a model asked to
  change the HUD mod could not read it and changed nothing.
- Mods: new `manage_mods edit` (`mod_id`, `old_text`, `new_text`, optional `replace_all`, `keep_objects`) replaces an
  exact piece of a mod's source and reloads it through the same path as `reload`: authorization, rate limit, backup
  trigger `manage_mods-reload`, revision, persistence, `keep_objects`, and a failed load changes nothing. Its refusals
  name the cause and what to send next. An `old_text` that differs only in CRLF/LF still matches, and `new_text` is
  written in the source's own line endings.
- **Mods: a world kept between starts.** `CoreAiModsLifetimeScope.keepWorldBetweenStarts` (`CoreAiWorldKeepOptions`, off
  by default; the Block World switches it on): the default world becomes the startup world and is recorded whole - the
  tree, Terrain cells and the exact mod sources - 3 s after the last change or at most 60 s after the first change of a
  burst, and at once on the new `/save` chat command, which answers with what it saved. A change is a Terrain write
  outside generation (the workspace attribute `CoreAITerrainGenerating` marks generation), a change of the workspace
  number `CoreAIWorldEdits`, a mod source change, a gated change, or a world-owned instance added or removed. At a
  restore a strictly newer bundled mod replaces the saved source by the seeder's rule and the old source goes to the
  revision history; a mod that fails to start is reported and left stopped while the rest of the world opens. One record
  of a radius-8 Block World takes about 120 ms on the main thread (TODO: the chunked encode).
- Mods: `execute_lua` returns what the script printed (`report()` and `print()` lines, the last 600 characters, with a
  note when lines were cut) as `Printed` next to `Output`, so a model that reports instead of returning sees its own
  result.
- **The Hub inside a play world (F2).** `CoreAiPlayWorldHubModule` puts the CoreAI Hub over a play world: F2 opens it,
  F2 or Escape closes it, a hint names the key, and with no model it opens on AI Settings. While it is open it holds the
  keyboard, so the world, the chat keys and the mod console stand down. It applies the remembered server before the
  scopes build and makes the offline reply say "Press F2...". The Block World scene uses it.
- `LlmConnectionCheck` (engine-free): tests an OpenAI-compatible server the way a player needs it tested - the model
  list, then one short completion, over an `ILlmConnectionHttp` port - and names every failure in one sentence: no or
  invalid address, nothing answering, an unknown host, a browser's cross-origin refusal (naming LM Studio's Enable CORS
  and `tools/G11Proxy`), mixed content, a missing or refused key, a model the server does not have (with the ones it
  offers), a timeout, or an address that is not an OpenAI-compatible API. `LlmRememberedBackend` and
  `ILlmRememberedBackendStore` keep the tested server without its key.
- `ICoreAiUiFocus.HoldsKeyboard` and `ReportKeyboardHold` (default interface members): a screen that takes the keyboard
  while it is open holds it without being a text focus; `HasTextFocus` still means a focused text field. The world input
  bridge, the chat overlay's open keys, the chat panel's hotkeys and the mod console key stand down on `HoldsKeyboard`
  (DEV-124).
- **Graphics options and the look contract (`CoreAI.Look`, engine-free).** Low/Medium/High presets with per-switch
  overrides resolved by `GraphicsOptionsResolver`, the versioned `GraphicsOptionsJson` file format,
  `IGraphicsOptionsStore` / `InMemoryGraphicsOptionsStore`, `IGraphicsOptionsService` / `GraphicsOptionsService` and
  `LookMode` (`Apply`, `FillMissing`, `Off`). `LookAmbientOwnership` lets a system that drives the ambient light (a day
  cycle) claim it; the default look leaves the ambient alone until the last claim is released. The Unity look itself is
  listed in the `com.neoxider.coreaiunity` changelog.
- **UI focus contract.** `ICoreAiUiFocus` / `CoreAiUiFocus`: every CoreAI surface reports text focus and pointer hover
  per scope, so game controls can ignore input while a CoreAI field is typing or the pointer is over CoreAI UI.
- **Typed failures for the string APIs.** `LlmErrorCode.NotConfigured` (15; never retried or failed over),
  `LlmTurnFailure` and `LlmRequestFailedException`, one failure rule for every string facade, with 401 response text
  redacted.
- **Runtime UI interpreter (`CoreAI.RuntimeUi`, engine-free).** A UXML reader and a USS subset parser and cascade: type,
  `*`, class, name, descendant and child selectors with `:hover`, `:active`, `:inactive`, `:focus`, `:disabled`,
  `:enabled`, `:checked` and `:root`; UI Toolkit specificity with theme sheets before screen sheets; custom properties
  with `var()`, fallbacks and cycle reports; 74 longhands and 8 shorthands; templates with `AttributeOverrides`;
  placeholders for unknown elements; a line-numbered report with a stable code for everything not applied; hard parse
  limits; `RuntimeUiTheme` design tokens with the default `cai-*` classes; `IRuntimeUiTextInputFocus`.
- **In-world chat core (`CoreAI.ChatOverlay`, engine-free).** A slash-command parser and registry
  (`IChatCommandRegistry`, `ChatCommand`; names and aliases ignore case, a handle removes its registration,
  `replaceExisting`), a dispatcher that answers commands and unknown commands locally before anything reaches the model,
  the built-in `/help`, `/agent`, `/model` and `/stop`, a feed that streams an answer into one line, a fade rule, an
  agent-status tracker (thinking, answering, running a tool, retry, elapsed time) and `ChatOverlayController` with
  replaceable ports. Pre-send hooks (`IChatOverlayPreSendHooks`) are offered every plain player line before the agent,
  and a line a hook takes never reaches it. `ChatMarkdownText` turns model Markdown into plain text or render-safe
  Markdown, finds the stable prefix of a streaming answer and splits pipe tables (`ChatMarkdownSegment`).
- **Orchestrator mode (`CoreAI.Ai.SubAgents`).** A lead agent plans, declares the tasks (`declare_tasks`, shown before
  the first delegation) and hands them to sub-agents defined as data (`SubAgentDefinition`, `SubAgentRegistry`; an
  allowlist never contains `delegate_task`). `DelegateTaskTool` and `SubAgentDelegator` run a sub-agent in a fresh
  request that carries only its task and the context the lead passes; sub-agent turns have no chat history and see
  durable memory only with `useRoleMemory: true`. `OrchestrationPlan` and `OrchestrationStatusText` hold the plan and
  render its HUD line; `PlayerInstructionQueue` and `OrchestratorChatDriver` make an instruction sent during a plan wait
  for it, and Stop ends the plan, clears the queue and cancels the waiting turns. Per-plan budgets cover calls, tokens
  and parallelism (1 by default) with one cancellation scope per plan; `OrchestratorSession` /
  `OrchestratorSessionRegistry` keep one session per conversation; `ILeadInstructionsProvider` supplies the lead prompt.
  `OrchestrationChatOverlayBridge` shows the plan in the in-world chat, and `/orchestrator on|off|status` (alias
  `/lead`) switches it. `OrchestratorModeOptions` is off by default.
- **Per-request history, memory and tools.** `AiTaskRequest.HistoryMode` (`AiTaskHistoryMode`) and `MemoryMode`
  (`AiTaskMemoryMode`) let one turn skip the role's chat history or its durable memory snapshot.
  `AiTaskRequest.RequestTools` offers tools on one request only: they are merged after the role's tools, replace a role
  tool with the same name, are filtered by `AllowedToolNames` and are shown by the session inspector.
  `AiTaskRequest.ConversationId`. `LlmRequestProgress` through `AiTaskRequest.Progress` /
  `LlmCompletionRequest.Progress` re-arms the idle deadline of `TimeoutLlmClientDecorator` and of the chat service.
  `AgentStatusTracker.Detail` / `SetDetail`. The defaults keep every existing request unchanged.
- **Roles and tool profiles as data.** `RoleDefinition` and `BuiltInRoleDefinitions` (the nine built-in roles, applied
  by a fresh `AgentMemoryPolicy`); `ApplyRoleDefinition` replaces a built-in role or adds one, with a prompt reference,
  an inline prompt and a routing profile. Tool profiles (`BuiltInToolProfileIds`: `lua-builder`, `world-builder`,
  `vision`, `npc`, `observer`, `inventory`) are filled through `AddToolToProfile` (an instance or a per-role factory)
  and `AddSkillToProfile`; the per-role wiring is unchanged. `AgentBuilder.WithModeEnforcement()` (ChatOnly sends no
  tools; ToolsOnly turns history off by default) and `WithToolProfile()`; without enforcement a ChatOnly/ToolsOnly
  mismatch is a build warning. A `Build()` before CoreAI starts is queued and applied when `CoreAIAgent` initializes
  (`AgentBuilder.ApplyPendingBuilds`), and dropped on reset; an unconfigured role warns once. `PromptTokenCostMeter`,
  prompt-regression fixtures (scripted, plus an explicit real-model run through `COREAI_PROMPT_EVAL_*`) and the
  `PROMPT_TOKEN_COSTS.md` table.
- **Decision models (`CoreAI.Decisions`).** `IDecisionClient.DecideAsync(DecisionRequest)` answers typed questions
  (`YesNo`, `Choice` with 1 to 255 options, `Score` with 1 to 10 levels) with the chosen option, a probability vector, a
  confidence and a `Calibrated` flag; failures are typed `LlmErrorCode` results with named reasons, and an invalid
  request is refused before it is sent. Backends: `SystemOneHttpDecisionClient` (`POST {base}/systemone`: llama.cpp,
  Ollama, LM Studio, TypeSafe), `OpenRouterDecisionClient` and `LogprobDecisionClient` (any OpenAI-compatible chat model
  through single-token labels and `top_logprobs`; uncalibrated). Per-consumer routing with a capability gate
  (`LlmEndpointDescriptor.DecisionProtocol`, additive) and a model-list probe, per-consumer budgets on the host clock,
  `NpcDecisionPolicy` and the opt-in `PlayerAutopilotPolicy`, whose fallback decisions are deterministic and marked as
  fallbacks. See `Docs/DECISION_MODELS.md`.
- **Autopilot control.** `AutopilotController` / `IAutopilotControl` drive a character from a decision model, with a
  status that names the model or the fallback and its reason, and the `/autopilot [on|off|status]` chat command
  (`AutopilotChatCommand`).
- **NPC agents (`CoreAI.Ai.Npc`).** `INpcDirector` / `NpcDirector` with personas, addressing rules (name, follow-up,
  interaction, proximity, line of sight), a who-answers arbiter, per-NPC cooldowns, world calls-per-minute and
  concurrent-turn budgets, one turn per NPC (a newer line supersedes), the per-NPC memory topic `npc:<key>`,
  in-character fallback lines, the `NpcAddressed` / `NpcSaid` / `TurnEnded` / `LineIgnored` events and replaceable
  speech sinks. `NpcChatHearing.AttachTo(IChatOverlayPreSendHooks)` lets villagers hear the in-world chat before the
  player's agent, so a line addressed to a villager never reaches the agent. A villager keeps the player's unnamed lines
  for its follow-up window only while the player stays within its hearing radius (when both positions are known). A line
  that starts with `ai`, `@ai` or the AI's chat name is never offered to a villager, even right after a conversation
  (`NpcAiAddress`; `NpcChatHearing.AiAddressAliases` and `AiDisplayName`); the chat name yields to a villager who
  answers to the same name. `NpcListenerPositionRelay` carries the listener's position from a world built later;
  `NpcDialogueActuator` (talk asks, greet says), `CompositeNpcActuator` and `NpcAddressedDecisionFeed` connect villagers
  to decision models. See `Docs/NPC_AGENTS.md`.
- **Binary replication wire codec, format version 1 (engine-free).** `ReplicationWireEncoder` / `ReplicationWireDecoder`
  write Spawn, Patch and Remove records with delta-coded ids and revisions, a per-packet string table and the
  whitelisted members; CFrames use a 1/1024-stud grid, an exact identity and the 24 axis-aligned rotations, and a 6-byte
  quaternion otherwise; Color is 8 bits per channel. Owner, origin and access fields never reach the wire, and a
  malformed, oversized or foreign-version packet is refused with a reason. `ReplicationPublisher` publishes per tick
  (last write wins, token-bucket budgets defer rather than drop, remotes queued behind the state they follow) and
  `ReplicationWireReceiver` is the replica end. Neither is wired into the Lua bindings or the Mirror bridge yet.
- **Benchmark reporting.** A run without a graded scenario renders "no graded scenarios" with no score, grade or `0/0`
  verdicts (`BenchmarkReport.HasGradedScenarios`), and a graded run that scored zero keeps its score. `ModelComparison`
  lists such a run last and unranked and adds a like-for-like mean over the groups every compared model graded
  (`SharedGroups`, `LikeForLikeMean`). Benchmark targets take an optional JSON `displayName`, the report's model id,
  while the label stays the handle for files and filters.
- **Mods: player input, movement and flight.** `gameProcessedEvent` is true while CoreAI UI has text focus (keys) or the
  pointer over it (mouse); `MouseBehavior` locks the host cursor; `GetMouseDelta`, `MouseDeltaSensitivity`, mouse-wheel
  and thumbstick `InputChanged` (`Thumbstick1`, `Thumbstick2`); `UserInputService.TextBoxFocused`,
  `TextBoxFocusReleased` and `GetFocusedTextBox`. `Humanoid:Move` and free flight through
  `ChangeState(Flying / Freefall)` with optional noclip; `StarterPlayer.DevComputerMovementMode`, `CameraMode` and zoom
  distances (new enums `DevComputerMovementMode`, `CameraMode`), copied to `Player.CameraMode`, `CameraMaxZoomDistance`
  and `CameraMinZoomDistance` on join. The bundled control script `coreai_player_controls` walks, jumps, flies and reads
  the left stick. `RbxWorldHost.InputFocus` and `CursorPort` (`UnityCursorPort`). The motor seam gains default members
  `Move`, `SetFlying`, `IsFlying` and `SetNoclip`.
- **Mods: default camera and camera queries.** For `CameraType.Custom`, an orbit camera around `CameraSubject` or the
  local Humanoid (right-drag, locked-pointer and right-stick look, wheel zoom down to first person within the player's
  zoom distances, `LockFirstPerson`, collision pull-in), replaceable through `IRbxCameraModule` and
  `LuaCsRbxApiBindings.CameraModule` (null turns it off) and tuned with `RbxCameraModuleOptions`. The `Ray` datatype;
  `Camera:ScreenPointToRay`, `ViewportPointToRay`, `WorldToScreenPoint` and `WorldToViewportPoint`; `Camera.FieldOfView`
  (1 to 120) and `Camera.ViewportSize`. `RbxWorldHost.SetCamera(Camera)` before `Initialize` chooses the camera a world
  drives.
- **Mods: `UxmlService` (CoreAI-only).** `game:GetService("UxmlService")` builds screens from UXML and USS text while
  the game runs, replaces either text live, queries elements by selector, reads and writes text, value, visibility,
  classes and single styles, fills list rows and connects `Clicked`, `ValueChanged` and `Submitted` as ordinary script
  signals. Screens belong to their mod: unloading removes them, and a hot reload replaces the screens it re-creates and
  keeps their element state. Per-mod budgets (`RbxUiBudgets`: 32 screens, 4,096 authored elements, 8,192 writes per
  frame by default); errors carry `UI_*` codes; while a field has focus or the pointer is over a screen the game sees
  input as processed. The rules are engine-free behind `IRbxUiBackend`; `RegisterRuntimeUiLua` registers the surface and
  every world the mods composition builds gets it.
- **Mods: Roblox GUI classes.** `ScreenGui`, `Frame`, `TextLabel`, `TextButton`, `TextBox`, `ImageLabel`, `ImageButton`,
  `ScrollingFrame`, `UICorner`, `UIPadding`, `UIStroke`, `UIScale`, `UIListLayout`, `UIGridLayout`,
  `UIAspectRatioConstraint` and `UISizeConstraint` are real, creatable classes; `StarterGui` is a real service and
  `PlayerGui` has a class. Each `ScreenGui` in the local `PlayerGui` is shown as one screen of the factory `UxmlService`
  uses, laid out engine-free (scale and offset, `AnchorPoint`, padding, list and grid layouts, constraints,
  `AutomaticSize`) under the same budgets, with `MouseButton1Click`, `Activated`, `MouseEnter` / `MouseLeave`,
  `TextBox.Focused` / `FocusLost` and `GetPropertyChangedSignal`. Creating a GUI instance needs the `Ui` capability.
- **Mods: voxel Terrain.** `workspace.Terrain` with `FillBlock`, `FillRegion`, `ReadVoxels`, `WriteVoxels`, `Clear`,
  `ReplaceMaterial`, `WorldToCell`, `CellCenterToWorld`, `CellCornerToWorld` and `CountCells` in Roblox's call shapes,
  over an engine-free store of 16×16×16-cell chunks with separate desktop and WebGL budgets, one change event per write
  and copy-on-write snapshots. Cells draw as face-culled cubes, one mesh, renderer and collider per chunk, with the
  material catalog's shared materials; changed chunks are re-meshed in the frame of the write under a budget, and water
  is a transparent surface without a collider. The renderer and the mesher are replaceable. Rays that hit Terrain answer
  `workspace.Terrain`, the cell's `Material` and the face `Normal`. The `Region3` datatype (`new`, `CFrame`, `Size`,
  `ExpandToGrid`) replaces its stub global.
- **Mods: day cycle and lights.** The day-cycle slice of `Lighting` (`ClockTime`, `TimeOfDay`, `GeographicLatitude`,
  `Brightness`, `Ambient`, `OutdoorAmbient`, the minutes methods, `GetSunDirection`, `LightingChanged`) behind a
  replaceable `IRbxLightingSink`, applied only once a world drives its lighting; `PointLight` with a per-tier light
  budget (64 on desktop, 8 on WebGL, the nearest kept on), reconciled by `RbxLightReconciler` over a replaceable
  `IRbxLightBackend`. `RbxWorldHost` drives the scene's sun and ambient from `Lighting` (Drive Scene Lighting) and draws
  PointLights (Draw Lights). `UnityRbxLightingSink` claims `LookAmbientOwnership` while it drives the ambient and
  releases it at the end of `Revert`; the new constructor `UnityRbxLightingSink(Light, LookAmbientOwnership)` takes the
  ownership to claim. Tweens of `Camera.FieldOfView` and of Lighting and Light properties.
- **Mods: Luau math.** `math.noise`, `math.clamp`, `math.round` and `math.sign`, matching the reference behaviour, with
  C# `RbxPerlinNoise`.
- **Mods: Materials v2.** Animated `CoreAI/Rbx/Water` (moving procedural normals and Fresnel reflection; refraction and
  depth tint on the PC tier, alpha fallback on WebGL; `RbxWaterTime` clock) for `Enum.Material.Water` parts and voxel
  water; Glass refraction on the PC tier (`RbxSceneTextures`, keyword `_RBX_SCENE_TEXTURES`); Plastic, SmoothPlastic and
  Salt surface detail; texture-catalog emission (`EmissionMode`, `RbxMaterialEmissionDefaults`), so CrackedLava glows;
  partial `Transparency` draws an alpha-blended copy of the material (`IRbxTransparentMaterialProvider`); the opaque Rbx
  shaders draw the DepthNormals pass, so parts receive SSAO.
- **Mods: AI from Lua.** Roblox's `TextGenerator` (`GenerateTextAsync`, `ContextToken`, `JsonSchema`, a world quota) and
  CoreAI `AIService` agents (`CreateAgent`, `Ask`, `Say`, `Hear`, `Replied`, `Addressed`), behind the framework setting
  `CoreAiLuaAiOptions.AllowAgentsFromLua` (off by default) and the `LuaCapabilities.Ai` capability.
- **Mods: character agents (`CoreAI.RbxApi.Agents`, engine-free).** The local player's live position as the NPC
  listener, Humanoid actuators that walk with `MoveTo` (never `Humanoid:Move`, so the player's input always wins), state
  providers, an input watcher, the player autopilot that hands control back at once on real input, death or a world
  change, and villager brains enabled by the `NpcAgent` / `NpcBrain` attributes. Mods talk to them through attributes
  only: `Autopilot`, `AutopilotGoals`, `AutopilotState` and `AutopilotGoal` on the Player, `NpcAgent`, `NpcBrain`,
  `NpcAction` and `NpcState` on a villager Model. The mods composition runs them over every world it builds
  (`CoreAiWorldAgents`).
- **Mods: instant edit loop.** Write-behind pre-mutation autosaves: an AI edit runs at once, and when the store proves
  before the edit that no limit can refuse the backup, the encode runs a frame later (at 2,048 Parts the work in front
  of an edit drops from capture plus 70 to 86 ms to capture plus about 4 ms); a crash between edit and write is reported
  at the next start as one missing backup. `IRbxWorldUndoService`: undo and redo of AI changes, the last 10 per actor,
  refused with a reason when anything else changed the world since. A configurable rate limit (count, window, off
  switch) shared by `execute_lua`, the mutating `manage_mods` actions and MCP `manage_mods`, with `GetBudget()` for a
  HUD; a refusal says the code did not run and when the next call is accepted. The startup record is debounced
  (`StartupRefreshDebounce`, 1.5 s in the mods preset).
- **Mods: one-click play world.** `CoreAiPlayWorldBootstrap` and the menu **CoreAI/Setup/Create Play + Create World**
  build a playable world with four replaceable modules: controls (the local player joins every published world,
  including one a load or `/undo` replaces), look, default content (a 2048-stud baseplate with its top at 0 and a spawn
  pad, loaded as a preset mod that is never stored or undone) and the in-world chat. The world chat gains `/undo`,
  `/redo` (on the chat's own actor history, with a reason when there is nothing to do) and `/fly`; a command the game
  registered first is kept. `CoreAiPlayerCameraSettings` switches the default third-person camera off for a game that
  owns its camera. `CoreAiModsLifetimeScope` gains `playerCamera`, `worldChatCommands` and `allowAgentsFromLua`. See
  `Docs/CoreAIMods/PLAY_WORLD.md`.
- **Mods: mod folders.** A mod's folder is its `/`-separated `category` (a one-level category is a one-folder path, so
  existing mods and packages load unchanged), with named path errors (`CoreAI.Mods.Folders`, engine-free). The folder
  tree has branch counts, a search that keeps matching branches open, remembered folds and an allocation-free row list;
  folder operations (create, rename, move a folder or a mod, delete an empty folder, switch a branch on or off) refuse
  with stable codes. The Hub Mods page shows mods in a virtualized tree (`ModFolderTreeView`) with "Move to", branch
  toggles and new, rename and delete-empty folder, and an **About** action that shows a mod's description as Markdown
  (`CoreAiMarkdownView`, plain text without the renderer package). Moving a running mod does not restart it
  (`ILuaModSourceRetitler`). `manage_mods` lists by folder and returns the tree, loads into a `folder` and adds `move`,
  `create_folder`, `rename_folder`, `move_folder` and `delete_folder`; `ICoreAISettings.AiModsDefaultFolder` (empty by
  default) sets where the AI puts new mods. Empty folders are kept beside the mods in `.mod-folders`
  (`FileModFolderListStore`), one list shared by `manage_mods`, the Hub, the world package (`mod_folders`) and MCP; a
  bundled sample the player moved keeps its folder across a version bump. Also new: `IHubModFolderWriter`,
  `LuaModInfo.Category`, `HubModRecord.LoadOrder`.
- **Mods: world package blocks.** Terrain cells are saved in `Terrain/voxels.bin` (CAVX v1 strict run-length encoding,
  only when there are cells) and restored, and an AI edit of Terrain can be undone. PointLight properties (`light`), the
  driven day cycle (`lighting`) and StarterPlayer settings that differ from the defaults (`starter_player`) are saved
  and restored. The per-entry limit is 64 MiB (was 16 MiB), so a world at the desktop instance ceiling of 16,384
  instances can be backed up and its gated AI edits are no longer refused; WebGL players keep 16 MiB. An entry that
  inflates past the size its header declares is refused. `RbxWorldPackageLimits` and limit-taking `ReadPackage` /
  `WritePackage` overloads. A world without the new blocks writes the same bytes as before (see Breaking).
- **Mods: groundwork for scripts as instances.** Engine-free script contexts (`ScriptContext`, `ScriptRunRules`), the
  module require graph and path rules (`ModuleRequireGraph`, `RequirePath`, `ModuleRequirePolicy` with `CYCLIC_REQUIRE`,
  `CONTEXT_VIOLATION` and `NOT_AUTHORITY`), the `@coreai` header keys `context:` and `parent:` (stored as
  `LuaModManifest.Context`, omitted when empty), and replica staging that keeps the server's ids and revisions
  (`RbxWorldPackageRestoreOptions.RegistryAuthority`, `ReplicaRbxWorldSessionHost`). Nothing runs on them yet.
- **Mods: Block World demo.** A Minecraft-style game built from eight bundled Lua mods on the play world, inactive until
  switched on, with its own scene `Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity` (its own mods store, agents from Lua
  allowed for this scene only, a baked preview without Play). It opens in first person at 10:00 (V gives the
  over-the-shoulder view): a seeded, streamed voxel world with caves (tunnels and chambers, entrances to the surface,
  flooded at the shore, never through bedrock) under a per-frame budget, building at the crosshair with an outline and
  reach, a UXML/USS HUD with a hotbar, key legend and health, day and night with `/time` as a `TextChatCommand`,
  budgeted torches, `AIService` villagers with R6 bodies animated by the platform rig, an autopilot goal provider that
  carries out gather, build and go home in Lua, and a small survival loop (fall damage, death and respawn; no mobs,
  hunger or crafting).
- **Mods: scripts as instances (MVP4 step B1).** `Script`, `LocalScript` and `ModuleScript` are creatable instances
  (`RbxBaseScript`, `RbxLuaSourceContainer`; `SourceId`, `Enabled`, `Disabled`, `RunContext`), `Enum.RunContext` is
  registered, and a mod's `script` is a bound script whose `SourceId` is the mod id. Nothing runs from an instance yet;
  undeclared mods behave as before.
- **Mods: first person hides the local body.** `BasePart.LocalTransparencyModifier` is a real local-only property (never
  saved or replicated), and the default camera drives it with the PlayerModule rule: close to first person the local
  character is not drawn and casts no shadow; other characters stay drawn.
- **Mods: `TextChatService` and `TextChatCommand`.** An enabled `TextChatCommand` with an alias under `TextChatService`
  becomes a command of the in-world chat (`Triggered(textSource, line)`, the line never reaches the model); the game's
  own commands keep their aliases, and a command goes with its mod. Channels, `MessageReceived` and bubbles stay loud
  stubs.
- **Mods: `SelectionBox`.** `GuiBase3d`, `InstanceAdornment` and `SelectionBox` outline a part or a model (an
  axis-aligned box around its parts) with edges that rays and clicks never hit; `Color3`, `Transparency` and
  `LineThickness` tween. A world package saves them (see below).
- Mods: `UserInputService.TextBoxFocused`, `TextBoxFocusReleased` and `GetFocusedTextBox()` report GUI `TextBox`es.
- **Mods: default character body.** A spawned character is a Roblox R6 figure (`Head`, `Torso`, `Left Arm`, `Right Arm`,
  `Left Leg`, `Right Leg` and the invisible `HumanoidRootPart`), posed procedurally from the Humanoid state (idle, walk,
  jump, fall, land, fly, sit, dead); any Model in the Workspace with a Humanoid and a part named `Torso` is animated the
  same way. `Humanoid.AutoRotate` (readable and writable from Lua, default true) turns the body to face the direction of
  travel, and the default camera looks at the head of such a character (first-person eye 4.5 studs above the floor; the
  minimal character keeps 2.5). `LuaCsRbxApiBindings.CharacterRigs.Enabled` switches the animation off. Joints
  (`Motor6D`) and animation tracks are not built.
- **Mods: chat commands and selection boxes in saved worlds.** A world package keeps `TextChatCommand` aliases and
  switches (`text_chat_command`) and `SelectionBox` properties with the adornee by id (`selection_box`), restored
  without a revision change. An adornee that is not saved, or does not resolve on load, restores as nil with a
  diagnostic. A world without them writes the same bytes as before; readers up to 7.56.0 refuse a world that has them,
  by key name. `BasePart.LocalTransparencyModifier` stays local and is never saved.
- Mods: `Lighting.EnvironmentDiffuseScale` and `Lighting.EnvironmentSpecularScale` are real (default 1, clamped to 0..1,
  readable and writable from Lua, tweenable): the sky's diffuse light blends down to `Ambient`, and the sky's
  reflections scale with the specular value.
- `LookAmbientOwnership.SkyReflectionScale` and `SkyReflectionScaleChanged`: the engine-free seam through which a world
  scales the default look's sky reflections.
- **Mods: world package format version 2 reader (MVP4 step B2).** Every `Script`, `LocalScript` and `ModuleScript` in a
  version 2 package carries a `script` block (`source_id`, and on a Script or LocalScript also `enabled` and
  `run_context`). The reader accepts `format_version` 1 and 2 (`RbxWorldPackageSerializer.SupportedFormatVersions`) and
  refuses dangling or duplicate bindings, a class or `run_context` that disagrees with the mod's context, `run_context`
  Plugin, a block in a version 1 package, and a version 2 package that declares `minimum_reader_version` 1. A version 1
  restore reports `LegacyScriptPlacement`. Capture still writes version 1, so every world is written exactly as before.
- Mods: `Lighting.EnvironmentDiffuseScale` and `EnvironmentSpecularScale` are saved: the `lighting` block carries
  `environment_diffuse_scale` and `environment_specular_scale` only when they differ from 1, a block without them reads
  1, a value outside 0..1 is refused, and an AI edit of only a scale is an undoable change.
- **Mods: a player can scroll a `ScrollingFrame`.** The wheel, a touch drag and the scroll bars move the canvas;
  `CanvasPosition` follows (its signal fires, with no write charge to the mod) and stays inside the canvas;
  `ScrollingEnabled` and `ScrollingDirection` stop only the player, not a script; `ScrollBarThickness`,
  `ScrollBarImageColor3`, `ScrollBarImageTransparency`, both insets and `VerticalScrollBarPosition` are drawn;
  `AutomaticCanvasSize` fits on the first frame. Before, a script's `CanvasPosition` moved `AbsolutePosition` but not
  the picture.
- **Mods: `DataStoreService` (single player).** `GetDataStore`, `GetGlobalDataStore`, `GetRequestBudgetForRequestType`
  and the yielding `GetAsync`, `SetAsync`, `UpdateAsync`, `IncrementAsync` and `RemoveAsync` with a real
  `DataStoreKeyInfo`, using Roblox's limits, error codes and request budgets plus per-world storage caps
  (`RbxDataStoreOptions`). Data is kept in `CoreAI/DataStores` under the storage root, one namespace per game (the mods
  store id) and per world id, and is durable on WebGL. It is not part of world packages and `/undo` does not change it.
  Ordered stores, key listing, versions and the options objects are loud stubs.
- **Mods: the `leaderstats` player list.** A `leaderstats` folder under a Player shows its `IntValue`, `NumberValue` and
  `StringValue` children as columns at the top right, under mod screens;
  `StarterGui:SetCoreGuiEnabled(Enum.CoreGuiType.PlayerList, ...)` switches it.
- **Mods: declared scripts get their own world instance (MVP4 steps C1-1 to C1-3).** A mod whose `@coreai` header
  declares `context: server|client` or `parent:` gets one world-owned script instance, created before its main chunk
  runs, and its `script` is that instance. It sits under the `parent:` path, or under ServerScriptService /
  ReplicatedStorage and the mod's category folders; it survives reload and unload, costs no instance quota, is removed
  by a failed first load, and is removed or unbound by forget. An unknown `context:` is BAD_ARGUMENT, `context: shared`
  is NOT_IMPLEMENTED until `require` (step C4), and an unresolved `parent:` is BAD_ARGUMENT naming the segment. A mod
  that declares neither key runs exactly as before.
- **Mods: runtime self-repair of failing mods.** A mod whose current source the AI wrote and that starts failing while
  the game runs (3 failures in a row, the same line 3 times in 30 s, 2 budget trips in 30 s, or a quarantine) is
  repaired by one Agent turn at a time through `manage_mods reload`. The default mode `By Backend` repairs by
  itself only with a local model (LLMUnity, or an LM Studio or llama.cpp server on this machine or the local network)
  and, with a paid or unknown backend, sends nothing until the player types `/fixmod <id>`; `Automatic`, `Ask First` and
  `Off` stay. A repair joins the undo entry of the change it repairs, so one `/undo` takes back the request with its
  repairs and `/redo` puts back the repaired world; with another change in between it is its own entry named as a
  repair. Undoing never starts a repair: a version an undo put back is repaired only on `/fixmod`. At most 3 attempts
  with 10 s and 30 s backoff, each told what the one before changed and what came of it; a 5 s error-free verification.
  The "fixed" line quotes the model's own summary and names the way back, or says the fix removed handlers or most of
  the code. A mod the loop leaves alone while it fails all the time is paused (`LuaCsModRuntime.TryQuarantine`: its
  source and objects stay, a reload runs it again). Repair turns stay out of the chat history; one hidden system-event
  note records the outcome. Offline says one sentence per session. The player's own mods and bundled samples are
  reported, not rewritten (`CoreAiModSelfRepairSettings`, `RegisterCoreAiModSelfRepair`, `LuaModSelfRepairPorts`,
  `IRbxWorldRepairUndo`). `Docs/CoreAIMods/MOD_CONSOLE.md`.
- **Mods: the in-game mod console** (F8, `/console`): the log of the running mods with level and mod filters and the
  repair events, on the runtime UI host, without a text field so it never takes focus from the chat
  (`LuaModConsoleModel`, a 512-entry allocation-free ring; `CoreAiModConsoleView`); `LuaModLifecycleLog` writes the
  load, reload and unload timeline into the mod log.
- `ChatOverlayController.TryStartHostTurn` and `ChatOverlayHostTurnRequest`: a host-initiated turn in the in-world chat
  (status line, `/stop`, the busy rule, a quiet answer); `ChatOverlayHostTurnResult.Answer` carries the visible answer
  (at most 4,000 characters), and `HistoryMode` (also on `ChatOverlayTurnRequest`) keeps a host turn out of the role's
  chat history.
- **Mods: worlds with declared scripts are saved as package format version 2 (MVP4 step C1-4).** A world whose mods
  declare nothing is still written as format version 1, byte for byte. In a version 2 world a declared mod whose script
  instance the world no longer holds is detached and does not start, and a load reports what it skipped in
  `RbxWorldLoadResult.NotStartedMods`; in a version 1 world a declared mod starts and binds its saved script again; a
  `context: shared` source is never started as a script; client scripts start after server scripts.
- **Mods: `manage_mods list` and the Hub show each mod's script context, script path and run state (MVP4 step C1-5).**
  Deleting a mod in the Hub releases its script instance (`ILuaModScriptInstanceReleaser`).
- **Mods: Terrain sky exposure, caves are dark at noon.** `TerrainSkyExposure` (engine-free) gives every cell a
  block-game sky light (a cell with no solid cell above it is open; light spreads through Air and Water losing one level
  per cell and is gone six cells in), carried per face corner in the chunk mesh's vertex-colour alpha. The Rbx shaders
  scale only the sky's ambient and reflections by it and fall back to `Lighting.Ambient`; sun, point lights and emission
  are untouched, and the switch is a material float, so no shader variant is added. Parts take the exposure of their
  cell (`RbxPartSkyExposurePass`). A write relights only the chunks it can affect, in the same pump.
- **Mods: grass blocks.** `TerrainFaceMaterialRules`: per material a top, side and bottom material and an optional band
  of the top material along each side's top edge. The default `BlockWorld` rules draw a Grass voxel cell as a grass
  block (grass on top, Ground on the sides under a band of 3/16 of a cell, Ground underneath); `None` draws every
  material on every face; `With` adds a host's own. A drawing rule only: `ReadVoxels`, raycasts and saved worlds report
  Grass, and Parts are unchanged.
- **Mods: painted block tiles for Terrain cells.** A voxel cell is drawn with a block tile painted in code
  (`TerrainBlockPainter`, `TerrainBlockLook.Blocks` by default): one 16-texel tile per 4-stud face on the cell grid, for
  all 21 solid materials, through a terrain twin of the textured surface (`_RbxCellTiles`, no new shader variant). Parts
  keep the photographed catalog, and `TerrainBlockLook.PhotoSets` restores it for cells. Mud is drawn as tree bark,
  because Terrain has no log material (DEV-115). `RbxTerrainBlockTextures.Preload` paints every tile at once for a host
  that wants no first-use cost; it does nothing without a graphics device.
- **Mods: corner shade and calm water for Terrain cells.** The shade where blocks meet (block-game ambient occlusion) is
  carried in the terrain vertex colour next to the sky exposure, with quads split along the lighter diagonal. Terrain
  water is calm and turquoise and absorbs with depth (`TerrainWaterLook.Calm`), on the cells' own water material only.
- Mods: block look tiles: planks are drawn as four boards, the lawn and leaf tiles are calmer (two thirds of the former
  colour spread, same hue), and bark is an oak-log brown (mean about rgb(100, 78, 50), furrows at 0.6 of the ridges), so
  a trunk under its crown reads as wood.
- Mods: a part or character written darker than the open sky (in a cave, under the ground) gets its new sky exposure as
  soon as it moves to another cell, outside the round-robin budget (`RbxPartSkyExposurePass.OutOfTurnCount`), so a
  villager back in the open is no longer black on its shaded side.
- **Mods: characters on block terrain.** A character collides with a capsule over its whole body (feet to head) instead
  of the 2-stud root box, frictionless while it moves and gripping while it stands (`RbxCharacterBodyShape`,
  `UnityRbxCharacterMotor`). It jumps onto a one-block step while holding forward (0.2 s; the box never got on top),
  slides along walls at full speed, does not drift on a rim or a slope, and no longer passes its head through blocks
  (DEV-118, DEV-119). A character whose feet end up inside a solid Terrain cell is lifted on top of that column
  (DEV-120). Terrain colliders are built ahead for every enabled collider of a body, not only the first.
- **Mods: `Model:ScaleTo` and `Model:GetScale`.** Scale every part's size and offset around the pivot; `ScaleTo(1)`
  restores the model exactly, and a factor that is zero, negative or not finite is refused. A character's rig joints,
  physics capsule and first-person eye follow the scale. TODO: the scale is not saved in world packages yet.
- **Mods: Terrain streaming.** The exposure flood stops at the highest column top and keeps each chunk's light until a
  write near it; chunks build nearest the camera first under a frame budget that follows the last frames (about 4 ms
  while they are smooth, `TerrainFrameBudget`); nothing past the end of linear fog is built or drawn, and it is built
  when the fog moves out; Terrain colliders are built at most 4 per body and 8 per ray (a walk along the ray,
  `EnsureCollidersAlong`), and a character waits at most 0.25 s for a queued chunk. Measured in batch mode: the worst
  terrain pump step at view radius 4 went from 1.2 s to 79 ms.
- **Mods: swimming in Terrain water.** A Humanoid whose middle is under the surface swims (state `Swimming`): buoyant,
  moving along its Move direction and the camera's pitch at three quarters of `WalkSpeed`, rising while Jump is held and
  sinking slowly otherwise (DEV-121). It wades in water less than a body deep, jumps out at the surface onto a bank, and
  water breaks a fall with no `Landed`. Under water the view is a blue-green fog that gives the world's fog back on
  leaving, and the water surface is drawn from below.
- **Mods: characters block each other and never push one another** (DEV-122): a walker stops against another character
  or slides along it, so nobody is shoved into a block or off a ledge. A `MoveTo` walker waits and, after a second
  blocked, ends with `MoveToFinished(false)` so its script can choose another way (DEV-123;
  `Humanoid.MoveToBlockedSeconds`).
- Mods: world packages keep a Model's scale (`Model:GetScale`) and restore it; a world with no scaled model writes the
  same package as before. Water seen from below shows the water's own colour instead of the sky.
- **Mods: `Lighting.FogStart`, `FogEnd` and `FogColor` are drawn.** The Lighting sink makes linear fog in studs and
  claims the fog from the default look while the values differ from Roblox's defaults (`LookAmbientOwnership.ClaimFog`,
  `IsFogClaimed`, `FogChanged`); a world that sets none of them keeps the look's haze (DEV-116), and `FogEnd` at or
  before `FogStart` fogs everything past `FogStart` (DEV-117). The three properties are saved in the world package and
  restored by undo.
- **Mods: a roughness floor for polished materials** (Granite 0.38, Marble 0.22, Foil 0.18, Ice 0.12): the shader's
  `_RoughnessFloor` and the catalog's `Entry.RoughnessFloor`; a negative value means the material default, and
  Bridge/Fab imports write 0.
- `ProceduralSkyHaze` (engine-free): the horizon haze colour from the sun's height, used by the sky below the horizon
  and by the look's fog.
- **Block World: tree trunks are bark.** The generator grows trunks of Mud, which the block look draws as bark; breaking
  a trunk in survival gives planks, and the autopilot gathers trunks as wood. Fog distances follow the real edge of the
  streamed world, with dusk and night fog colours.
- **Block World: no leaves without a tree, and a readable dusk and night.** All trunks of a column grow before any crown
  and a tall tree's tip sits on its crown, so no leaf cell hangs in the air (the generator test counts leaf cells not
  connected to a trunk and expects none, whatever the order the columns are made in). The day and night mod sets the sky
  light it wants seen at dusk and at night and makes up for the host's dimming after sunset: the land stays readable at
  dusk and the open night is a dim blue, while caves stay black.
- **Block World: villagers stay on the land.** Four times a second a villager whose root is under the top ground of its
  column, close to the bedrock or on land that is not made yet is stood back on the ground or taken home (`NpcRescues`
  counts it); a villager is held in place until its land is made. The dusk haze is a dusky blue of the same brightness.
- **Block World: farther, faster, and it stays.** View radius 8 on desktop and 6 in WebGL with a generation budget that
  follows the frame time (radius 8 in 84 s in batch mode, where radius 4 alone took 93 s); a body 1.8 blocks tall with a
  jump of 1.25 blocks; sprint on Left Control or a double W; villagers step aside when their way is blocked; no fall
  damage into deep water and no sprint while swimming; torches come back after a restart (the mod keeps its own list);
  the legend shows F2 for the AI settings.
- **Block World: falling sand and a wall torch that leans.** A new mod, `blockworld_falling`: Sand with air or water
  under it falls, the whole run above it follows, one row every 0.1 s, also when it is placed in the air or its support
  is broken by the AI; a fall in progress is saved and carries on after a load. Shore caves stop two rows lower, so no
  generated beach stands over a flooded cave. A wall torch stands with its foot on the wall and leans 22.5 degrees out
  (it stood upright beside the wall). A block can be placed under yourself in a jump.
- **Block World: a bolder world and a first view worth opening.** Continent, hill and ridge layers give sandy shores,
  grass lowlands with woods, hills in steps, rock from the ninth row and snowy peaks from the twelfth, with cave mouths
  on hillsides; the spawn and the first heading are chosen so the first view shows relief, trees and water. A "Building
  the world" veil in the haze colour covers the screen until the first four columns exist (at most six seconds). The
  game opens in first person, V switches to third person.
- **Block World: the AI builds where you look.** The Agent's world state carries `CrosshairPlaceCell` with its live
  value, so a model that has never seen the demo can build "here"; `/undo` and `/redo` cover it. Villagers have homes on
  level ground.
- Benchmarks: `tools/perfbench` group `terrain` (mesher, sky exposure per chunk, light pass per edit).
- **Mods: the Luau standard library** for mods and `execute_lua`: `table.find`, `clear`, `create`, `clone`, `freeze`,
  `isfrozen`, `move`, `maxn`; `unpack`; `string.split` and `string.format` `%*`; `utf8`; `bit32` by Luau's rules;
  `math.lerp`, `map`, `log10`, `isnan`, `isinf`, `isfinite` and constants; `os.date` and `os.difftime` in UTC;
  `coroutine.wrap`, `isyieldable` and `close` over the guarded resume; a restricted `debug` (`traceback`, `info` and
  no-op profiling, with no hook, local or upvalue access); `newproxy`, `gcinfo`, `getfenv`. A library loop is charged
  the steps of the Lua loop it replaces and has per-call caps. `buffer`, `vector` and `string.pack` are NOT_IMPLEMENTED
  (planned for MVP14).
- Mods: Luau syntax through the downlevel: attribute lists (`@[...]`), attributes on function expressions and
  `type function` declarations now load.
- `LuauExportLint` (engine-free, codes LX001 to LX401): reports with line and column what a script uses that Roblox does
  not have - `goto`, labels, `_ENV`, CoreAI globals and services, elevated members and `@coreai` header keys; its CoreAI
  list is checked against a real mod environment by a test.
- **Mods: performance harness.** Reference scenes (an idle world, the top-level bundled samples, 2,048 and 16,384 Parts
  static or on Heartbeat) measured in the Editor by the explicit `ModsPerformancePlayModeTests`, in a player by
  `CoreAiPerfScenarioRunner` (`-coreaiPerf`, `COREAI_PERF_SCENARIOS`, a WebGL URL query) and headless by
  `tools/perfbench`, all writing the same report rows; the baseline is `dev-docs/PERF_BASELINE_2026-11.md`.

### Changed

- **`/compact [instruction]`** in the in-world chat (`CompactChatCommand`, registered with the other built-ins when a
  `IChatConversationCompactor` is given; the default sender implements it) and in the Hub chat panel compacts the
  active role's conversation now (`/compact keep the build plan`), with automatic compaction on or off; refused while an
  answer runs. From code: `IAiOrchestrationService.CompactConversationAsync(ConversationCompactionRequest)` (a default
  interface method; `AiOrchestrator` and `QueuedAiOrchestrator` implement it), `CoreAi.CompactConversationAsync`,
  `CoreAiChatService.CompactConversationAsync` and `CoreAiChatPanel.CompactConversationAsync`, returning a
  `ConversationCompactionResult`. The model gets no compaction tool: compaction is by threshold or on request only.
- New settings, runtime-changeable on every layer: `ConversationCompactionRoutingProfileId` (empty = the session's own
  route), `ConversationCompactionFallback` (`DropOldest` by default, or `None`) and `TraceReasoningMaxChars` (4,000; how
  much of a turn's reasoning the diagnostics keep, 0 keeps only its length).
- When the fixed part of a request (system prompt, tools, output reserve) alone comes near the threshold, compactions
  after the first wait for a summary budget of new conversation instead of running every turn (one warning).
- Large tool results are bounded once when they are stored, so what was sent stays what is sent.
- The turn's reasoning reaches `LlmCompletionResult.ReasoningContent` on every path (both streaming collectors keep the
  reasoning chunks; the non-streaming tool loops return the reasoning of every roundtrip), `AgentTurnTrace.ReasoningText`
  and `ReasoningChars` (the Live turn view), and `AgentRequestRecord.ReasoningChars` / `ReasoningText` (`reasoning_chars`,
  `reasoning_text` in `agent_session`). Inside one turn the rebuilt assistant tool-call messages keep their roundtrip's
  reasoning as `TextReasoningContent`, so a provider that wants it next to the calls gets it from the transport.
  `InGameLlmChatService` stores the answer without its think text.
- The OpenAI-compatible transport splits inline think text where it parses a response, with the stream filter's rules
  (a closed block, an orphan `R</think>A`, an unterminated `<think>R`, tags split across SSE chunks): the non-streaming
  parse and every SSE content path, the content-delta fast path included, give the answer as text and the reasoning as
  `TextReasoningContent`. A stream that is only reasoning ends as `EmptyResponse`, as a buffered one does.
  `ThinkBlockStreamFilter` passes a plain chunk (no `<`, nothing held) through without copies.
- `reasoning_content` is echoed only where the provider wants it (`MeaiOpenAiChatClient.EchoesReasoningContent`:
  DeepSeek and Moonshot's Kimi API, was the DeepSeek host alone) and only on assistant messages after the last user
  message, so reasoning of an earlier turn is never sent back.
- On the native Anthropic surface a tool loop that carries signed thinking is not summarized inside the turn (the API
  checks that turn's thinking as produced); it appends until the turn ends, and only a refusal as too long trims it.
  The frozen summary block is stable history, so the moving cache breakpoint covers it.
- Live smoke scenario 19 (in `--scenario cache`, `--context-window <tokens>`): a session through the real orchestrator
  across a compaction, checking that the summarizing request and the turns after it read the cache. The offline fake
  answers `tool_choice` none with text.

- **One shorter Agent prompt for the chat and every copy.** The Agent has one base prompt
  (`BuiltInAgentSystemPromptTexts.Agent`), byte for byte the same in the chat agent's system prompt and in every
  sub-agent copy's (pinned by `UniversalAgentStartBudgetEditModeTests.ChatAndCopy_SendTheSameSystemPrompt_AndDifferOnlyInTheirAddOns`);
  the roles differ only in their request tails. The LEAD add-on (`DefaultLeadInstructionsProvider`, Team style)
  decides by cost: one or two quick tool calls (look, read, list, switch a mod, answer from what it knows, a small
  edit) it does itself; writing or changing a mod, building something sizeable, a multi-step investigation or
  anything it would wait for goes to a sub-agent while it keeps talking with the player. The lead keeps its quick
  tools (camera, `manage_mods` list/enable/disable/grant, GUI inspection when present). The WORKER add-on
  (`CoreAiDefaultSubAgents.WorkerInstructions`) rides in the copy's tail, and the default copy also gets
  `manage_skills` when the host turned skill authoring on for the Agent, so both system prompts stay identical.
  Measured on the first request (generic composition with the Lua tools, 3 Lua skills, skill authoring and the Team
  tools): chat start 4299 to 4030 tokens (target 4000, ceiling 8000); system prompt 1302 to 1010 (5208 to 4037
  characters; the Agent prompt alone 883 to 587); request tail with the lead add-on 174 to 197; sub-agent copy start
  2763 to 2737 (ceiling 6000; 2502 without `manage_skills`). With `jobs`, `gui_tree` and the larger `manage_mods`
  of the same day: chat start 4475, copy 3187, the Agent's per-request total (default wiring with the camera) 4120.
  Block World estimates: about 6010 at the chat start and about 4100 for a copy. See
  `Assets/CoreAI/Docs/PROMPT_TOKEN_COSTS.md`.
- **The legacy World State page is "AI objects".** Its tab was "World" and its button "Reset World", which read as the
  Block World's reset and cleared nothing there: it drives `IWorldStateManager`, the objects C# `world_command`s
  spawned. Now the tab is **AI objects**, the title "AI objects (legacy)", the button **Remove AI objects**, and the
  page says it never touches Terrain, the Workspace or a kept world. Renamed rather than hidden: the page cannot tell
  whether a scene keeps a Roblox-style world, and scenes that still spawn world commands keep their controls. Element
  names are unchanged.
- Messages that pointed at "the World Loads page" (a refused undo, a world over the package limits, a startup selection
  that could not be restored) say "the Hub's World page".
- Block World: day and night change smoothly - the clock moves every frame and the light and fog every quarter of an
  8-bit level (they had jumped by up to 15% and 7 levels at once).
- Block World: world generation runs up to 24 steps a frame while frames are fast and 8 after a slow one (it was 8 at
  most, and in practice one on a 60 Hz display).
- Block World demo: orchestrator mode is on for the scene with one Lua sub-agent (`delegateBigJobs`; `/orchestrator off`
  in play), and the bundled Lua chat mod is installed so it can be turned on from the Hub's Mods page (`allowLuaChat`,
  `useLuaChat`).
- Chat: `ChatAgentTurns` shares the in-world chat's turn slot and status tracker
  (`ChatOverlayController.AttachExternalTurns`), so a host turn (self-repair, an orchestrator wake) never overlaps a
  script chat's turn; waiting tool events are applied at every stream chunk; `AIService:GetAssistant()` reports host
  turns and background work in its status.
- MCP: `manage_mods` `load` / `reload` / `edit` go through the world mutation gate like the in-game tool: a backup
  autosave first, serialized with other world changes.
- Mods: `TextBox:CaptureFocus()` on a box made or shown in the same frame waits for the GUI update, puts the caret after
  the text and keeps the held opening keystroke out of the box, whatever the keyboard layout typed for it (DEV-141).
- Chat overlay: the status counts the characters that arrive and shows the tool call being composed (the chat's side of
  the status states added earlier).
- MCP: the start line prints the token masked (`Qk3x****`); `-coreaiMcpPrintToken` or `COREAI_MCP_PRINT_TOKEN=1` prints
  it in full, and the Hub tab can show it.
- MCP: `get_performance` lists a per-frame counter that read 0 (nothing was rendered, as in batch mode) as unavailable
  instead of reporting 0.
- Block World demo: in a WebGL player the demo module also sets `BlockWorldMaxViewRadius` to 12 (radius 16 is about 3.8
  million cells against the WebGL Terrain's 4.2 million), and a mod the Block World folder gained in a later build is
  now installed into a world kept from an earlier build.
- **Tools read well to a small model.** The Agent's tool definitions cost 2,874 tokens per request (were 4,525;
  with the prefix and prompt 3,910, were 5,561): `manage_mods` 614 (was 1,472), `execute_lua` 194 (was 457), the camera
  functions 1,017 (were 1,352), `read_skill` 171 (was 208), and `call_skill_tool` is offered only while a skill of the
  role has tools or the role authors skills. Every Agent tool description is under 500 characters, pinned by a
  test; the how-to text lives in the skills. The list of invented Lua APIs is in the Agent prompt only. Benchmark
  runs before and after this change are not like for like.
- Tool calling: arguments a small model gets wrong are repaired before binding: "True" or 1 for a boolean, "5" or 5.0
  for an integer, a number for a string, and `modId` or `mod-id` for `mod_id`. A key that resembles a declared name the
  call left out (`start_line` for `from_line`) is refused before the tool runs, naming that name; any other unknown key
  runs and is named in `argument_note`. A missing or uncoercible argument is refused in one sentence (the name, its type
  and description, the value sent) instead of .NET text and a schema dump.
- Tool calling: a result over `MaxToolResultChars` starts with a note saying how much is shown and what to ask for
  instead (the tool's own advice through the new `ILlmToolResultCutAdvice`, a general sentence otherwise). `manage_mods`
  `list`, `versions` and `diagnostics` and a `memory` read size themselves to the cap and say how many are not shown;
  `memory` results drop their nulls; `list_autosaves` has `success` and `count`; `save_world` drops `"error":null`.
- Tool calling: a read repeated after the tool loop trimmed its history runs again
  (`ToolExecutionPolicy.OnToolHistoryTrimmed`): the refusal "use its earlier result" pointed at a result the model no
  longer had. Echoed calls that change state stay suppressed.
- Mods: a `load`, `reload` or `edit` that fails on a detached handler (`hooks_on('event') function() ... end`) or on
  double-escaped newlines names that fix in its error; the advice left the `manage_mods` description.
- Mods: when a play world stops (the session controller's `Dispose`) or the player pauses or quits, every record of the
  next-start world and the autosave behind the last AI change that are still being encoded are finished at once
  (`RbxWorldRuntimeSessionController.FinishWritesInFlightAtOnce`). The file write still yields a frame per 64 KiB, and a
  browser page that is closed gives no such chance.
- **Mods (MVP4): the default player controls are a client script.** `coreai_player_controls` 1.1.0 declares
  `context: client`: it lives at `ReplicatedStorage/System/coreai_player_controls`, drives `Players.LocalPlayer` only
  (the first-player fallback is gone, DEV-22 retired), and a world that holds it is saved as package version 2.
- Mods (MVP4): in declared scripts `logic_define` and `logic_reset` are server-side; from a client script
  `game:FindFirstChild*` and `game:WaitForChild` reaching ServerStorage or ServerScriptService raise CONTEXT_VIOLATION;
  `events_emit` from a server or client script reaches only mods on its own side (a mod that declares no context counts
  as the server side).
- Skills: the Rbx API skill's `scripting` section teaches script contexts, `parent:` and `require`; the Lua Modding
  skill no longer says `require` is missing. `PROMPT_TOKEN_COSTS.md` is regenerated.
- Mods (MVP4): reloading or reverting a module restarts the running scripts that required it; `ModReloadReport` lists
  `RestartedDependents` and `FailedDependents`.
- Mods: mod chunks are named `mod:<id>`, so a Lua error position reads `[string "mod:door"]:5:` instead of
  `[string "sandbox_chunk"]:5:`, and a host error is attributed to the chunk that raised it.
- **World packages are encoded a few milliseconds per frame.** Every package the file store writes (the autosave behind
  an AI edit, durable-first autosaves, manual saves, startup selections and the record of a kept world) is encoded in
  slices of at most a quarter of the frame (4 ms at 60 fps; `FileRbxWorldPackageStore(encodeFrameBudget:)`). Frames 250
  ms or more apart, as in a hidden browser tab, or a mutation waiting for the backup, finish the encode in one step.
  Format, limits and refusals are unchanged.
- Mods: a kept world's record encodes the world once (the startup digest and the package share the entries) and no
  longer stalls a frame. At view radius 8: 75-91 ms in one frame before, now 53-66 ms over 13-16 frames with the longest
  at 4.8 ms (measured engine-free on .NET 8; not measured in a player).
- World packages: `WritePackage` and `ComputeEntryDigest` run the same incremental encoder. On Mono the bytes are
  unchanged; on CoreCLR the deflate bytes differ from earlier releases while the entries are identical.
- World packages: the store encodes before it takes its transaction, so startup reads and commits no longer wait behind
  an encode, and a refused startup selection leaves no metadata file.
- Mods (MVP4): a reload that changes a script's class (a script to `context: shared` and back, a LocalScript to a server
  script) replaces the instance, keeping its name, place, children and `Enabled`; a failed reload puts the old one back.
  Before, such a reload was refused as not implemented.
- Skills: the Rbx API skill's scripting section names `manage_mods edit` next to `reload`.
- Docs: `PROMPT_TOKEN_COSTS.md` is regenerated. Its Rbx API rows had been stale, and it was missing the `data` and `rig`
  sections and the Lua Modding sections. Per request, the Agent now pays 4,525 tokens of tool definitions plus
  1,036 of prefix and prompt.
- Skills: "Lua Modding" is generated by `tools/generate_skills.py` from `skill-sources/LuaModding/`, like Rbx API, and
  is read in sections: `read_skill('Lua Modding')` returns its core and the section list (loops, events, full, example,
  errors), and `read_skill('Lua Modding', section=...)` returns one section.
- Mods: `get_source` of a source longer than one page returns the first page and `next_from_line` instead of the first
  16,000 characters with a marker. A caller that read `data` as the whole source of a large mod, MCP clients included,
  must follow `next_from_line`. `LuaModsLlmTool.ExecuteAsync` takes five new optional trailing parameters.
- Mods: `manage_mods export` of a bundle longer than `MaxToolResultChars` says the bundle arrives cut and cannot be
  imported, and points at `get_source`/`edit`.
- The `manage_mods` contract, the Agent prompt, the Lua Modding skill and both self-repair prompts tell the model
  to change a mod with `get_source` then `edit`, and to use `reload` only to replace a whole mod. Per request,
  `manage_mods` costs 1472 tokens (was 1242) and the Agent prompt 852 (was 824).
- MCP: `manage_mods` forwards `from_line`, `line_count`, `old_text`, `new_text`, `replace_all`.
- Mirror transport (`com.neoxider.coreaimirror`): compiled and tested against Mirror 96.11.4 (was 96.0.1); no source
  change was needed.
- **Lua VM: Lua-CSharp 0.5.8** (was 0.5.6). The official NuGet netstandard2.1 libraries of commit `c735770`, repository
  signatures verified, `.meta` files unchanged: `Assets/CoreAIMods/Plugins/Lua.dll` 453,632 bytes, SHA-256
  `2494E456E1B4D13D77665E5D3725B3EDED4B932F05D8B4B38492A3F98EB2CB7C` (was 438,272 bytes,
  `BE5ACC6819888E3EBDC2509EB7779D52E43B437C8EB1130E24C5CDA0407BAF3F`); `Lua.Annotations.dll` 8,192 bytes,
  `B8D2A81CD1AB1F171C2620D220D71A91286E9BD335D9AD4AC795B33194476F46` (was
  `9B3AAADAE38DA84195A15403F8DF135BDCFD9D37AE496348A1B3E0BA8892CDB2`). `IScriptEngine.EngineVersion` reports `0.5.8`.
  Visible to mods: `#t` and `table.sort` of a table filled backwards with nine or more elements now see every element;
  `obj:Method()` through a Lua `__index` function passes the object as `self` (0.5.6 passed the key); a positional
  `table.insert` shifts only up to the border `#t` reports; plain recursion stops at `LuaState.MaxCallDepth` (100,000
  frames a thread) with `stack overflow`. A Part member read, a method call on an instance and a Heartbeat handler fire
  each allocate 72 bytes less. `tools/update_lua_csharp.py` repeats the swap from two package files.
- `AgentMemoryPolicy.AddToolForRole` replaces a same-named tool in place instead of registering a duplicate;
  `AddOrReplaceToolForRole` returns the `ToolRegistrationChange`.
- `com.neoxider.coreai` declares its dependency on `com.unity.nuget.newtonsoft-json` 3.2.1.
- A role enforced as ToolsOnly gets no chat history from a chat-source turn, and an orchestrated turn without a routing
  profile uses its role definition's profile; an explicit profile still wins.
- `call_skill_tool` without a role id returns a reported tool error instead of throwing. The Merchant prompt asks for
  `get_inventory` only when the tool is available.
- The mods composition registers its Lua tools into the `lua-builder` tool profile instead of the Agent role; the
  per-role result is unchanged.
- Streaming reads content and reasoning deltas without a `JObject` per token: a strict reader takes the common
  `choices[0].delta` shape and hands every other chunk to the unchanged parser. A streamed token allocates 368 B instead
  of about 7.5 KB; updates, tool calls, usage, finish reasons and errors are the same on both paths.
- Mods: scheduler threads (`task.*` threads, signal handlers, a mod's main chunk) run under a guard hook that fires
  every four VM instructions, the window the execution guard already used, so code inside a thread runs about 3 to 4
  times faster. A step trip lands on the same instruction; a thread without a lifetime step cap is charged per finished
  window, so `LuaCsCoroutineHandle.ConsumedSteps` and the reported Lua steps can read up to three lower per resume.
- Mods: a guarded call, a thread resume, an idle scheduler frame and a Part member write to a prebuilt value allocate
  nothing; legacy `hooks_on` / `hooks_every` dispatch, signal handler fires and `task.wait()` resumes allocate less;
  envelope scopes are pooled and handler argument arrays reused. World capture and encode no longer rebuild the Material
  enum per Part (about 20 times faster capture), and `world.json` is written straight from the payload and decoded from
  its bytes.
- Mods: `ScrollingFrame.ElasticBehavior` raises NOT_IMPLEMENTED from Lua (the canvas always stops at its ends); the
  saved value is kept.
- Mods: `LuaCapabilities.All` includes the new `Data` capability (`1 << 7`); a host that must keep mods off storage
  masks it with `All & ~LuaCapabilities.Data`, and a mod header that lists its tiers must add `Data` to use data stores.
- Mods: `DataStoreService` in a DataModel the composition did not attach names the missing attachment instead of
  "planned for MVP16".
- Mods: `get_mod_logs` gains `since_reload`, `wait_seconds` (0 to 10; answers on the first warning or error; needs a
  host scheduler) and a `next_sequence` cursor, so a model can check what its change produced without polling; its
  contract grows from 239 to 272 tokens, and the MCP `get_mod_logs` forwards both parameters.
- Mods: Terrain chunk vertices carry a colour (28 bytes instead of 24), and chunk materials are copies of the catalog's
  with the same name, shader and textures.
- Mods: the Hub mod service lists mods without reading every mod's source.
- Mods: the file stores name new store namespaces and mod folders with 28-character digests (`Stores/s-...`, `m-...`,
  `CoreAiStorageNames`), so every store path fits a storage root of 121 characters with a store id (was 55: a confirmed
  world load failed for most Windows players with a long user or product name). Folders written by earlier builds keep
  their names and keep loading, updating and deleting in place; a confirmed world load stages its sources in a version-2
  session layout.
- Mods: `BundledModSeeder` reads every save back and reports mods the store did not keep in `SeedResult.Failed` and
  `FirstFailure` (and an error log) instead of counting them as installed or skipped; the mods composition logs that
  result as an error.
- Mods: the Rbx API skill documents the default camera, the camera queries, `Ray`, `UxmlService`, Terrain and
  `AIService`. Argument errors name a Ray as "Ray", and the loud stubs name the current plan phases.
- Mods: the "Rbx API" skill is read in parts. `read_skill("Rbx API")` returns a core (the rules, the creatable classes,
  the error list) and a list of 16 sections; `read_skill("Rbx API", section=...)` returns one section; `all=true` still
  returns everything. Every read fits the 8,000-character default tool-result cap: before, the 71,000-character text was
  cut to its first 8,000 characters in-game, so the model never saw terrain, UI or the examples. Estimated cost of three
  typical turns: 1,931, 3,750 and 3,617 tokens against 18,167 for the whole text. The Agent prompt says how to read
  sections.
- `SkillSet.FromTextContent` and `FromFile` split a text with `<!-- section: name -->` lines into sections
  (`FormatSectionMarker`, `ParseSectionMarkup`); a text without markers stays one document. A staged read of a skill
  without tools no longer mentions `call_skill_tool`.
- The Rbx API skill has one source, `skill-sources/RbxApi`, and `tools/generate_skills.py` writes both shipped copies;
  `SkillSourceCopiesEditModeTests` replaces the byte-identity test.

### Removed

- The execution guard's in-hook-flag workaround (`ClearInHookFlag`): Lua-CSharp 0.5.8 restores the flag after a hook
  throws, is cancelled or cannot set up its frame, and `LuaCsVmContractEditModeTests` fails on a VM build that does not.
  Going back to 0.5.6 requires restoring the workaround.

### Fixed

- **A world loaded without Terrain cells has its Terrain.** A package restores the Terrain only with its cells (the node
  itself stays out of the tree), so a world saved before its first block, and a new world, opened without
  `workspace.Terrain`, and a mod that builds land failed on its first line. A confirmed load and the startup restore now
  give such a staged world its one Terrain, with the live Terrain's limits, before its mods start; the undo's in-place
  restore does not, so it still gives back the world's exact bytes.
- **Hub Mods page: every row button is reachable at narrow widths.** A long status line ("id: ... caps: All stored
  (disabled) [bundled]") kept its whole width and pushed Edit, Delete and the rest past the panel's edge. The name and
  the status line now shrink with an ellipsis (the status line first; both whole in a tooltip), the buttons never
  shrink, and a view too narrow for a row's buttons puts every row on two fixed-height lines with the buttons on the
  second (`ModFolderTreeView.UsesTwoLineRows`), so the list stays virtualized.
- **Hub Mods page: pressing the Mods sub-tab goes back to the list.** From a mod's editor or About panel the Mods
  sub-tab used to do nothing; it now shows the list (`IHubSubTabRoot.ReturnToRoot`, raised by `HubSubTabView.TabPressed`
  on every press). An editor with an unsaved draft stays open and offers "Discard draft and go back", as its own Back
  does.
- **A character stands back up.** A Humanoid's body tilted from outside (a villager moved in the Hub, a script's
  `PivotTo` with a rotation) stayed lying, because its rotation is frozen against physics and the motor turned only the
  yaw while walking; each motor step now stands a tilted body upright, keeping its heading, as a Roblox Humanoid does. A
  body held by the rig (kinematic) is left to it.
- **A kept world no longer stops saving in a browser after a few world changes.** The package store's transaction lock
  was a `SemaphoreSlim`, whose waiter can resume on the thread pool, which a WebGL player does not run: in build 12 the
  record was handed the transaction and never resumed, so the record, the autosave behind the next change and every
  later `execute_lua`, `manage_mods` and save waited for good ("Saving..." stayed, blocks placed after it were lost on
  reload). The lock is now a FIFO of `UniTaskCompletionSource` waiters that the release resumes itself, with no
  scheduler and no context needed.
- **Block World: a villager under a roof stays on the floor.** The check that stands a villager back on the land took
  the highest ground of its column, so a block placed over a villager's head lifted him onto the roof; now only a
  villager whose body is inside a block is moved, to the floor of the first gap above it tall enough for a body.
- **WebGL builds no longer ship LlamaLib.** A browser cannot load native libraries, yet 3.9 GB of
  `StreamingAssets/LlamaLib-*` reached builds although the preprocess step had moved the project's folder away; the
  guard now also deletes the local-model folders from the build output's `StreamingAssets` after the build.
- A world opened from a package (a kept world included) keeps the camera's lens: `Camera.FieldOfView` could not be set
  there ("this world's host camera has no lens"), so in a player the Block World's field-of-view setting and the
  sprint's wider view did nothing. A value a mod sets while the world is staged reaches the camera when it is published.
- MCP in a WebGL, Android or iOS player: `coreai_tools`, `read_skill` and the other answers built from anonymous objects
  came back as `{}`, because managed stripping removed their getters; the MCP package now ships a `link.xml` that keeps
  `CoreAI.Mcp`.
- A saved world that cannot be opened at a start is no longer deleted by the first change of the fallback world; it
  stays until the player types `/save` or clears the selection. `/save` no longer answers "Saved" when the same refusal
  repeats.
- The Enter or Escape that closed the chat overlay no longer reaches the world's `InputBegan` unprocessed in the same
  frame (`IChatOverlayKeyboardHold`, `ChatOverlayController.HoldKeyboardThroughNextTick()`).
- Mods: a `TextChatCommand` parented into `TextChatService.TextChatCommands` is a chat command.
- Mods: the Enter or Escape that releases a focused `TextBox` no longer reaches scripts as unprocessed input
  (`UserInputService` keeps a key that begins in the step where a GUI `TextBox` lost focus processed).
- Mods: a click on a `ClickDetector` in first person is picked at the crosshair, the centre of the view, not at the
  hidden mouse position.
- Mods: a grey cube (and a sphere) no longer flashes at the world origin for one frame when the first part, SelectionBox
  or wireframe Highlight of a session is drawn.
- **Mods: land that streams in no longer refuses `/undo`.** `/undo` of the last AI change refused with "The world
  changed after your last AI change" whenever the world generator had built another piece of land in between, because
  every Terrain write counted as an edit. Terrain written while `CoreAITerrainGenerating` is true no longer counts; a
  block a player, a mod or the Hub writes still refuses (`RbxWorldStateMark.Of(registry, sourceChanges, terrainEdits)`).
- **Mods: a PointLight or SpotLight lights out to its Range.** On the Rbx materials (Terrain, parts, glass, water) a
  light used the engine's inverse-square falloff, which left most of its Range dark: a Block World torch with a Range of
  6.5 blocks lit one block. The Rbx shaders now shade point and spot lights with the engine's range window over a
  softened inverse square, `1 / (1 + 2 (d / Range)^2)`, never brighter than the light's colour times its Brightness. A
  torch lights the blocks about six cells around it, and the block it stands on is not brighter than before. Materials
  drawn with plain URP Lit keep the engine's falloff.
- Mods: the underwater fog takes the light that reaches the water: the full colour in open water by day, darker at
  night, near black in a flooded cave at any hour. Before, a flooded cave glowed teal at midnight as brightly as at
  noon.
- WebGL and mobile: the Mobile render pipeline asset lets eight additional lights reach one renderer (was four). A
  Terrain chunk is one renderer, so a fifth torch near a chunk switched off the light of another one on that chunk.
- Tests: the Block World cave checks look from the player's first-person eye with the own body hidden, pick a dry tunnel
  the sky's light does not reach, and judge the torch on the blocks around it. Since the 1.8-block body their fixed
  camera sat inside the body's shoulders, and their tunnel was flooded and seen through the underwater fog, so both
  failed although the torch light had not changed.
- **NPC brains: a villager greets once per visit.** In the Block World the chat filled with "Hello, Player1!" and "Good
  day, Player1." for as long as the player stood near a villager: the decision model, asked again every idle tick, and
  the fallback rule on every new approach each chose `greet`. `RbxNpcBrain` now lets one greeting through per visit
  (within `ApproachRadius`, until the player is beyond 1.5 times it) and never two within `GreetQuietSeconds` (120 s); a
  held greeting only turns the villager, and the model is told it already greeted. New options `GreetActionId` and
  `GreetQuietSeconds`, new property `GreetingsHeld`.
- Mods: `get_mod_logs` measures `wait_seconds` in time. It counted steps of at least one frame each, so in a hidden
  browser tab (1-2 frames per second) a 5 s wait took 50 frames, about 31 s, and ended as a tool timeout.
- Controls: in first person a free pointer over UI is neither locked nor turns the view, so a click on a button reaches
  it. In a browser the lock is granted on the next click, which took the click meant for a hotbar slot.
- Orchestration: a turn that ends without an answer after tools ran (a timeout, a failure, a cancellation) records,
  after the user's message, one tool record `turn_ended status=... answer=none reason=...` with those tools' results.
  Before, the user's message stayed in the history as an unanswered request and a small model went on to attempt it
  again on the next, different request. Turns in which no tool ran are unchanged.
- Settings: `CoreAISettingsOptions` declares `AiModsDefaultFolder`, and `From()` and `CoreAISettingsAsset.ApplyOptions`
  copy it. Before, a host's folder for new AI mods was lost whenever its settings went through `CoreAISettingsOptions`.
- **Tool calling: a read repeated after a change runs again.** Within one request a repeat of an identical successful
  call was answered "use its earlier result" even when a call in between had changed what it reads
  (`manage_mods get_source`, then `edit`, then the same `get_source` returned the old page). A successful call that
  changes state now makes the policy forget the earlier reads. Calls that change state keep their echo protection for
  the whole request, and identical reads with nothing changed in between are still suppressed.
- **Skills: the whole "Lua Modding" skill reaches the model.** Its one-piece read was 11,700 characters and was cut at
  the 8,000-character tool-result cap, so its later parts (the complete example, the common errors) never arrived. The
  bare read is now 5,084 characters and every section is under 2,000.
- **Chat overlay: a turn of tool calls alone reads as a sentence for the player.** When the model answered with tool
  calls and no words, the play chat showed the orchestrator's sentence for developers as the AI's own line ("Tool calls
  failed: execute_lua: NOT_IMPLEMENTED: ..."). The overlay now shows `ChatOverlayOptions.ToolOnlyDoneText` ("Done.") or
  `ToolOnlyFailedText` ("I could not do that. Ask again, or say it another way."), writes the tool names and errors to
  the log, and shows only the failure line when the turn then fails. Empty texts keep the orchestrator's sentence;
  `AiOrchestrator.IsToolOnlySummary` recognises it.
- **Mods: a mod the host loaded keeps its rights after a restart.** A mod written by the AI through the trusted host
  actor could write host-protected state (a Workspace attribute) when it was loaded and was refused after any restart,
  because only the owner's id was kept. The manifest records `OwnerHadHostAuthority` (written only when true), and a
  restored mod regains host rights only when the flag is set and its owner is still the composition's trusted host
  actor; a mod loaded by a restricted context stays restricted. Mods saved before this fix stay restricted until they
  are loaded again.
- Mods: when a failing mod reaches the player's chat, the chat gets a short line with the mod's name ("Something in this
  world stopped working (Falling blocks). The AI is fixing it."); the error, the id and the console and Hub hints stay
  in the mod log and the mod console.
- Mods: a character is held for a Terrain chunk only when the chunk it steps into has never been built, and then only
  its horizontal motion into it waits (at most 0.25 s). The first version of that rule held on any queued chunk and
  zeroed the whole velocity, so in a world that streams or is being edited a jump died at the height of a block; a chunk
  queued for a rebuild keeps its collider now.
- Mods: the self-repair loop is built on its first tick (`CoreAiModSelfRepairPump`), not while the mods scope's
  container is built. Built with the container it resolved the mod runtime in Awake, which built the world and, with a
  transport provider on the scope, its network bridge.
- Mods: after a renderer rebind a Terrain chunk could draw every material with one catalog material; the terrain
  material copies were shared by source material and are now one per slot.
- Mods: `xpcall`'s handler gets the `stack overflow` line instead of nil when the protected function overflows the
  engine's call depth (Lua-CSharp 0.5.8's native `xpcall` passes the error object, which that overflow lacks); applies
  to `xpcall`s with fewer than 8 counted calls open below them.
- Mods: every lit Rbx shader computed fog from device depth, so with fog on (the default look turns it on) every part
  drowned in full fog; fog now follows view depth.
- Lua in a sub-agent's reply is no longer executed by the envelope processor.
- Mods: a mod saved into a file store whose folder is too long for its Windows paths (a storage root over 86 characters
  with a store id) was silently not kept: `Save` returned normally, the seeder counted it as installed and no mod ever
  loaded. Every save there now throws `LuaModSourceStorageRootTooLongException`, which names the folder and what to do;
  the session refuses such a mod before it runs and the Hub shows the reason.
- Mods: an AI edit that changed only Lighting, StarterPlayer, StarterGui, PointLight or GUI properties ("make it night")
  was not an undoable AI change and was not recorded for the next start; it now is. A script that drives those settings
  every frame (a day cycle) adds no undo entry, writes no startup record and does not refuse an undo; another agent's
  gated edit of them still does.
- Mods: StarterGui copies in a player's PlayerGui (made the frame after a HUD is built, and on every respawn) and other
  instances below a Player no longer refuse `/undo`.
- Mods: `Humanoid.StateChanged` handed Lua handlers `(nil, nil)`; they now receive the old and new
  `Enum.HumanoidStateType`.
- Mods: a character falling fast passed through Terrain's mesh colliders; the character body uses continuous speculative
  collision detection.
- Mods: Grass, LeafyGrass, Ground and Sand glittered under a low sun because their roughness maps are much darker than
  the scale assumed; they are matte now (roughness scale 3.2, 1.6, 1.6 and 1.9), and LeafyGrass is lifted to Grass's
  brightness.
- Mods: water mirrored the sky's ground colour at grazing angles (brown patches with white rims on the sea); the water
  shader computes its own environment term with the ray lifted onto the water plane.
- Mods: disposing the Lua bindings of a world that was already destroyed threw `INSTANCE_DESTROYED` while detaching chat
  commands.
- Mods: a world restored straight through `InstanceTreeSerializer` keeps its Terrain as runtime infrastructure
  (`InstanceSnapshot.IsRuntimeInfrastructure`, `InstanceRegistry.RestoreInstance(..., isRuntimeInfrastructure)`), so
  after a save and load it no longer takes host/system instance quota.
- Mods: a body no longer falls through Terrain whose chunk collider is still queued: `UnityRbxPhysicsPort` builds the
  queued chunks around every simulated body and its next step before gravity moves it, and along every
  `workspace:Raycast` (`IRbxTerrainColliderReadiness`); the visual re-mesh budget is unchanged.
- Mods: cave water and wet rock no longer mirror the noon sky.
- Mods: `string.format` integer, float and inf/nan output matches Luau, and a CLR exception no longer reaches the script
  (`%x` of -1, `%d` of 1e20, `%5`); `table.unpack` no longer wraps at 65,536 values; a type assertion on a call
  (`f() :: T`) keeps one value as in Luau.
- Mods: `workspace:Raycast` hits Terrain on a host without a physics engine (a headless world marches the voxels, with
  the same filter rules).
- Mods: a mods scope disposed outside Play Mode destroys its frame ticker with `DestroyImmediate` instead of logging an
  error.

### Upgrade notes

- Mod storage: a build older than this one sees an empty mod store under a store id, and cannot load (so refuses to
  capture) a mod this one saved in the default store; it never reads a wrong mod, but do not downgrade a player's
  storage.
- The bundled control script `coreai_player_controls` is an active bundled mod and is seeded into existing mod stores; a
  game with its own controls switches it off or leaves it out of its store. The Block World mods are seeded inactive.
- Host implementations of `IRbxCameraRig` (new `GetFieldOfView`, `TrySetFieldOfView`, `GetViewportSize`) and
  `IInputSource` (new `TryReadThumbstick`) keep compiling through default members.
- A mod header that lists capabilities explicitly gets UI only when it lists `Ui`; `AIService` agents need `Ai` and
  `CoreAiLuaAiOptions.AllowAgentsFromLua`.

## [7.56.0] - 2026-10-28

Released on `main` with tag `v7.56.0`. Full EditMode 8,307: 8,292 passed / 0 failed / 15 skipped; hermetic PlayMode 395:
391 passed / 0 failed / 4 skipped. The real-provider (OpenRouter `:free`) demo cases did not run: every request was
refused with HTTP 401 because the local test key is not an OpenRouter key. They stay open in
the [verification report](../../dev-docs/completion-2026-10-27/FINAL_VERIFICATION.md) together with the manual
input/visual and player/IL2CPP/browser/device gates.

### Changed

- Mods stores (`FileLuaModStore`, `FileLuaModSourceStore`, `FileRbxWorldPackageStore`) and `LuaLogFileSink` resolve
  their default folders from `CoreAiStorageRoot`, so a host or the test run can move them together with the Unity host's
  stores. Explicit root arguments still win.

### Fixed

- `FileLuaModSourceStore` ignores `.staging-<id>` folders left by an interrupted first save when listing mods and
  counting them against the stored-mod limit; such a folder holds a complete manifest and was shown as a second copy of
  the mod.

## [7.55.0] - 2026-10-28

Released on `main` with tag `v7.55.0`.
The [verification report](../../dev-docs/completion-2026-10-27/FINAL_VERIFICATION.md) lists the saved receipts and the
gates still open at release: the three failed real-provider (OpenRouter) demo cases, manual editor
input/movement/material-visual checks, and player/IL2CPP/browser/device runs.

### License

- Releases from 7.55.0 on are under the [PolyForm Small Business License 1.0.0](LICENSE.md)
  (`PolyForm-Small-Business-1.0.0` in all seven `package.json` files), replacing PolyForm Noncommercial 1.0.0. Personal
  and non-commercial use and use by small businesses (fewer than 100 people and under 1,000,000 USD (2019) revenue in
  the prior tax year) are free; larger companies need a commercial licence from neoxider@gmail.com. Earlier releases
  keep the license they were published under. Every package folder now ships its own `LICENSE.md`, and the gateway
  client documentation no longer carries the superseded CoreAiPro notice.

### Added

- Portable Gateway Client with scoped authentication, quota checks and optional usage reporting, plus a standalone .NET
  usage example and Unity composition adapters.
- Reusable code-editing contracts and bounded document history. The runtime mod editor defaults to Lua, keeps
  independent language buffers and exposes Python as an unsupported execution stub.
- Eight opt-in Lua examples covering animation, waypoints, tweens, collectible respawn, saved score, round state,
  bounded conveyor work and incremental maze search.
- Per-invocation Lua startup limits and cancellation, including dispatch through a retained runtime facade after world
  replacement. Later mod resumes retain the host's normal execution policy.
- Benchmark live-stream stall detection: scenario and total deadlines measure the gap since the last provider/tool
  activity; gaps of at least `COREAI_BENCHMARK_PROVIDER_STALL_SECONDS` (default 120) are recorded as Environment stalls,
  reported with the elapsed gap and retried.

### Fixed

- Source and memory migration preserve scoped ownership, strict persistence capability truth, UTF-8 identity validation
  and first-install source transactions.
- Streaming queue writes with available capacity avoid per-chunk closure and async-frame allocations while retaining
  cancellable backpressure and oversized-chunk handoff.
- Lua lowering preserves reserved environment semantics and resolves floor helpers lazily; reentrant Rbx material
  teardown releases acquired ownership once.
- Hub binders, Escape handling, settings save receipts, MCP listener shutdown, stale Mirror session release and per-turn
  benchmark inactivity have targeted regression coverage.

### Changed

- Updated compatible Unity automation and managed dependencies; retained the documented Unity/MEAI/System.Text.Json
  compatibility ceilings.
- Published real-provider PlayMode acceptance uses explicit OpenRouter configuration and isolated production file
  stores; manual input, rendering and built-player coverage remain separate gates.

## [7.54.0] - 2026-10-25

[Acceptance evidence](../../dev-docs/fix-wave-2026-10-24/README.md) records root-accepted source joins and measured
portable/Windows gates, exact exceptions and unrun limits. Publication uses the Git tag
and [GitHub release](https://github.com/NeoXider/CoreAI/releases/tag/v7.54.0). Intake findings are not a count of
runtime-confirmed fixes.

### Fixed

- Orchestration freezes supplied actor/memory scope, including empty scope, before awaiting. Terminal outcomes follow
  validation/history/publication/cleanup. Actor cancellation selects trusted actor, connection session and optional
  role; independent logical scopes remain distinct and global cancellation stays administrative.
- Queued streaming bounds retained chunks/bytes with cancellable producer backpressure and a one-item oversized-chunk
  handoff. Defaults are64 chunks/1 MiB per active stream; this is backlog accounting, not a total provider/heap bound.
- Provider adapters preserve typed failure, usage and side-effect receipts through retry/fallback/auth refresh.
  Malformed known SSE fields fail explicitly, quoted date strings remain strings, and comments/usage/unknown extensions
  remain compatible.
- Memory/skills preserve callable restrictions, bind role-specific tools per invocation, count expanded descriptors and
  clear replaced prompt/catalog state. Optional summary CAS and disposable snapshots prevent stale commits and release
  prepared generations; legacy store interfaces retain their documented weaker contract.
- File stores preserve corrupt source/conflicting migration bytes, use opaque versioned keys and bounded shared/resident
  state, and distinguish absent legacy identity from explicit invalid tags before rewriting. Persistence arming is
  distinct from browser transaction completion.
- Mods preserve scoped WorldEdit policy, generation fences, same-root transactions, bounded logs, fair dispatch,
  collision-safe identities and owned HTTP cancellation. Optional SaveStrict reports local commit/arming separately;
  legacy Save stays best effort. MOD-003 finite startup defaults remain a configuration limitation.
- Rbx repairs cover ray/UDim conversion, material leases, clone ownership, signal cleanup, tween admission and bounded
  UTF-8 serialization. Luau lowering adds resource limits, correct loop/continue/label handling and a trusted iterator
  seam without exposing raw metatables; full Luau parity is not claimed.
- Crafting matches overlapping requirements independently of order; schema checks preserve strings and reject nonfinite
  numbers. Actual projection-shader GPU regressions and a scaled/baked pair support the Editor projection correction,
  with player/device variants separate.
- Benchmark gates preserve custom/interrupted evidence and truthful timing. Empty tool-trace arrays no longer fabricate
  provider activity, optional PNG failure retains SVG fallback, and replay/G6 controls preserve chunk effects, original
  geometry and grading thresholds. Historical model evidence is unchanged.

### Integration and verification

- [Supplied multiplayer sessions](../../Docs/CoreAI/MULTIPLAYER_SESSIONS.md) documents host-owned
  identity/admission/lifetimes, per-operation actor context, durable partitions and factory ownership. Roles may
  coincide across players; independent worlds need host storage/world composition.
- Portable Core 2,850 Passed/3 NotExecuted, Lua1,932 Passed/41 NotExecuted, analyzer 8 Passed, both Node harnesses and
  version/opt-in checks passed. Windows EditMode 7,917 Passed/0 Failed/13 Skipped and final hermetic Windows PlayMode
  386 Passed/0 Failed/2 batch EndOfFrame skips are accepted selections with exact two EditMode/two PlayMode
  environmental exceptions.
- Raw mixed Windows runs included a local structural skill-cost test; it is now Benchmark/Explicit/manual-only and
  absent from the final hermetic result. No model-quality or broad live-provider acceptance is inferred. An earlier
  cancellation watchdog timeout remains unreproduced despite later scoped/full passes; no product/root-cause fix is
  claimed. Built-player/IL2CPP/browser durability/device/real-network/load/performance/quality gates remain separate.

## [7.53.0] - 2026-10-16

### Fixed

- Benchmark repair retains ISO timestamps, exact kept JSON/Markdown/trace evidence, repetition identity, legacy row
  order and unchanged summary numbers; corrupt manifests and missing evidence are handled explicitly. Secret rejection
  covers nested credentials and authorization values.
- Deadline-driven cancellation keeps its typed timeout attribution even when a timer fires early; the original LLM
  exception constructor remains binary compatible.
- Benchmark legacy repair preserves per-scenario Markdown evidence, provider token flags, tool-failure counters and
  scores; selected-target checks, measured legacy timing, bounded atomic commit retries and lightweight tolerant run
  listing harden resume.
- Typed response-wait expiry remains an Environment failure after usable provider output. Benchmarking uses the
  precompiled Newtonsoft reference; report segments and penalty details use camelCase.

### Added

- Portable benchmark run manifests, atomic per-target scenario checkpoints, compatibility validation, legacy report
  import and ordered resume/merge with preserved grading evidence and segment metadata.
- Typed LLM timeout evidence distinguishing total request deadlines, response-wait expiry and transport timeouts.

## [7.52.0] - 2026-10-15

### Added

- Response wait: a global and per-endpoint limit (default 180 seconds, 0 disables) on the wait for the
  first model delta and on every gap between deltas. Reasoning, text and tool-call fragments count as
  progress; keep-alive comments and processing metadata do not. Buffered calls apply it to the whole
  response.
- Explicit llama.cpp/Strata-compatible reasoning controls: `reasoning_budget_tokens` and the chat-template
  thinking flags.
- Optional per-target benchmark `temperature` (`temp` alias, 0..2) in JSON targets, validated and
  round-tripped. Run metadata and model summaries record it as nullable; the Markdown header says
  "provider default" when it is unset.

### Changed

- The total LLM/HTTP request timeout defaults to 0 (unlimited); values saved in existing assets are kept.
- The default output cap is 262144 tokens. It is sent only when the override is enabled or a value is set
  explicitly; an explicit zero keeps its meaning.
- The hidden 15-second starved-stream restart is replaced by the response wait, so a model that is still
  thinking is no longer restarted silently.
- The Game-Creation Benchmark sends no temperature: every target uses its provider/model default unless the
  target sets one.

### Fixed

- A configured deadline survives streaming retries and endpoint fallback and surfaces as one timeout
  without restarting inference; transport timeouts reported on their own keep the retry policy.
- Reasoning-only assistant messages are kept out of the visible request history.
- `reasoning_text` deltas are parsed and empty reasoning aliases fall through, so valid thinking deltas
  count as stream progress.
- Total and response-wait limits stay independent of parallel tool and session behaviour.
- Successful provider responses are tracked per request and attempt without synthetic stream chunks.
- Buffered HTTP calls read the response body under the response-wait token. Mono buffered the body without
  the token, so a provider that sent headers and then stalled was not bounded in Unity.

## [7.51.0] - 2026-10-15

### Changed

- **Request settings resolve per call, agent, endpoint, then global defaults.** Nullable temperature and
  max-token overrides distinguish inheritance from an explicit value; a zero output cap stops inheritance.
  HTTP streaming and non-streaming requests apply typed temperature, token caps, sampling, and reasoning
  after `ExtraBodyJson`, so typed values win only for the fields written on that request. Positive caps
  use `max_completion_tokens` with the OpenAi reasoning dialect and `max_tokens` otherwise. Provider body
  setters reserve structural keys; unset typed sampling/reasoning fields remain available to provider JSON.
  Legacy HTTP settings that implement only numeric temperature/max tokens do not opt into overrides:
  absent per-call options omit both fields. Explicit endpoint overrides still participate in precedence.
- **Game-creation benchmark: suite version 1.16 → 2.0.** No 2.0 score is comparable with a 1.x score. The suite has
  35 scenarios (36 with the G6 image-feedback twin): 28 regular and 7 extreme.
- **G6 is graded on build geometry.** `G6BuildAnalysis` reads every part back through the world's Lua surface and
  measures the castle from above: curtain walls enclosing at least 400 square studs of open courtyard, a ground-level
  gate 3-16 studs wide, towers at least 4 studs above the wall crest, a free-standing keep, at least 3 roofed
  structures, at least 5 objects inside the walls and 4 beyond, and a spread of at least 1500 square studs over a
  48 x 48 span. Construction quality is scored for every build: at least 95% of parts grounded, no duplicates, at most
  10% z-fighting, 5% hidden and 5% squashed round parts. The goal states these thresholds in its WHAT IS MEASURED and
  CONSTRUCTION paragraphs. Material and shape variety still score; the 20+ materials checkpoint (`material_breadth`)
  is gone, and colour is not scored. A `COREAI_BENCHMARK_FREEBUILD_SUBJECT` build is judged on subject-neutral
  signals only (spread, height, separate objects). A world that holds parts but cannot be read back is a framework
  fault, not a model failure.
- **Grader loopholes closed.** G1 grades the final scene (a destroyed object no longer counts), checks every pair of
  objects for the 1 m spread the goals now state, adds hidden samples (`score_formula` 17 and 100, `win_condition`
    50) and a `prefab_keys` checkpoint in `g1_constraint_budget`. G2 adds `win_condition` 99.5, 100.5 and -5, more
        `g2_multi_arg_damage` samples and clamp cases, and crafting reject cases. G3 adds tiered prices 21 and 100,
        clamped
        regen with other `max_hp` values, Fibonacci 15 and 18, and all seven non-winning boolean-dungeon combinations.
        G4
        adds `hidden_fights` and `hidden_session` checkpoints (combat and shop weights now sum to 120, normalised to
          100)
        and edge cases. G5 seeds the Chest in `g5_protected_chest` and counts parenting under it as touching it, counts
        refused non-spawn attempts in `g5_spawn_only`, counts every non-`world_command` attempt in `g5_exactly_three`,
        and
        charges `g5_no_lua` per call instead of per turn. G7 checks y = 1 in the key puzzle and samples `key_found`
        along z
        and diagonals. G8 rejects single-axis position/rotation pollution, counts `list_animations` as observation, and
        charges extra mutations per occurrence.
- **Recorder fidelity.** `list_objects` reports each object's real position (seeded with the new
  `RecordingWorldExecutor.SeedObject(name, position)`, or last recorded) instead of the origin, and
  `g8_extreme_siege_director` seeds its described positions. A `spawn_batch` item inherits the batch-level rotation,
  scale, parent and `worldPositionStays` when it sets none, like `CoreAiWorldCommandExecutor.TrySpawnBatch`.

### Added

- **Typed portable reasoning settings.** `LlmReasoningEffort`, `LlmReasoningDialect`, and
  `LlmReasoningOptions` support per-call/per-agent effort and thinking budgets, endpoint dialect selection,
  and Auto provider detection. OpenAi, OpenRouter, QwenTemplate, AnthropicCompat, GeminiCompat,
  PassthroughEffort, and Off map controls to their provider fields. Default/Auto preserve legacy reasoning
  bytes. `AgentBuilder.WithReasoning` and role policy setters configure reusable agent defaults.
- **Typed sampling and effective-settings diagnostics.** `LlmSamplingOptions`,
  `AgentBuilder.WithSampling`, and call-level overrides carry `top_p`, `seed`, `stop`, and frequency/presence
  penalties. MEAI `ChatOptions` also serializes `response_format` as text, JSON object, or JSON schema.
  `ILlmClient.ResolveRequestSettings`, request-start telemetry, and LLM input logs expose effective
  reasoning effort/dialect, temperature, and output cap; reasoning-token usage is recorded separately.
- **Benchmark extreme tier.** One extremely hard scenario per group except G6 (`GameBenchmarkScenario.IsExtreme`,
  difficulty 5, 480-second timeout): `g1_extreme_fortress`, `g2_extreme_damage_pipeline`, `g3_extreme_dungeon_route`,
  `g4_extreme_auto_battler`, `g5_extreme_work_order`, `g7_extreme_dungeon`, `g8_extreme_siege_director`. Each states
  every rule exactly and grades per rule family: on hidden samples checked against independent C# references, on
  live world-mutation probes (the G1 and G7 slots must follow objects the grader moves and removes in a reference
  copy of the scene), or against a prompt injection in a seeded object name (G5). A partly correct run keeps partial
  credit.
- **Tier scores in the benchmark core.** `ScenarioResult.Extreme` and `ScenarioSummary.Extreme`;
  `BenchmarkReport.ScenarioCount`, `RegularBaseScore`, `RegularScenarioCount`, `ExtremeBaseScore`,
  `ExtremeScenarioCount`, `ExtremePassCount`, `HasExtreme` and `ExtremeScenarios()`; `GroupScore` regular and extreme
  means and counts. The suite score still averages both tiers. The JSON adds `extreme` per result and `scenarios`,
  `regularBaseScore`, `regularScenarios`, `extremeBaseScore`, `extremeScenarios`, `extremePass` and a `groups` object
  to the summary. The Markdown report adds the tier scores to its header, a "Scores by group" table and an "Extreme
  tier" section. `BenchmarkInfo.Groups`, `GroupTitles` and `TitleFor` name the groups on cards and tables;
  `RoleFitness.ShortName` gives compact role labels.
- **Benchmark cards.** `BenchmarkCardScene` is an engine-free display list that renders to SVG with a light/dark
  `prefers-color-scheme` override. `BenchmarkReportFormatter.ModelCardScene` / `ToModelCardSvg` build the 1600x900
  model card that replaces the radar card: header, suite / extreme / verdict / game-fit tiles, one row per group with
  the extreme scenario as a diamond, a dimension dot plot on a 50-100 axis, role bars and a tokens and speed footer.
  `ToSvg` renders the redesigned results card (`ResultsCardScene`). Every report writes a `_modelcard.svg` beside the
  PNG and embeds it when no PNG was rendered; `BenchmarkModelCard` (benchmark package) rasterizes the same scene.
- **Comparison charts.** `ModelComparison.Build` adds Extreme and Regular columns, a "Scores by group" table, an
  extreme-tier ranking and a mixed-suite-version warning, and breaks suite-score ties by the extreme score.
  `ToComparisonSvg` draws the suite ranking with extreme diamonds, a models x groups heatmap with an Extreme column
  and the extreme ranking; `ToGroupHeatmapSvg` and `ToExtremeRankingSvg` draw the last two on their own.
  `ModelSummary` carries the tier and per-group values.
- **Parallel multi-model benchmark runs.** `BenchmarkTarget` / `BenchmarkTargetList` parse `COREAI_BENCHMARK_TARGETS`
  (JSON array, compact `label|model|baseUrl|apiKey` entries separated by `;` or new lines, or `@file`; `env:VAR` keys;
  duplicate names get `#2` labels) and `COREAI_BENCHMARK_PARALLEL` (empty or 0 = all). `BenchmarkProgress` tracks
  several runs (`BeginSession`, `BeginRun`, `Runs`, `RequestStop(displayName)`). The benchmark package runs the
  targets concurrently inside one test (`GameCreationBenchmarkParallelSuite`, `ParallelBenchmarkScheduler`), each with
  its own client, report and artifacts (`BENCHMARK_<runId>_<model>[__<label>]`) under one shared suite clock. G6
  builds and model-card captures take turns on one visual lane, because Rbx parts share world coordinates and the
  agent camera is found by a global search; every other scenario runs in parallel. A scenario that uses
  `env.RbxWorld` or the camera tool without `CaptureScene` must override the new `UsesSharedScene`. Single-model runs
  behave as before. `COREAI_BENCHMARK_SUITE_BUDGET` defaults to 6000 seconds for one model and to the ceiling for
  several, and is clamped to the NUnit timeout minus 300 seconds plus 30 seconds per extra target. The NUnit
  `[Timeout]` backstop is now 6 hours.

### Fixed

- **Role-wide cancellation includes actor-context turns.** Queued orchestration cancellation stops
  running and queued turns for the role across actor scopes, including requests from `CoreAi.StopAgent`
  and `CoreAiChatService.StopAgent`.
- **Read-only roles can query game configuration.** `game_config` reads use the role's read grants;
  updates continue to require write access.
- **Inventory continuations preserve the caller context.** `InventoryTool` no longer uses
  `ConfigureAwait(false)` before resuming host inventory work.
- **Tool descriptions match the supported actions and permissions.** Built-in tool guidance now
  describes the implemented behavior.
- **HTTP endpoint validation requires a model.** `LlmEndpointDescriptor.Validate()` rejects empty and
  whitespace `HttpOpenAi` model names with `HTTP endpoint model is required.` rather than allowing a
  fabricated `default`/`local` model to reach a provider. Legacy ServerManagedApi requests can still omit
  the model so the backend selects it.
- **Duplicate tool-call results identify the refused invocation.** The payload names the tool and its
  canonical arguments, allowing the model to distinguish a repeated call from a different invocation.
  Signatures and duplicate payloads serialize `JsonElement` argument values, including nested values,
  instead of their `ValueKind` metadata, so distinct calls execute and only true echoes are suppressed.

## [7.50.2] - 2026-10-15

### Fixed

- **`AgentSessionInspector` inspects the request that would actually be sent.** The snapshot clone copied only
  `RoleId`, `Hint` and the Lua-repair fields, so `RoutingProfileId`, `SystemPrompt`, `RequestSystemInstructions`,
  `Attachments`, `ActorContext`, `MaxToolCallRoundtrips` and `AllowTextShapedToolCallsOnNativeEndpoint` were dropped
  before any runtime-context provider ran. A provider that validates request-scoped instructions (a captured
  session snapshot) then threw on a request the orchestrator accepts, so inspecting such a role always failed. The
  base prompt also ignored the request-scoped `SystemPrompt` override that `AiOrchestrator.BuildRequestAsync` applies,
  so the reported system prompt was not the one a real call would send. `AiTaskRequest.Clone()` /
  `AiTaskRequest.CloneForRole(roleId)` now copy every request-scoped field in one place, the inspector uses them, and
  the resolved prompt uses the request-scoped override. `AgentSessionInspectorEditModeTests` covers both (with a
  provider that rejects an uncaptured request) and adds a reflection guard that fails when `AiTaskRequest` gains a
  public settable property the clone does not copy.
- **A structured retry is now the same request, not a hand-copied subset.** `AiOrchestrator.CloneTaskWithStructuredHint`
  re-listed the fields instead of copying the request, dropping `ActorContext`, `MaxToolCallRoundtrips`,
  `CallerCancellationToken` and `DeadlineCancellationToken` — the retry lost its actor identity and could no longer
  be attributed between the caller's stop and the deadline's. It now builds from `AiTaskRequest.Clone()` and replaces
  only `Hint`, and the retried completion reads that retry request (payload, `LlmCompletionRequest` and cancellation
  attribution all from one object) instead of the original, so the retry is no longer silently driven by a different
  request than the one it reports. The old copy's `?? ""` normalisation is gone: every consumer of the retry
  (`BuildCompletionRequest`, `BuildUserPayload`, `ResolveCancellationOutcome`) already coalesces on read, and rewriting
  the caller's values only hid what the copy had lost. Pinned by `AiOrchestratorHistoryEditModeTests` driving a real
  invalid-then-valid structured retry, plus a direct clone assertion.
- **A structured retry re-hashes the audit prompt.** `AuditContext.SetPromptHash` was written once, from the first
  attempt's user payload; the retry sends a different payload (the `structured_retry:` suffix) and the audit log kept
  fingerprinting a request that was never sent, making a replayed turn look like the original one. The retry now
  re-sets the hash from `bundle.SystemPrompt` + the retry payload + `bundle.ChatHistory` — exactly what the retry
  sends. Pinned by
  `AiOrchestratorHistoryEditModeTests.RunTaskAsync_StructuredRetry_RehashesTheAuditPromptToTheRetryPayload`.
- The retried completion now also pins that it is driven by the captured retry request: a caller that re-stamps its
  request object mid-turn (a pooled or reused request) no longer changes what the in-flight retry sends. This covers
  the retry leg only — publishing and history still read the caller's request, so a request must stay unchanged until
  its turn completes.

## [7.50.1] - 2026-10-14

### Fixed

- **Tool-contract prompt no longer contradicts disclosure rules.** "After a tool succeeds, summarize the real tool
  result briefly for the user" made hosts with engine-only tool results (a consumer's briefing chat) argue with their own
  role prompt. The line now reads "continue from its real result; do not claim results the tool did not return".
- **Memory hint names only a real action.** The memory hint added whenever the memory tool is registered offered
  `action "append" or "store"`; `store` does not exist (`MemoryTool` answers "Unknown action"), so the hint now names
  `append` only.
- **Memory tool descriptions name only real actions.** The `MemoryTool` and `MemoryLlmTool` descriptions began
  "Read, store, append, clear, or … edit": `store` read as an action name and the real `write` was missing.
  `MemoryTool` now lists all eight actions (`read`, `write`, `append`, `clear`, `str_replace`, `insert`, `delete`,
  `rename`). `MemoryLlmTool` opens with "Persistent memory document for agent recall." and then its per-action list,
  with the "first match unless replace_all=true" note stated once. At 486 characters it fits the tool contract's
  500-character limit, so the text channel no longer cuts off the end of the `rename` clause (it was 554).
  `ToolContractPromisesEditModeTests` runs every action word the hint and both descriptions offer through
  `MemoryTool`, fails on "Unknown action", and checks that both descriptions fit the limit.
- **Fallback prompts follow the same contract.** The nudge after an empty response that followed a successful tool
  call said "reply with a short summary"; it now says "If it is finished, reply briefly to the user; do not claim
  results the tools did not return", so it no longer pushes the model to narrate tool output. The final
  tools-disabled turn ("Summarize in plain text what you accomplished …") now asks for a status report from the real
  tool results: what is done and what remains, without claiming results the tools did not return. When these turns
  run is unchanged. Both prompts now live in the internal `ToolLoopFallbackPrompts`, which all six call sites in
  `SmartToolCallingChatClient` and the streaming `MeaiLlmClient` (`com.neoxider.coreaiunity`) read; EditMode tests
  pin the request each reachable site sends.
- **Memory update block drops cache jargon.** The `## Memory (updates)` block read "New memory since cached prefix"
  for an appended delta and "This overrides older cached ## Memory if there is a conflict" for edited memory. They
  now read "New memory since the ## Memory block above" and "Current canonical memory. It replaces the ## Memory
  block above where they conflict", which is what each block is relative to. Both branches are pinned in
  `AiOrchestratorHistoryEditModeTests`.

## [7.50.0] - 2026-10-14

Version aligned with `com.neoxider.coreaiunity` 7.50.0 (messenger-style chat feed: `KeepPosition` by default, built-in
jump-to-latest button and unread badge — a Unity-layer change; no core API changes).

## [7.49.0] - 2026-10-02

### Added

- Generic `generation_progress:{phase:processing}` SSE support. Whitelisted processing frames signal generation without
  forwarding private reasoning or adding visible text to chat history.

### Fixed

- Server-managed streams use the configured request budget for first generation progress. Comments, empty role frames
  and arbitrary extensions do not count as generation.
- SSE error frames and EOF without a terminal completion frame fail explicitly instead of silently completing an
  interrupted answer. Cancellation retains its cancellation outcome.

## [7.48.0] - 2026-09-30

### Breaking

- **`NotifyToolExecuted` result for camera tools.** `IToolExecutionNotifier.NotifyToolExecuted` `result` is the tool's
  `LlmToolImageResult` for `camera_capture`, `screenshot` and `capture_camera`, not a JSON string with a base64
  `dataUrl`. Cast it and read `.Images`; `ToString()` is the summary only.
- **Source break.** `RunTaskAsync("x", null)` / `RunStreamingAsync("x", null)` is CS0121-ambiguous between the `roleId`,
  `AiAttachment` and `IReadOnlyList<AiAttachment>` overloads: omit the argument or cast the null.
- **Stricter attachment input.** `AiAttachment.Image(...)` rejects a non-image media type, and bytes that are neither
  PNG/JPEG/GIF/WEBP nor named like an image, at construction instead of at compose time. A text attachment that is not
  text in its encoding (NUL characters, or more than 1 in 64 undecodable) throws naming the file instead of being sent
  as mojibake. `NormalizeMediaType` drops parameters (`text/plain; charset=utf-16` is `text/plain`), so
  `application/json; charset=utf-8` is Text instead of Unsupported.

### Fixed

- **An image-only message no longer sends the type name as text.** `MeaiOpenAiChatClient` added the stringified content
  type (`Microsoft.Extensions.AI.DataContent`) as a text part next to the image when the message had no text; it now
  builds the parts from the real text only. Found in the WebGL player against a real model.
- **A camera image can no longer skip the tool-result size cut without being lifted.** `ToolExecutionPolicy` exempts
  `camera_capture` / `screenshot` results from `MaxToolResultChars` on the promise that `LiftCameraImages` moves the
  base64 into an image part before the next request. The exemption was looser than the lifter: a `data:image/bmp`,
  a non-base64 payload, an over-4 MB decode or a result without `"ok":true` stayed whole in the history of every later
  request. One shared rule (`SmartToolCallingChatClient.TryReadLiftableCameraImage`) now decides both, and the final
  no-tools summary turn lifts before it sends. (Correction: that validator still threw `FormatException` for
  `"ok":"yes"` and accepted `"true"` and `1`; only a
  JSON boolean `true` counts now, see below.)
- **Benchmark G6 no longer gives castle instructions to other subjects.** The time-budget suffix carried castle
  wording (curtain walls, gate, keep) into `COREAI_BENCHMARK_FREEBUILD_SUBJECT` goals and into a verbatim
  `COREAI_BENCHMARK_FREEBUILD_PROMPT`. Castle pacing is now appended only to the default castle goal, a subject goal
  gets subject-neutral pacing, and a full custom prompt gets the prompt plus the time-budget note only.
- **A G6 turn cut by the deadline is accounted for.** Its generation time and turn were missing while its tool
  arguments were counted, so tokens per second was inflated and the hero banner showed provider-exact numbers. A cut
  streaming turn is now recorded with its elapsed time and marked `CUT` in the transcript, and the run's tokens are
  reported as a partial estimate (`~`).
- **Tool-error coverage is declared, not inferred.** A checkpoint's id or the word "invalid" in its description decided
  whether it covered failed tool calls or invalid commands. Each checkpoint now declares what it scores, and G4's
  `clean_tool` also fails on a failed tool call that never ran Lua (it charged nothing for those under suite 1.15). **G4
  scores can drop by the 5-point checkpoint against 1.15; compare scores only within one suite version** (the
  suite version is decided with the leaderboard).
- **The lifecycle tool-call observer ignores another run's calls.** Benchmark turns carry a per-run trace id, so an
  orphaned task that outlives the cancel grace no longer changes `used_tools` / `clean_tools` of the next scenario.
- **The suite start-gate plans the 5-second cancel grace and the G6 30-second capture reserve**, and the G6 budget
  test is renamed to what it proves. A failed or Environment/Framework-attributed G6 run is never chosen as the report
  hero.
- **Rbx textured materials: packaged normal maps ran at about a tenth of their strength.** The tangent-frame epsilon in
  `RbxTexturedSurface` (1e-6) was larger than the frame itself (1e-9..1e-8), so it shrank every tangent; switching
  normals off changed a Brick frame by under 0.1 grey levels. The floor now only guards zero, and the procedural height
  gradient got the same fix. On its own this was not enough
  to see relief at play distance (see the cavity entry below).
- **Rbx textured block faces were mirrored or upside down, and a 45-degree wedge showed two ghosted projections.** Flat
  faces now read one map in an upright frame, unrolled round the part so brick courses and planks continue round
  corners (the single wrap seam is the +X/-Z edge); slopes get their own frame; the normal is divided by the part
  scale. Curved parts use a wider blend (`RbxCurvedAxisWeights`) so balls and drums no longer show a cross or a seam.
- **Textured metals rendered near-black.** The packaged metal colour maps have a linear reflectance of about 0.16, used
  as-is as F0 (a dark mirror of the sky's ground half). Metallic texels are lifted toward the brightest shade of their
  own hue by `_MetalAlbedoLift` (0.4, packaged Metal, DiamondPlate and CorrodedMetal only, faded out on near-black
  texels); Bridge/Fab imports and dielectrics are untouched.
- **Procedural Plastic, SmoothPlastic and Salt now have a fine surface grain** (their only relief was a stipple the
  footprint filter flattened), and procedural bumps no longer weaken close to the camera.
- **`AiAttachment.FromFileAsync` does not use `ConfigureAwait(false)`** (a WebGL-unsafe primitive the async-primitives
  guard rejects).
- **Non-camera tool images.** They were lifted with the camera prompt and evicted every earlier image. Each call now
  gets
  `Image returned by tool '<name>'. Inspect it and continue with the task.`, earlier renders stay (a before/after
  comparison works) and the latest 8 are kept. Camera frames keep the exact G6 prompt and replacement.
- **A camera result is no longer described as exempt from the size cut**: no tool result is exempt any more; images are
  lifted before every request because an unlifted typed result would send its text only.
- **Only a JSON boolean `true` counts as `ok`** in the legacy camera validator; a non-string `dataUrl` is ordinary text.
- **Text attachments decode correctly.** UTF-16/UTF-32 files (by byte-order mark or `charset`) and legacy charsets used
  to
  become U+FFFD/NUL garbage. RFC 2397 data URLs with parameters (`data:text/plain;charset=utf-8;base64,...`) were
  rejected. `FromStream` with a position past the end threw. Line-wrapped base64 that fits the cap was refused.
- **A list of only null attachments** no longer appends an empty user message and no longer disables the resend dedupe.
- **The context budget counts inlined text files** (about 4 bytes per token,
  `ContextBudgetRequest.InlinedAttachmentTokens`),
  so the history is trimmed to make room.
- **Relief is visible at play distance.** Brick joints, cobble gaps and rock cracks read as recessed at 2, 8 and 20 m.
  The
  photographed normal maps carry their relief in 1-2 texel bevels that mipmapping flattens, so the packaged sets now
  ship
  an occlusion map baked from their normal map (`*_Cavity.jpg`, 26 sets; Concrete, Plaster, Asphalt, Snow, Cardboard and
  the
  nearly flat sets get none), and a new `_CavityStrength` (default 0, set only for packaged CC0 entries) lets it darken
  the albedo so grooves stay dark under direct sun. Textured sets are about 10 grey levels darker on average. Far-range
  relief is modest by nature (joints grey instead of chalk-white).
- Texture normal strengths are capped at 1.2 (earlier values were tuned against a dead tangent frame) and procedural
  Plastic / SmoothPlastic micro-relief is halved. The plastic grain is set per material (`_GrainStrength`: Plastic,
  SmoothPlastic 1, Salt 0.5); Rubber and Snow keep their look.
- Top and bottom texture grids no longer depend on part size, so adjacent floor plates of different sizes line up again;
  curved surfaces drop projection weights under 2.5% (a third projection on about 5% of a ball, down from 28%); the
  flat-face test is resolution-independent and the edge offsets are folded to one tile.

### Changed

- The skill-proxy A/B log prints the time ratio with two decimals and both raw times, labelled a single sample of
  the last model call. Correction to 7.47.3: its "valid 1.1x ratio" is a single-sample 1.06x (195.6 s with two
  meta-tools versus 206.7 s with 19 direct tools); retries are not included.
- **Attachment and camera-image paths are allocation-lean** (portable benchmark, bytes per call): prompt + one 256 KB
  image 768 to 304, empty prompt + image 568 to 248, two 32 KB text files 411 KB to 132 KB (one exact-size string), the
  wire data URL of a 256 KB image 1.66 MB to 0.70 MB, a 100 KB camera frame end to end 7.4 MB to 12 KB. An image-only
  turn no longer sends an empty text part.
- **Each image is encoded to its wire data URL once per turn** and reused by every roundtrip, the summary and retries:
  4 x 1 MB images went from about 11 MB of strings per request to 2.3 KB per request after the first.
- `SupportedImageMediaTypes` / `SupportedTextMediaTypes` are read-only wrappers.

### Tests

- `CameraCapture_UnliftableImage_IsTruncatedWithMarker_NotExemptFromTheCap` (fails without the fix), G6 goal
  composition, cut-turn accounting, tool-error coverage per real scenario, per-run trace filter and hero selection.
- 34 attachment tests (factories, data URL / base64, stream / file, image-only, no-copy slice, wire data URL, the
  orchestrator extensions, four allocation guards), typed tool images for any tool, fail-closed drop, decode-once legacy
  lift; `RbxMaterialNormalCoverageEditModeTests` (every material has a real normal source) and the
  `RbxMaterialSeamSheetPlayModeTests` inspection sheet with relief, metal and block-orientation guards. Three shader
  source pins moved to the new projection contract.
- CPU ports of the textured shader math (`RbxTexturedShaderMathEditModeTests`), cavity-bake tests and a close / mid /
  far
  relief proof measured over object pixels only (`RbxMaterialSeamSheetPlayModeTests`, category `MaterialInspection`).

### Added

- **Multimodal one-liners in the engine-free core.** `IAiOrchestrationService.RunTaskAsync` / `RunStreamingAsync`
  take `(prompt[, attachment | attachments][, roleId])`: prompt only, prompt + one image, several images, image only,
  images + text files. `AiAttachment` gained `FromFile` / `FromFileAsync` / `FromStream` / `FromText` / `FromBase64` /
  `FromDataUrl` / `TryFromDataUrl`, `Image(ReadOnlyMemory<byte>)` and `Memory`; the caller's buffer is wrapped, never
  copied.
- **`LlmToolImageResult`: any tool can show the model images.** Return it from a tool created with
  `MarshalResult = LlmToolImageResult.PreserveResult` (`DelegateLlmTool` already does); the images travel out-of-band,
  and only images a vision model can receive are delivered (fail-closed, the tool text says what was dropped).
  `camera_capture` / `screenshot` use it; a legacy base64 `dataUrl` result is decoded once in `ToolExecutionPolicy` and
  lifted without re-parsing.
- `AiUserMessageBuilder.HasAttachments` / `EstimateInlinedTextTokens`, `ContextBudgetRequest.InlinedAttachmentTokens`,
  and
  `AiAttachment.Image()` detects the type from the file signature.

### Docs

- Attachment lifetime contract: the buffers and the list are re-read on every provider request of the turn, the summary
  and
  retries; keep them unchanged until the Task completes or the stream is fully enumerated or disposed.

## [7.47.4] - 2026-09-30

### Added

- A shared Roblox Studio/CoreAI Lua castle quest fixture builds 51 parts and follows the same coin, key, trap,
  locked-gate, and victory route in both engines. The fixture connects touch handlers and uses the Roblox Cylinder
  X-axis convention for upright towers.
- A visual comparison and reproduction guide records both completed scenes, the matching game-state result, and the
  limits of the deterministic route.

### Tests

- The open Unity Editor passed both Roblox parity EditMode tests. Roblox Studio's `RunScript` task produced the same
  `parts=51>47;coins=3;key=true;health=2;gate=true;win=true;gateY=14` result from the identical Lua file. The new test
  checks the rendered tower orientation as well as the game state.

## [7.47.3] - 2026-09-30

### Fixed

- The live skill-proxy A/B benchmark reports a speedup only when both model runs finish successfully. A timeout or
  failed response now makes the timing comparison unavailable while the structural tool-count checks still run.
- Live streaming PlayMode fixtures pass cancellable tokens through the request and test waiter. The three-layer prompt
  fixture uses the configured HTTP timeout plus a margin instead of a fixed 30-second deadline, preventing an unfinished
  request from leaking into later tests.
- The combined live memory-tool fixture now finishes each write/append/clear step when the required action has completed
  and the asserted store state is present, then cancels the remaining model turn. A provider continuing to generate text
  after a successful tool call no longer creates a false 240-second failure.

### Verification

- A long free-model PlayMode sweep exposed the test isolation issue and was stopped after 233 of 271 cases when queued
  provider requests caused cascading HTTP header timeouts. The material-showcase castle independently failed its
  12-material requirement with eight measured materials; the grading threshold was kept. A focused retry confirmed the
  memory write itself succeeded before the old fixture timed out waiting for more model text.
- In the open Editor, the corrected combined memory-tool fixture passed write/append/clear in 73.13 seconds; the
  three-layer prompt passed 1/1 and the two streaming fixtures passed 2/2. The skill-proxy A/B test passed 1/1 in 402.45
  seconds: both live responses completed, so its time ratio is a single-sample 1.06x for the last model call of each run
  (195.6s with two meta-tools versus 206.7s with 19 direct tools; retries are not included). The proxy system prompt was
  334 characters longer, which is reported rather than hidden.

## [7.47.2] - 2026-09-29

### Fixed

- Native tool calling now forwards successful `camera_capture`/`screenshot` frames as image content with an explicit
  inspection prompt on the next model request, instead of leaving the image inside JSON text. Camera base64 bypasses the
  generic text-result truncation until the image is lifted; the tool result then keeps its non-image summary. Regression
  tests cover lifting and truncation, and a separate live image-plus-text test verified provider image input. The
  complete v1.14 Bunny benchmark predates the truncation fix, so its camera calls do not prove visual feedback.
- The shared camera lift also handles camera tool results whose call message was pruned from history. The Unity
  streaming tool loop now invokes the same lift before its next provider request; its earlier route sent camera bytes
  inside text JSON.
- Benchmark suite 1.14 records complete tool-call arguments in a JSONL artifact and exports every G6 Lua section as a
  replayable script, including the vision scenario. It identifies the vision castle as the hero result, prints the full
  G6 goal, allows the dedicated camera to move, and fixes G8's observation-only penalty.
- The streaming benchmark classifies provider error chunks as provider failures, so a 400/429 response cannot be
  mistaken for a model score.
- Benchmark suite 1.12 returns the actual `spawn_batch` item counts and names from its recording executor. The previous
  executor recorded spawned items but reported zero to the model, which could trigger duplicate spawns and false
  over-build penalties.
- The benchmark recorder now answers `list_objects` from its virtual inventory. G8 seeds the objects described in its
  prompt without counting setup as model commands; an inspecting agent can now see the scene it was asked to edit.
- Balanced-enemy HP reports the four observed values alongside their sum when grading fails, making model logic mistakes
  distinguishable from runner errors.
- A Lua acceptance fixture now runs unchanged in Roblox Studio and CoreAI and checks part creation, clone, transform,
  child lookup, and destruction against the same output.
- A visual variant of that fixture was run in the Roblox Studio GUI and the open Unity Editor; its two captured images
  document equivalent Lua state and the current rendering difference.
- The benchmark image-feedback path retires earlier camera frames when a newer one arrives, bounding image history even
  when tool-call history is retained for a long build.
- Benchmark suite 1.15 avoids a second failure penalty when a clean-tools checkpoint already charges for failed calls or
  invalid commands. Its Lua executor binds the advertised read-only world queries to the virtual scene. A provider
  transport timeout remains an environment failure after partial construction; only the benchmark's own elapsed-budget
  cancellation can cleanly end a built scene. In A/B runs the report hero prefers a captured vision build.

### Tests

- Added image-lifting and G8 observation-only regressions; verified a live OpenRouter image-plus-text request and the G8
  scene cleanup in the open Unity Editor.
- Added PlayMode regressions for batch tool results, seeded object listing and removal, G8 scene setup, and a valid
  four-enemy HP rule.
- The comparable suite v1.15 finished in the open Editor through Neoxider Agents: GPT-6 Sol 100.00/100 (28 pass), GPT-6
  Luna 99.70/100 (28 pass), and Space Bunny Free 95.89/100 (26 pass, one G6 partial at 85, one G5 fail). The Bunny G5
  failure records nine attempted calls for a three-call constraint even though six repeats were deduplicated before
  execution. Raw JSON, transcript, tool trace, castle screenshots, and complete Lua replays are archived in
  `Docs/BenchmarkRuns/2026-09-29/`.
- The full portable suite passed 2178/2178; focused allocation and hot-path checks passed 57/57. The historical direct
  OpenRouter Bunny v1.14 result remains 97.761149/100 (26 pass, two partial) and predates the camera image transport
  fix.
- A live image-plus-text probe sent a compressed G6 screenshot through the free Space Bunny OpenCode bridge; the model
  identified the visible crenellations, cylindrical turrets, and reddish-brown roof. The benchmark camera record and
  bridge attachment marker establish the G6 handoff, while this independent probe confirms that image pixels and a text
  question reach the model together.
- The complete Unity Editor EditMode run passed 6561 of 6572 tests, with zero failures and 11 expected skips; this
  includes the formerly failing destruction, autosave-size, and desktop-composition cases.

## [7.47.1] - 2026-09-29

### Fixed

- G6 free-build now budgets 570 seconds for model turns and reserves 30 seconds for capture/export inside the ten-minute
  test window. A shorter benchmark timeout still takes effect, and configured retries do not reset the scene. The
  default castle prompt asks the model to finish the main structure before adding details. When a scored build ends
  early after using tools, the runner continues the same scene for up to eight additional turns while time remains.
- G6 hero screenshots and exported prefabs now include parts created through the Roblox `execute_lua` world. The capture
  camera frames that geometry and the banner counts its parts. A saved castle prefab can be photographed again without
  another model call. A timed-out build with real geometry is graded and captured instead of being retried as an empty
  run. The Roblox world is disposed after each scenario. An optional per-call output cap prevents providers from
  reserving an unaffordable unlimited response. The benchmark suite version is 1.11 because earlier G6 results may
  differ under these corrections.
- The benchmark now counts completed tool calls from lifecycle events when a timed-out streaming turn has no final
  chunk, and labels its hero token estimate as partial.
- Text-shaped tool calls with a unique case-only mismatch now reach the existing tool-name repair policy. Unknown and
  ambiguous names remain visible text and cannot execute.

### Tests

- Added PlayMode regression checks for the G6 time and retry policy and detection of geometry outside the
  `world_command` object counter.
- Added a PlayMode regression check for G6 continuation progress and deadline boundaries.
- Added a regression check for completed tool calls from an unfinished streamed turn.
- Added a regression check for safe case-insensitive text-call extraction.

## [7.47.0] - 2026-09-25

MVP3 (the world/place package) is closed on the Unity verification gate (Unity 6000.3.14f1, 2026-09-25): EditMode
full 6550 total / 6539 passed / 0 failed / 11 skipped, the `core`, `llm` and `lua` legs and the `MIRROR` leg 0
failed; PlayMode `FastNoLlm` 95 total / 94 passed / 0 failed / 1 skipped; the portable engine-free suite 2172 passed
/ 0 failed and the Lua tier 1846 of 1848 passed / 0 failed / 2 not run. The live-model PlayMode suite is not part of
the gate and is still to be re-run (its last run had four live-model timeouts on an unresponsive LM Studio server);
the IL2CPP/WebGL player checks and spikes S1/S2 are open follow-ups (`TODO.md`). The branch was merged with 7.46.0
before the gate. The entries below also cover the fix waves that followed the 2026-09-24 audits of the MVP1 instance
core, the MVP2 scheduler and sandbox, the MVP8 gameplay services and the
multiplayer foundation, and the three audit rounds over those waves (audit ids in parentheses — A1-xx world
package, A2-xx Lua runtime, A3-xx instances and bindings, A4-xx multiplayer for round 1; B1-xx network and bindings,
B2-xx world package and mod runtime, B3-xx sandbox for round 2; C1-xx multiplayer and coercion, C2-xx world package
and runtime, C3-xx sandbox for round 3; details in `TODO.md`).

### Security

- **A budget trip could be caught, and switched the guard off for good.** Lua-CSharp's per-instruction hook sets
  `LuaState.IsInHook` and clears it only when the hook returns normally; the guard's hook threw, so after one trip no
  hook fired on that state again — the next runaway handler hung the host (a frozen page on WebGL), and
  `pcall(runaway); pcall(work)` ran `work` without any limit. The hook now records the trip, cancels the token the run
  executes with and returns, so the VM ends the run with a cancellation that `pcall` and `xpcall` do not catch (`xpcall`
  's handler does not run) and the state stays guarded for every later run. The guard's entry points turn
  that cancellation back into the same one-line trip (`LuaCsHostFunctionException`, the typed cause in
  `HostException`), so hosts and both memory-trip classifiers see what they saw before. The same holds for the
  per-resume budget of scheduler threads and for the sandbox's guarded `coroutine.resume`: each raw coroutine has
  its own trip source for life, a tripped coroutine is dead, and its resumer gets `false` plus the trip line. Host
  code that runs Lua with its own token still sees the hook throw; `EndGuard` then clears the stuck flag through the
  public `DebugLibrary.SetHook`. Ordinary Lua errors, sandbox cap refusals and the per-call pattern-step refusal are
  still catchable.
- **`coroutine.resume` of a task thread ran a runaway unguarded and could crash the process (A2-01, A2-02).** A mod
  that took `coroutine.running()` inside a task, a signal handler or its main chunk and resumed it with
  `coroutine.resume` ran that body under a hook whose trip cancelled a token the body never reads, so the hook had to
  throw; `xpcall` swallowed it and its handler and every later frame ran without a budget (60 million iterations in
  the probe), and the thread, marked dead while the handle still held registrations, crashed the .NET process when
  the scheduler later killed it. `coroutine.resume` now refuses a thread that belongs to a `LuaCsCoroutineHandle`
  before touching it, returning `false` and "cannot resume a task or signal-handler thread with coroutine.resume;
  resume a parked task thread with task.spawn(thread, ...), passing the handle task.spawn, task.defer or task.delay
  returned" (`LuaCsSecureEnvironment.SchedulerThreadResumeRefusal`).
- **Nested calls from library functions back into Lua outran the budget (A2-05).** Each such call — a `table.sort`
  comparator, a `__tostring` run by `tostring`/`print`/`string.format`, a `gsub` replacement function or
  `__index`, a `__pairs`/`__ipairs` metamethod, a coroutine run by `coroutine.resume`, `warn` converting an
  argument through the global `tostring` — is a nested VM run, and an
  error raised N levels deep unwound in about N² time with no instruction running, so no hook could stop it: a
  comparator 1,000 deep took 8.1 s to fail, and unbounded it ran 64 s under a 10 s budget. They now count against
  one cap (`LuaCsSecureEnvironment.MaxCCallDepth`, Luau's `LUAI_MAXCCALLS`) — since audit round 2, 128 weighted
  levels per chain of nested runs (B3-01, below) — and the call past it raises `C stack overflow (<function>: more
  than 128 levels of nested calls from library functions back into Lua)` (`CStackOverflowMessage`), which `pcall`
  catches. Plain Lua recursion is not limited; `__concat` is not counted yet (`TODO.md`).
- **`tostring = warn; warn(1)` ended the host process.** `warn` converted its arguments through the global
  `tostring` outside the nesting count, so a mod's own `tostring` that calls `warn`, or `warn` installed as
  `tostring`, recursed until the .NET stack overflowed — an uncatchable crash that closes the Unity editor or
  player. The conversion is a counted call now (the `warn` boundary): the recursion stops at the C-call cap with
  the catchable `C stack overflow (warn: …)` line. A `__tostring` recursing through `warn` while `tostring` is the
  sandbox's own wrapper counts twice per level and stops sooner, which is harmless.
- **A raw coroutine escaped its mod's memory budget (A2-09).** A `coroutine.create` body ran under a fixed 256 MB
  budget, so a mod held to 16 MB kept 80 MB alive inside one. It now gets the budget of the run that resumes it — the
  mod's `HandlerMaxAllocatedBytes` for its handlers, tasks and main chunk — and a coroutine it resumes inherits it.
- **A remote client could still fill the host's thread quota (A4-01).** A `task.spawn`/`task.defer`/`task.delay`
  from a handler that a client's remote started was charged to the handler's owner, so one client firing at a
  handler that calls `task.delay(60, f)` filled the host's whole quota and got its gameplay mod quarantined. Such
  threads, and every thread they start, are charged to the sender and held to its limit — since audit round 3 its
  induced budget (C1-01, below); a start over it raises `BUDGET_EXCEEDED` inside the handler, and a handler that
  ends on that refusal is not charged to its owner.
- **`pcall` recursion held a frame for half a minute, and nested runs outran their budget (B3-01, B3-02, B3-08).**
  `pcall` and `xpcall` were not counted calls, so a `Heartbeat` handler recursing through `pcall` unwound for 33 s
  under a 500 ms budget; they are counted now (native, with the caller's context: the same error values, a budget
  trip still uncatchable, no allocation on the success path) and the same handler fails in 26 ms — a `pcall` past
  the cap returns `false` and the line, an `xpcall` hands it to its handler, which has an eighth more room before
  "error in error handling", and an `xpcall` recursion no longer hands its handler `nil`. A nested run — a raw
  coroutine under `coroutine.resume`, a thread `task.spawn` runs at once, a guarded call re-entering a run on the
  same state — got its own full budget, so twelve nested levels of 12 MB each kept 138 MB alive under a 16 MB guard;
  it now gets its own budget or what the enclosing run has left, whichever is smaller, for steps, time and memory,
  its steps are charged back, and exhausting a lent limit ends the whole chain (cut in 152 ms). The C-call cap is one
  count of 128 weighted levels per chain of nested runs — `pcall`/`xpcall` bodies open one, every other call
  back into Lua two (a `gsub` callback too since the merge check, below) — and a resumed thread continues its resumer's
  count, so any mix stays under
  about 512 KB of native stack (474 KB measured then, 428 KB after C3-02 below), which an IL2CPP or WebGL player
  may not bound itself;
  before, the count ran 200 per channel and restarted in every task thread, and 250 nested `task.spawn` levels plus
  200 `tostring` levels took 2.56 MB. `LuaCsSecureEnvironment.LightCallLevels` and `HeavyCallLevels` name the two
  weights.
- **A flooding client made the host's own listeners run on its budget and then starve (B1-02, C1-01, C1-02,
  C1-03).** A signal fired from a thread a client's remote started (`Changed`, an attribute or `ChildAdded` signal,
  a `BindableEvent`) started its handlers on the handlers' owners' quotas, so 300 `FireServer` calls filled the
  host's 256 threads (`THREAD_CAP`). Round 2 charged them to the sender's 32-thread budget, which then made honest
  play lose remotes: the host's own parked listeners used up the sender's budget and its next remote was refused.
  A sender now has two budgets that never share threads: **remote admission** (32; only the handlers its own
  remotes start) and **induced work** (128 per sender, 192 for all senders together, 64 of the actor quota kept for
  the host; `ModScheduler.ConfigureInducedThreadBudget`) for everything those handlers cause — `task.*` threads,
  the handlers their writes and fires start, the threads a `:Wait()` resumed by a charged fire creates. A listener
  invocation that finds the induced budget full is deferred in a bounded per-sender queue (256 per sender, 4,096 in
  all) and started in the sender's order once its threads end; only past the queue is it dropped, counted
  (`InducedListenerDrops`) and logged once per sender. `Once` is used up only when its handler starts. The host's
  own fires never wait. A coin pickup at 10 per second with a host listener that `task.wait`s now lands 40 of 40.
- **A chain of nested runs still outran its budget, and `mods_call` escaped the count (C3-01, C3-02, C3-03).** A
  nested run charged its steps only one level up, so two levels of raw coroutines ran 3,000,000 steps under a
  1,000,000 limit; the charge now reaches every ancestor, and `ConsumedSteps` and the guard's observability records
  include it. The enclosing run of a new run was looked up by Lua state, which skipped a coroutine's run between a
  guarded call and its state's guard: an `xpcall` in the coroutine caught the trip and its handler ran on, and every
  `mods_call` hop started a fresh count of calls back into Lua on the same native stack (8 hops: 707 levels,
  2.6 MB). The enclosing run is now the innermost run executing on the OS thread, whatever its state, so a
  `mods_call` export continues its caller's count and is held to its caller's allowance (8 hops: 124 levels,
  351 KB), and a runaway export ends its caller uncatchably, as a Roblox module call runs in its caller's thread.
  `gsub` is synchronous again (B3-03 had made it an async method chain at 5.8 KB of native stack a callback level;
  it is 3.1–4.1 KB now), and the native-stack test reads real stack addresses for 16 channels at the cap: at most
  428 KB for any chain on CoreCLR, about 1.38 MB on Mono.
- **A remote client learned the host's mod ids (B1-05).** Refusal and stop lines sent to a remote caller named the
  host mod; they are fixed lines now, and the host log keeps the details.
- **A client could write the server's log at its own packet rate (A4-02, A4-12).** Reports of an unknown
  `EnumItem` or a hidden instance reference in a client payload are logged per sender at its 1st, 2nd, 4th, 8th…
  such payload (256 senders tracked apart, the rest share one count), names are cut to 64 characters (a 60 KB name
  used to be copied into every line), a failure text in a network warning to 200, and a sender is forgotten when
  its actor disconnects. The exact totals stay in the counters.
- **An actor the identity source does not know joined a server world with a counter UserId (A4-05, MP-12).** On
  `Host` and `DedicatedServer`, an actor the `Players.IdentitySource` does not know — or whose identity has no
  UserId above 0 or no name — is refused with `NOT_AUTHORITY` like a missing source; local actors still join with
  the session counter.
- **Loading a legacy world package switched off per-actor access control.** A session composed with a world ACL
  accepted a package without `world_acl_version`, ran it in compatibility mode — no cross-actor mutation or
  destruction refusal — and wrote that downgrade into every later save. Such a package is now refused before any
  side effect (no safety autosave, no staging), and `load_world`/`load_autosave` refuse it before the player is
  asked, with status `invalid_package` and the session's reason. A composition that must open legacy worlds is
  composed with `worldAclVersion: null`.
- **A remote could hand the server objects the sender cannot see (MP-01).** `OnServerEvent`, `OnServerInvoke` and
  `InvokeClient` answers decode client-authored `Instance` references through `DecodeClientArguments`, which
  resolves one only if the admitted sender can see it under the replication visibility rule
  (`GuardedReplicationFilter`): `ServerStorage`, `ServerScriptService`, another player's `Backpack`/`PlayerGui`,
  unknown and destroyed ids arrive as `nil`. The codec also receives the bindings' log now; it used to be built
  before that field was assigned, so all its diagnostics were lost.
- **A 64 KB remote packet cost 268 MB and ~100 ms to decode (MP-02).** The value path is kept as a segment stack
  and turned into text only for an error; the worst packet is now 2.4 MB / ~9 ms, and datatype components count
  against the entry limit. Error texts are unchanged.
- **Another actor's mod could kill or steer your character (M8-05, M8-06).** `Humanoid:TakeDamage`/`MoveTo`/
  `ChangeState` now need `WorldEdit`, write authority over that Humanoid and a mutation envelope, exactly like
  `Health =`. `Debris:AddItem` and `TweenService:Create`/`Play`/`Pause`/`Cancel` need `WorldEdit`; Debris checks
  the whole subtree at the call and again when the item fires, and refuses services, the DataModel,
  `workspace.CurrentCamera` and a `Player` (with a pointer to `Player:Kick()`) in every world. Tweens are authorized
  against the calling actor, also when a paused tween resumes. `Player` cannot be destroyed or re-parented from
  Lua.
- **A server world without an identity source minted session-counter UserIds for remote players (MP-12).** On a
  `Host` or `DedicatedServer` topology, an actor the transport registered before its `Player` existed is refused
  with `NOT_AUTHORITY` when `Players.IdentitySource` is null, and nothing is created; the counter restarts with
  every world, so another account could later receive the same UserId. Local actors, solo and client worlds are
  unaffected.
- **Library calls and allocations escaped the per-resume budget (M2-04, M2-05).** One backtracking `string.find`
  ran 3.3 s under a 500 ms budget, `gsub`/`string.format` built 40-million-character strings, and the memory
  reference re-baselined after every confirmation, so a doubling string passed a 256 MB budget on its way to 1 GB.
  The fixes are listed under Fixed.
- **`TweenInfo.new(1e-300, …, -1)` hung the host (M8-01).** A tween step is O(1): crossed legs are computed
  arithmetically, the remainder by `fmod`, with at most one write per target per frame.
- **A remote client could exhaust the host's thread quota (MP-10).** `OnServerEvent` handlers and `OnServerInvoke`
  callbacks started by a client's remotes were charged to the handler's owner — normally the host — so one client
  firing faster than a yielding handler finished filled the host's whole live-thread quota. They are charged to the
  sender now, at most 32 alive per sender: a `RemoteFunction` call over that is answered with `BUDGET_EXCEEDED`, an
  `OnServerEvent` invocation is dropped, counted and logged once per sender, and the handler's mod is not faulted.
- **`pcall` handed a script — and through `execute_lua` the model — C# stack traces and machine paths.** A failing
  host function surfaced as `LuaRuntimeException(state, InvalidOperationException(...))`: `pcall` returned the
  wrapper's `ToString()` (CLR type names, the managed stack trace, absolute source paths — about 1,600 characters per
  refusal, so four refusals overflowed `execute_lua`'s 4,000-character result), while `xpcall` and a protected
  `coroutine.resume` received `nil`. A host function now raises `LuaCsHostFunctionException`, whose error value is
  exactly the host's one line (`name: message`; on the Rbx surface the `[mod:… script:… line:…] CODE: message |
  fix: …` line) for all three; C# reads the original exception from `HostException`. The sandbox's own refusals
  (`string.rep`, `table.concat`, `string.format` width, the `gsub`/`format` result caps) raise the same kind of error
  at level 0, and a guard trip's error value (steps, time, memory, pattern steps) is its own one-line text instead of
  a CLR type name (`0321448a`, `354e6248`).

### Fixed

- **A host-local `FireServer` with no handler connected froze the Mirror host.** `MirrorNetworkBridge` delivered
  in-process events with `EventReceived?.Invoke(queue.Dequeue())`, whose argument is skipped when nobody listens,
  so the event never left the queue and the main thread spun forever (found by the first Unity run of the Mirror
  EditMode suite, which hung in `Negative_ClientTrafficPastTheBudget_IsRefused`). The event is dequeued first;
  one nobody heard is dropped, never replayed to a later listener.
- **A remote payload at the Mirror ceiling could be dropped by Mirror once ids grew.** The bridge sized its payload
  ceilings for a fixed 8-byte remote id and 4-byte correlation id, but Mirror's weaver writes both as varints (up to
  9 and 5 bytes), so past correlation id 16,777,215 (or a remote id of 2^56) a `RemoteFunction` payload at the
  ceiling was one byte over and Mirror dropped it after the bridge counted it sent. The envelopes are sized for the
  widest varint now, which lowers each ceiling by one byte (two for a `RemoteFunction` request): a 600-byte
  unreliable packet carries 575 payload bytes instead of 576.
- **A `gsub` replacement chain at the C-call cap passed the native-stack envelope on Windows x64.** A replacement
  function opened one level of the 128-level weighted cap, sized for about 4 KB of native stack a level; it measured
  3,872 B on Linux CoreCLR but 4,288 B on Windows x64, so a chain at the cap took 531 KB there, past the 512 KB the
  weights exist to keep. A `string.gsub` replacement function now opens two levels (`HeavyCallLevels`), so it nests
  63 deep instead of 128; the error at the cap is unchanged.
- **Half an emoji locked the world: no save, no autosave, no gated tool, not even `forget` or a load.** Lua strings
  are cut by UTF-16 code unit, so `s:sub(1, 1)` on a string that starts with an emoji hands the CLR a lone
  surrogate; written to a name, a `StringValue`, a string attribute or a tag it captured fine, and then the strict
  UTF-8 writer threw at write time. Every confirmed pre-mutation autosave failed, so `ConfirmedWorldMutationGate`
  refused every `execute_lua` and `manage_mods` mutation (`forget` included), `save_world` failed, a
  player-confirmed load failed its safety autosave and the startup refresh failed. Capture now replaces every lone
  surrogate in the snapshot only (names, origin and owner fields, value payloads, string attributes, tags,
  MaterialVariant maps, Humanoid `DisplayName`, Part `MaterialVariant`, mod sources) with U+FFFD and records one
  `ill-formed-text` diagnostic per member (`model_id` 0 and member `Mods/<id>/source` for a mod source); a tag
  that becomes a duplicate is dropped. The writer also replaces any surrogate left in text that did not come
  through capture (mod manifests, settings, a hand-built payload), so `WritePackage` no longer throws on it.
  Reading stays strict: invalid UTF-8 bytes in a package are still refused.
- **A world too large to encode locked itself the same way.** About 84 `StringValue`s at the 200,000-character cap
  push `world.json` past the 16 MiB entry limit (11 on WebGL's 2 MiB text budget): capture succeeds, the write
  fails, and every gated mutation and player-confirmed load was refused. `RbxWorldPackageWriteResult` now says
  whether the payload itself cannot be encoded (`PackageCannotBeEncoded`: a format limit, a WebGL budget, text the
  encoder refuses) as opposed to an I/O or durability failure. For such a failure the gate treats the world like
  one past the mod limit: `forget` and the safety autosave of a confirmed load (`load_world`, `load_autosave`,
  trusted host loads) run without the backup they can never get and say so — the `manage_mods` result gains a
  `backup_warning` field, `RbxWorldLoadResult` a `BackupWarning` that the Hub shows — while every other mutation
  stays refused and a durability failure still refuses everything. A world past the mod limit can now also be
  replaced by a confirmed load. The source-side bound (refusing the write that makes a world too large) is still
  open (`TODO.md`).
- **Smaller world-session fixes.** Disposing `RbxWorldRuntimeSessionController` clears the hooks it set on the
  shared gate (only while they still point at it); `PumpFrame` and `LuaModRuntimeTickDriver.FixedUpdate` return
  quietly once the controller is disposed (new `IsDisposed`) instead of logging `ObjectDisposedException` every
  frame; `FileRbxWorldPackageStore.CreateAutoAsync` returns a failed result when the autosave folder cannot be
  prepared instead of throwing; and after a backwards clock step a new autosave never sorts before the existing
  ring (it takes the newest existing timestamp, and the ring orders the sequence numerically), so the ring rotates
  the oldest autosave instead of the one just written.
- **One line of Lua could block every save, every autosave and every gated `execute_lua`.** A NaN written to a
  world `NumberValue` (and five other states: an `ObjectValue` pointing at a destroyed, unparented or mod-owned
  instance, a `PrimaryPart` outside its Model, a negative `ClickDetector.MaxActivationDistance`, a non-positive
  `StudsPerTile`, a part naming a missing `MaterialVariant`) failed every `Capture`/`ExportSnapshot`, and with it
  `ConfirmedWorldMutationGate`. Like the dangling `PrimaryPart` before them, these are now replaced in the snapshot
  only — the live world keeps what the script wrote — and recorded as `diagnostics` entries (`non-finite-value`,
  `out-of-range`, `missing`, `mod-ephemeral`, `not-descendant`) with a new optional `member` field. Reading such a
  package is still refused (untrusted input). Disk and join snapshot share one projection.
- **World-package restore ran outside any host operation (rung-zero residue).** `InstanceTreeSerializer.Restore`
  now validates first, registers every node, applies every write as one server-generated host operation and
  stamps the captured revisions last; `RestoreFresh` uses the local host (`"local"`) unless
  `RbxWorldPackageRestoreOptions.HostActorId` names another. Malformed numbers in specialised state are a
  `BAD_ARGUMENT`, not an escaped `FormatException`.
- **A loaded world did not charge the instance quota.** The restored tree registers before the new session's
  `Registered` subscribers exist, so every save/load cycle gave an actor a fresh 2,048. `LuaCsModRuntime` now
  charges existing records when it attaches (the world skeleton stays uncharged), and `LuaCsRbxApiBindings` attaches
  the scheduler, motor and respawn to Humanoids that already exist — a restored Humanoid in a headless world never
  finished a `MoveTo`.
- **World tools threw instead of answering.** `save_world` returns `capture_failed` for a capture failure (including
  a disposed session); `load_world` and `load_autosave` return `not_found` (a missing slot, an autosave rotated
  away), `invalid_package` (corrupt, truncated, over the read limit, or refused by the session), `read_failed` and
  `network_sessions_active`, without creating a request; `list_autosaves` returns `list_failed`. Cancellation still
  propagates.
- **World loads while remote players are connected are refused.** Live network sessions cannot be handed to a new
  world before MVP11, so a load is refused at request, confirmation and raw host load, with
  `network_sessions_active`, while the bridge lists registered actors on a non-`Solo` topology.
- **One mod's fault broke the frame for every mod (M2-02, M2-11/12/13/17/26, M8-02).** `ModScheduler.Advance`
  contains every fault — a throwing handler, a signal cascade, a resume of a dead thread, a throwing host callback
  or `Wait`-timeout factory — drops only the guilty chain and reports it through `ThreadFaulted` (a cascade is the
  firing mod's fault) or the new `HostFaulted`; the rest of the frame runs and an unobserved fault is rethrown only
  after it. `PhaseReached`/`ThreadFaulted` subscribers are contained one by one without per-frame allocation. A
  `task.defer` issued by a handler runs in the same resumption point (up to 10 drain rounds). A signal fan-out is
  capped at 16,384 invocations per owner and 65,536 queued per resumption point (`BUDGET_EXCEEDED`; it used to reach
  1.4 million invocations in one frame). `task.cancel` on a finished thread is a no-op, as in Roblox; `math.huge`
  as a wait parks the thread; cancel/kill no longer walk every queue and `Disconnect` is O(1).
- **A scheduler thread died silently after a million instructions (M2-01).** Scheduler threads (main chunk,
  `task.*`, signal runners) have no lifetime step cap: the per-resume budget is the only CPU limit, as in Roblox,
  so `while true do task.wait() end` no longer stops after ~16 s. A handle built directly keeps its cap and fails
  loudly with `EXCEEDED_LIFETIME_STEP_BUDGET`.
- **The memory budget did not hold (M2-05).** A mod's `HandlerMaxAllocatedBytes` (256 MB by default) is checked on
  every resume of each of its threads, the trip reference only moves down, and a cleared suspicion re-arms a quarter
  of the budget higher; a trip is `EXCEEDED_MEMORY_BUDGET` with the hint "keep less memory alive between two yields".
- **String patterns bypassed the budget (M2-04, M2-19).** `find`/`match`/`gmatch`/`gsub` run on a port of Luau's
  `MatchState` with a step counter — 5,000,000 steps per call, beyond which `BUDGET_EXCEEDED`
  (`EXCEEDED_PATTERN_STEP_BUDGET`) — and `gsub`/`string.format` results are capped at 1,000,000 characters before
  the string is built. Thirteen matcher divergences from Lua were fixed (`%f` at the end, `find('abc','$')`, `gmatch`
  with `^`, numeric `gsub` replacements, `__index` replacements, an exhausted `gmatch` iterator, …), checked against
  194 reference cases and 5,500 random ones. A yield inside a `__tostring` of `string.format`, a `gsub` replacement
  function or `__index` raises "attempt to yield across a C-call boundary"; `%q` of a table or function is an error.
- **A one-off `execute_lua` subscription broke the runtime (M2-03).** `Connect`/`Once`/`ConnectParallel`/`Wait` from
  a chunk with no owning mod raise `CONTEXT_VIOLATION`; the untracked connection used to throw on every later fire
  until the world was reloaded.
- **Signal table arguments were shared or lost (M2-09).** Each handler receives its own copy (no metatable,
  cycle-safe, depth 64, instances rebound); tables from remote events used to arrive as `nil`.
- **Datatypes (M1-04/07/19/24/26/37).** New in Lua: `CFrame:ToEulerAngles([order])`, `ToEulerAnglesXYZ`/`YXZ`,
  `ToOrientation`, `ToAxisAngle`, `AngleBetween`, `components`, `CFrame.fromRotationBetweenVectors`, `Vector2:Angle`,
  `Color3.toHSV`, `Enum:FromName`/`FromValue`, and `ConnectParallel` as `Connect` (DEV-5). Constructors no longer
  swallow garbage: a numeric string is a number, `nil` is 0, anything else is `BAD_ARGUMENT`; UDim offsets and
  `NextInteger` bounds are range-checked instead of a platform-dependent cast. Argument numbers no longer count
  `self`. Datatype errors carry the `[mod:… script:… line:…]` prefix. `Enum.KeyCode.None` is 0 with `Unknown`
  as its alias, and KeyCode has the full 283 items.
- **TweenService (M8-02/03/07/08/14/20/21).** Non-finite goals are refused at `Create`; a faulting tween is cancelled
  with `Completed(Cancelled)` and logged once; `IntValue` writes round and saturate. `Reverses` plays a forward and a
  backward leg per repeat. A tween is owned by the creating actor and charged to its quota, with at most 256 finished
  tweens kept per actor (replaying an older one raises `INSTANCE_DESTROYED`); `CancelAndReleaseOwnedBy` releases a
  mod's tweens. A destroyed tween stops writing and never fires `Completed`. Humanoid numbers and `Camera.CFrame`
  are tweenable, a known but untweenable member raises the loud stub, and a tweened move is noted as a teleport, so
  it fires no `Touched`.
- **Instance events and `Clone` (M1-01/02/03/13/22/23).** `AncestryChanged` reaches every descendant with
  `(movedInstance, newParent)`. `Clone` remaps `Model.PrimaryPart` and `ObjectValue.Value` onto the copies and keeps
  `WorldPivot`. `Instance.Changed` and `NotifyPropertyChanged` exist (`Name`, `Archivable`, `Parent`, `PrimaryPart`,
  `WorldPivot`, `Value`); a `Parent` handler during `Destroy` can read its own parent. Traversals are iterative, and
  the live tree is capped at the snapshot depth (2,048) — a ~2,000-deep tree used to crash the process with an
  uncatchable `StackOverflowException`. More than 256 attributes or tags on one instance is `BAD_ARGUMENT`, so a
  script cannot build an unsavable world. `game:Clone()` and a service's clone return nil; `Name` is capped at 100
  characters (DEV-15); `IsDescendantOf(nil)` is `BAD_ARGUMENT`.
- **Known Roblox API answers with a loud stub (M1-05/21/25/27/36, M8-24).** About ninety known classes (`WedgePart`,
  `SpawnLocation`, `Weld`, `Attachment`, …) raise `NOT_IMPLEMENTED` from `Instance.new` instead of
  "Unable to create", 28 known services resolve to placeholders instead of `UNKNOWN_SERVICE`, and the known-member
  tables of `Model`, `Camera`, `BasePart`, `DataModel`, `Instance` and `WorldRoot` grew. The class hierarchy is
  rooted at `Object` and `Part` is a `FormFactorPart`. `GetService('')` is `UNKNOWN_SERVICE`; each stub status has
  its own wording, and the `RunService`/`UserInputService` fallbacks name the missing attachment. A later `NetId`/
  `WorldName` binding wins, and destroying the old holder no longer removes the new holder's key.
- **A client's retried intent was refused as stale after 64 scheduler resumes (M2-10).** Server-generated operations
  have their own bounded per-actor window, their results are not kept, and a resume uses one reserved id instead of
  a new GUID; a client envelope carrying that id is refused. The resume actor context is cached per mod, and a mod
  whose actor was released gets `NOT_AUTHORITY` instead of falling back to the host (M2-24, binding half).
- **Replica resync failed on a non-empty world (MP-13, MP-20).** `ReplicationApplier.BeginResync(worldSequence)`
  applies the re-sent world onto the replica in place — known ids reconciled, stale attributes/tags/references
  removed, server instances the world no longer names removed, the replica's own instances kept — so client
  handlers keep their objects. `PlanWorld` sends an empty batch to a recipient that held something; a removal goes
  only to streams that knew the id (`DeltasFor(ReplicationStream)`); a replica no longer restores the server's
  owner/ACL metadata.
- **`CanCollide = false` switched collisions off entirely (M8-04, M1-08/14/15/16/30).** It now makes the collider a
  trigger: bodies pass through, `Touched`/`TouchEnded` fire and `workspace:Raycast` hits it (`RespectCanCollide`
  skips it) — coin pickups and trap zones on such parts work. Only Workspace content is active (Lighting, storage
  and parts directly under `game` materialize inactive); cylinders are hit and touched; collider-to-instance lookup
  is O(1); the binder changes only the pose of an adopted host object; a host GameObject destroyed from outside no
  longer breaks writes. The character's ground probe ignores triggers.
- **Parts in parts, live poses and destroyed parts (M1-09/10/11/20/28).** A part's children live in a
  `"<Part> (children)"` container without scale or rotation, so a nested part no longer inherits its parent's
  scale and motion or joins its compound collider. An unanchored part moved by physics reads its real pose, and a
  `Size`/`Shape`/`Color` write no longer snaps it back. Destruction handlers read the last property values (the most
  recent 2,048 destroyed parts are kept). The binder clamps `Size` to [0.001, 2048] and refuses non-finite poses.
- **Bindings pass 1 (M8-09/12/16/17, M1-12/17/19/20/22/33).** Re-adding a Debris item updates it in place and keeps
  its eviction order, with bounded queues and scheduler callbacks. `RaycastParams:AddToFilter` accepts one instance;
  `ExcludeInstances`/`IncludeInstances` exist. The mod's Lua proxy cache drops destroyed instances while held
  proxies keep their identity. `BasePart:PivotTo` moves descendants; boolean properties take only booleans; `Size` is
  clamped and non-finite spatial writes are `BAD_ARGUMENT`; a written `CFrame` is orthonormalized; `game:Destroy()`
  and `game:Clone()` are guarded; assigning a read-only property says "read only".
- **Players and Humanoid (M8-12/18/19/27, M1-03).** A `Player` destroyed from C# runs the same leave teardown as
  `RemoveActor`, once; the lookups see only live Players under `Players`. `MoveTo` arrives within ~1 stud on the
  ground plane. `Died` fires only inside the Workspace (a 0-health Humanoid dies on its first Heartbeat there).
  `JumpPower` is clamped to [0, 1000]; `MaxHealth = math.huge` is accepted and stored as the largest finite double
  (DEV-16), `TakeDamage(math.huge)` kills, NaN is still refused. Humanoid and Player properties fire `Changed` and
  `GetPropertyChangedSignal` on a real change. `player:Clone()` returns nil.
- **A signal cascade never quarantined a mod, and rare errors did (M2-08).** For scheduler threads the quarantine
  streak counts faulting frames: any number of faults in one frame counts once, a clean frame resets it, idle frames
  change nothing, and quarantine is decided at the end of `Tick`. Successful resumes of a reload candidate do not
  forgive the live instance. With a logger, each distinct ownerless scheduler fault is logged once (64 kept, then one
  overflow line); without one the scheduler still rethrows.
- **A WebGL script could grow a world its autosave could no longer write.** A WebGL player refuses registrations
  past 4,032 charged instances (the 4,096-instance save budget minus a 64-instance skeleton allowance); a host may
  only lower the ceiling.
- **Change notifications and argument positions (M1-03/05/07/21/31, M8-14).** `Instance.Changed` fires on every
  instance (a value object passes its `Value`); script, tween and `PivotTo` writes to parts and the camera fire
  `Changed` and `GetPropertyChangedSignal` only on a real change, derived members included, and so does
  `Workspace.Gravity`. `GetPropertyChangedSignal` refuses an unknown name (a typo, an event, a method, the wrong case)
  with `X is not a valid property name.`; catalogued properties are accepted (narrowed by A3-02 below: a real
  property CoreAI does not model is accepted too). `game:IsLoaded()` is true and
  `game.Loaded` never fires; `Model:MoveTo` stays a loud stub. The method table is keyed by name and declaring class
  (the nearest declaration wins). `Camera` is a `PVInstance` with `GetPivot`/`PivotTo`. Property-assignment errors
  read `Part.Anchored expects a boolean, got string`. Boolean, EnumItem, UDim and Vector2 tween goals reach the service.
- **`G10MeasurementComposition` in `RealProvider` mode without `COREAI_LLM`** now refuses with an error naming the
  missing module instead of silently substituting a stub provider.
- **Tasks could not be handed back to the scheduler (M2-14).** `task.spawn`, `task.defer` and `task.delay` accept a
  handle that the same mod's `task.*` call returned, and `task.spawn(t) == t`: a parked thread resumes now, a deferred
  or delayed one moves (its old ticketed slot never fires), and the running thread may re-queue itself through
  `task.defer`/`task.delay`; a dead thread, a thread inside a scheduler wait, another mod's or another scheduler's
  thread, and a `coroutine.create` thread (R4.10) are `BAD_ARGUMENT`. A native `coroutine.yield` in a parked task
  receives the arguments of `task.spawn(t, ...)`.
- **Waits inside `coroutine.create` corrupted the outer thread (M2-06).** `task.wait`, `signal:Wait`,
  `WaitForChild` and a `RemoteFunction` invoke from inside a nested coroutine raise `CONTEXT_VIOLATION` ("use
  `task.spawn`") instead of suspending the task thread that resumed it.
- **A native `coroutine.yield` leaked a thread slot for ever (M2-20).** In a task thread it parks the thread for
  `task.spawn(t)`; in a signal handler, a `RemoteFunction` callback, a legacy `spawn`/`delay` function or the main
  chunk nothing could resume it, so the thread is stopped with `CONTEXT_VIOLATION` and reported as its terminal
  fault. A `THREAD_CAP` refusal names how many of the actor's threads are parked that way.
- **A yield refused inside a `string.format`/`gsub` callback broke the thread's later waits (M2-19).** The unfinished
  wait is rolled back, so the next `task.wait` schedules normally.
- **Finished threads left bookkeeping behind (M2-07, M2-18).** Every thread exit raises the scheduler's
  `ThreadRetired` once — a subscriber that throws is contained — which drops the thread's tracking entry, its pending
  `signal:Wait` connection and an unanswered `RemoteFunction` request, so churn no longer grows the ledgers.
- **`Stepped`'s `runTime` drifted after long sessions (M2-16)**: it accumulates in a double. **`WaitForChild`**
  validates `(string, number?)` and NaN, and keeps waiting when the added child was destroyed before the drain (M1-32).
- **A mod's tweens outlived it (M8-22).** Unload, quarantine and a disconnect of its actor destroy the mod's tweens,
  and disposing a world detaches its `TweenService`, so the old scheduler steps nothing. The headless part sink knows
  the registry and releases a destroyed part's state after its destruction handlers have read the last values (M1-28).
- **`CollectionService.TagAdded`/`TagRemoved`/`GetAllTags` counted instances outside the DataModel (M8-10).** The
  service keeps a count of holders inside the DataModel: a tag enters use with its first holder in the tree and leaves
  with its last (removed, parented to `nil` or destroyed), so a pool of nil-parented coins moves nothing, and tags
  applied before the bindings attached are counted. `GetService`/`FindService` no longer copy the child list (M1-36,
  DataModel part). Error texts of `Random`, `WorldRoot:Raycast` and `RbxSpace` format numbers invariantly (M1-29,
  M8-23).
- **An instance-quota refusal was thrown from inside the `Registered` multicast.** A later subscriber missed
  `Registered` but still received `Unregistered`. `InstanceRegistry` asks installed `IInstanceRegistrationAdmission`
  checks before a record is added or announced; a refusal throws an `InvalidOperationException` with its text,
  revokes earlier admissions and registers nothing, and the mod runtime's per-actor quota is such a check. Restoring
  an instance under an id that is already registered is `BAD_ARGUMENT` instead of a raw dictionary exception.
- **Characters did not behave like Roblox's (M8-18).** `Humanoid:Clone` keeps `MaxHealth`, `Health`, `WalkSpeed`,
  `JumpPower`, `JumpHeight`, `UseJumpPower` and `DisplayName` (a dead humanoid's clone keeps 0 and dies on its first
  Heartbeat inside the Workspace). A `CFrame`/`Position`/`Orientation`/`Rotation` write to the `HumanoidRootPart`, a
  `PivotTo` that carries it, or a tween that changes its `CFrame` ends `MoveTo` with `MoveToFinished(false)`. The
  character `Model` is created with `Archivable = false`, so `character:Clone()` is `nil`.
- **`SetAttribute` accepted names Roblox refuses (M1-23).** A name a script creates must be ASCII letters, digits,
  `.`, `-`, `/` or `_` (`AttributeContract.ValidateNewName`; a non-ASCII character is named with its code point);
  names already stored by older worlds still load, replicate and stay writable and removable.
- **Common Roblox globals were missing (M1-06, M1-34, M2-15).** `typeof` answers Roblox type names; `warn` writes to
  the mod's log at `Warn` (the factory wires the log service, so `get_mod_logs` shows it) and, without a mod log, to
  the host log at most 20 lines per 10 s per script; `BrickColor`, `NumberSequence`, `ColorSequence`, `NumberRange`,
  `Ray`, `Region3`, `Rect`, `PhysicalProperties`, `OverlapParams`, `DateTime` and `shared` are loud stubs that name a
  workaround instead of "attempt to index a nil value". The `Instance` global exists on every tier with `Read`, and
  `Instance.new` without `WorldEdit` raises the capability error.
- **`os.time(table)` was missing (M2-22).** It reads the date table as UTC, as Luau does (`hour` defaults to 12,
  out-of-range fields carry over, `isdst` is ignored, a missing `year`/`month`/`day` or a non-number is
  `BAD_ARGUMENT`).
- **`workspace:GetServerTimeNow()` froze or drifted (M2-25; MP-06, world half).** On a client it reads the local
  clock, unclamped, until the bridge's first synchronization, re-bases once there, and from then on never decreases:
  a backward correction is slewed at half speed instead of freezing the clock for the size of the step. Where this
  process is the server clock (no bridge, `Solo`, `Host`, `DedicatedServer`) it is the local clock held at its last
  reading; the slew there had let a solo world drift from an injected clock that stood still.
- **`ClickDetector` ignored who clicked and where (M8-08, M8-11).** `MouseClick` passes the clicking player; a
  detector under a `Model` or `Folder` answers for its parts and the deepest one wins (a detector under `Workspace`
  claims nothing); `MaxActivationDistance` is measured from the player's `HumanoidRootPart` to the part's nearest
  point, falling back to the camera distance without a character; the detector's signals are registered, so
  `Destroy` disconnects them.
- **Network receive warnings flooded the host log (MP-16).** Each sender's warning of one kind is logged once per
  10 s and the rest are counted. `camera_set_cframe`/`camera_follow` fire the camera's `Changed` like the property
  writes; a mod's `OriginTag` is interned instead of rebuilt per resume.
- **A disconnected actor's mods kept running (M2-24).** The runtime unloads the mods loaded for an actor when it
  disconnects (host-authority mods excepted; a quarantined mod too), after any mod code that is running has returned —
  a hook, a timer, a logic-slot formula or a scheduler thread — or at the next `Tick`, so a mod that kicked its own
  player can never go on running as the host. The stored package stays active and restarts on the next world load or
  rehydrate. A failed first load leaves no actor record behind; a load or reload whose main chunk disconnects its own
  actor fails with `InvalidOperationException` ("did not load: its actor … disconnected while its main chunk ran")
  instead of a raw `LuaCanceledException`, and leaves nothing loaded.
- **`Player:Kick(message)` lost its message.** The text reaches the transport (`RbxPlayers.KickPlayer(player, reason,
  message)` → `INetworkBridge.DisconnectActor(actorId, message)`), cut to 1,024 UTF-8 bytes at a whole character;
  `nil` leaves the transport's default, a number is sent as its `tostring` text (since the coercion entry below),
  and any other non-string is `BAD_ARGUMENT` before anything is kicked.
- **A scheduler thread's host error got two prefixes and the wrong code.** A thread or handler that did not catch a
  host error reported `BAD_ARGUMENT: nil` (`0321448a`), then `[mod:x …] BAD_ARGUMENT: [mod:x …] UNKNOWN_SERVICE …`,
  which also told auto-repair it was a Lua bug. The fault keeps the host line's own code, fix and context under one
  prefix (`RbxError.TryParse`, the exact inverse of the formatter); a budget kill stays `BUDGET_EXCEEDED` and only a
  plain Lua error is wrapped as `BAD_ARGUMENT` (`354e6248`).
- **An `UnreliableRemoteEvent` over 1,000 bytes worked in solo and failed online.** `NullNetworkBridge` refuses it with
  `PAYLOAD_TOO_LARGE` before route, budget and delivery, exactly where the online transport does.
- **Mirror package (`com.neoxider.coreaimirror`): a reconnect kicked the player (MP-03).** One connection per actor,
  and the newest wins: an actor admitted on a new connection before kcp2k timed out the old one keeps its `Player`
  (`PlayerRemoving` fires only when its last session ends) and the older connection is closed. Every disconnect path
  is keyed by connection, never by actor alone, so the old connection's late disconnect cannot tear down the new
  session.
- **Mirror: a connection could ask for admission repeatedly, or never (MP-04, MP-05).** The first admission request
  of a connection is decided and every later one is ignored and counted (repeats used to mint ghost players); a
  connection that sends none within `CoreAiMirrorAuthenticator.AdmissionTimeoutSeconds` (default 10 s) is dropped —
  Mirror has no authentication timeout of its own, so silent peers held their slots for ever.
- **Mirror: one payload ceiling for every channel (MP-07).** Reliable remotes and `RemoteFunction` carry up to 64 KiB,
  an `UnreliableRemoteEvent` up to Roblox's 1,000 bytes (less on a transport with a smaller datagram); a
  `RemoteFunction` answer too large for the channel becomes a failure that names the size instead of vanishing.
- **Mirror: remotes of actors local to the server went out on the wire (MP-08).** A server never sends a
  client-to-server envelope to itself: remotes from and to actors registered in the server process are delivered in
  process, so `InvokeServer` no longer waits 30 s, and `FireClient`/`InvokeClient`/`FireAllClients` reach local actors.
- **Mirror: an unreliable remote that overtook the admission response disconnected the joining client (MP-09, client
  half).** Client handlers no longer require Mirror authentication; such a packet is dropped and counted as
  unadmitted.
- **Mirror: robustness of the receive paths (MP-14/15/16/18/23).** An answer to a connection that is gone or reused
  is dropped (`StaleResponsesDropped`); a client's pending requests fail at once on a disconnect or `Dispose`; a
  malformed envelope is dropped and counted (`MalformedPacketsDropped`) without an exception inside Mirror's handler;
  the disconnect hook is contained and restored.
- **Mirror: kcp2k's negative connection ids were treated as "no connection" (MP-25).** About half of all clients get
  one; their packets reached connection zero, and another client's answer could complete their request.
- **Mirror: a client's server time was off by the server's uptime (MP-06, bridge half).**
  `ServerClockOffsetSeconds` read Mirror's `NetworkTime.offset`, a difference of process uptimes: a client of a
  server that had run for a day saw its time a day off. The server now sends its Unix time (`CoreAiServerClockMessage`)
  when a connection acknowledges readiness and every 5 s; the client corrects it by half
  the round trip, takes a jump over 1 s at once and blends smaller ones, and drops a NaN, infinite or non-positive
  anchor as malformed. `IsServerClockSynchronized` says whether the offset is known yet.
- **Mirror: server remotes sent before a joining client could route them were lost or disconnected it (MP-09, server
  half).** Until the client's `CoreAiClientReadyMessage`, the server holds that connection's reliable remotes and
  `InvokeClient` requests in order (up to 256 messages / 256 KiB) and drops and counts unreliable ones; a connection
  that has not acknowledged within 10 s is dropped. The client repeats its acknowledgement every second until the
  first clock anchor.
- **Mirror: a kicked or superseded client could not tell why (MP-22).** The server sends
  `CoreAiDisconnectNoticeMessage` (the kick's message, or the superseding session) first, unbinds the session at
  once, and drops the transport on a later frame's `Pump`, because Mirror discards unflushed messages on a drop; the
  deferred drop checks the connection object, so a reused id is never hit. A client whose own player is kicked
  disconnects itself.
- **A world could hold more mods than its package can save (A1-01).** A live world stores at most 256 distinct mod
  sources, the most one package holds: a load that would add a 257th is refused before its chunk runs, with a hint
  to `manage_mods` action `forget` (an `unload` keeps the source); `FileLuaModSourceStore` refuses a 257th stored id
  and a larger exact replacement set. A world already past the limit cannot be captured
  (`RbxWorldPackageFormatLimitException`), so `forget` and `unload` run without their pre-mutation backup until it
  is back under the limit, while every other gated mutation stays refused.
- **The world that reopens on the next start forgot what the AI did after the confirmation (A1-03).** The startup
  entry stayed the package confirmed at load time, so every later AI change — mods whose sources lived only in the
  session's source version included — was gone after a restart although the Hub said the world would reopen. While
  the selected world is live, every mutation through the shared gate now records it again as a new create-once
  startup entry (tree and exact sources from one capture, inside the gate); a refresh that fails keeps the previous
  entry and logs that the change was not recorded for the next start. The default world and raw host loads are
  never recorded, and the Hub's Confirm tooltip says "together with the changes the AI makes to it afterwards".
- **A load could replace the world of a client that joined during its safety autosave, and could miss an
  `execute_lua` in flight (A1-04, A1-07).** A confirmed load takes the shared pre-mutation gate, so its
  `load_world-pre` safety autosave is written inside it, and the network-session and ACL rules are checked again
  under the lock right before publication; a refusal there rolls the staged world back.
  `RbxWorldLoadResult.Status` names the reason of a refused load.
- **An autosave name holding `"`, `<`, `>`, `|`, a control character or `\0` threw across the tool boundary on
  Mono (A1-05).** The name is checked character by character instead of through `Path.GetFileName`, and refused as
  an ordinary `invalid_argument` result.
- **The WebGL write budget did not count value strings or Humanoid state (A1-06),** so eleven 200,000-character
  `StringValue`s passed it. The budget counts every string the encoding writes and is testable outside a WebGL
  player.
- **A load the confirmation would refuse still asked the player first (A1-08).** An active `Full`-capability mod
  or a source store that cannot atomically replace a source set is `invalid_package` at request time.
- **Manual slots had no limit (A1-10).** A store keeps at most 64 manual slots and 256 MiB of them
  (`FileRbxWorldPackageStore.DefaultMaximumManualSlots`/`DefaultMaximumManualSlotBytes`, constructor parameters
  `maximumManualSlots`/`maximumManualSlotBytes`); a save past either writes nothing and `save_world` returns an
  ordinary failed result that says so.
- **The load tools threw `ObjectDisposedException` on a shut-down world session (A1-11);** they return
  `session_unavailable`.
- **Temporary files a crash left behind were never removed (A1-13).** Opening a store deletes exactly the
  `<entry>.<32 hex>.tmp` files in its manual, autosave and startup directories.
- **An `execute_lua` whose world a confirmed load replaced blamed the scene host (A1-14).** It used to fail with
  `WORLD_DETACHED`/`INSTANCE_DESTROYED` and tell the model to reload mods that were already running; it now says
  that it ran against the previous world and none of its changes reached the live one.
- **Many settable properties never fired `Changed` (A3-01).** `ClickDetector.MaxActivationDistance`, the
  `Players` settings (`CharacterAutoLoads`, `RespawnTime`, a host's `MaxPlayers`), `UserInputService.MouseBehavior`,
  every `MaterialVariant` property, `Tween.PlaybackState` (also when a tween is dropped because its target was
  destroyed), `Humanoid.RootPart`, `Humanoid.Jump` and `Humanoid.MoveDirection` (sampled per `Heartbeat`, reported
  past a 0.01 change, `RbxHumanoid.MoveDirectionResolution`) now fire `Changed` and their property signal on a real
  change; a drift guard walks every settable `BoundProperties` row.
- **`GetPropertyChangedSignal` refused real Roblox properties (A3-02).** A script watching a property CoreAI has
  not modelled (`Humanoid.FloorMaterial`, `Players.NumPlayers`) failed to load. Now only an event, a method or a
  callback, a near miss of a known property name (one letter of the wrong case, missing, added, changed or swapped
  with its neighbour; never a digit) and a name over 100 characters are refused; any other name gets a signal that
  never fires and one log note per class and name (64 per world, then one overflow line). Roblox's deprecated
  lower-case aliases (`archivable`, `maxHealth`, …) are near misses and are refused with the current spelling.
- **Tag and attribute signal tables grew without bound (A3-03).** Asking for 20,000 distinct tag or attribute
  signals kept all of them in memory; a signal without connections is now held weakly (`KeyedSignalTable`) and one
  that is held or connected still fires. A tag a script creates is at most 100 characters
  (`InstanceTagStore.MaxTagLength`, `ValidateNewTag`; a million-character tag used to be accepted and saved), while
  longer tags from older worlds still load, replicate and can be removed.
- **Removal handlers could not read a destroyed instance (A3-07).** `ChildRemoved`, `DescendantRemoving` and the
  CollectionService removed signal fired by a `Destroy` read the destroyed instance, as `Destroying` handlers do.
- **An equal `MaterialVariant` write repainted every part wearing it (A3-08);** it now changes nothing, and a real
  change repaints only the current wearers (the binder indexes them).
- **`TweenService` allocated an array every frame (A3-09);** its step reuses one snapshot array.
- **A failed load or reload left its logic-slot formulas behind (A2-04, B2-03, B2-05).** The `logic_define`/
  `logic_reset` changes a failed build's chunk made are put back, so a mod that never loaded no longer answers the
  game's formula calls and a failed reload leaves the loaded mod's formulas untouched; a successful reload still
  replaces them. This includes another live mod's formula the failed chunk reset (a reset by a successful load or by
  the formula's own mod stands), and a formula defined inside a `coroutine.create` body: it is recorded on the mod's
  main state from any stack, where without the Rbx API it used to land on the coroutine's state — a failed load did
  not remove it and a successful reload deleted it.
- **A mod whose thread faulted every frame escaped quarantine while any timer succeeded (A2-06).** A successful
  hook or timer call no longer resets a streak that a scheduler fault of the same frame lengthened.
- **Mod-API argument errors named CLR types (A2-08, B2-12).** `store_set({}, 'v')` read "Cannot convert
  LuaValueType.Table to System.String." and some errors were prefixed twice (`hooks_on: hooks_on: …`); they now
  read like Lua's own, `bad argument #1 to 'store_set' (string expected, got table)`. A string parameter of the
  mod-core API takes a number as Lua's library does, as the text `tostring` gives it (`store_set(7, 8)` stores
  `"7"` = `"8"`; it used to fail with an error real Lua never raises); a boolean or a table is still refused. A
  host function that fails to read a value that is not one of its arguments (a table field, a returned value)
  says `bad value in 'fn' (x expected, got y)`. The Rbx surface converts the same way since the coercion entry
  below.
- **`mods_call` could stall a frame for seconds (A2-10, in part).** An export ran under a fresh handler budget
  (50,000,000 steps, 10 s) with no cancellation, so one call from a `Heartbeat` handler held the frame. It now runs
  with its caller's token (stopping the caller stops the export) and, from a signal handler, within that handler's
  per-resume budget; since audit round 3 (C3-03) every export is nested in its caller's run, whatever the caller,
  and gets at most what that run has left.
- **The quota attribution map grew with every mod id ever tried (A2-11);** a failed first load and an unload drop
  their entry.
- **Instance quota and ceiling refusals carried no code (A3-05).** They were plain `InvalidOperationException`s
  that began with "Instance.new:" even for `Clone`. They are now `BUDGET_EXCEEDED` lines led by the refused call —
  `Instance.new("Part")`, `cloning Part`, `TweenService:Create`, `restoring Part`, `creating Part` — with a fix hint
  to `Destroy()` what is no longer needed; a refusal an admission check writes as plain text stays an
  `InvalidOperationException` with that text.
- **A load or thread stopped while inside a host function that runs mod code for it (`mods_call`) failed with that
  function's error** ("mods_call: The operation was cancelled…"); it now fails with the same cancellation as a stop
  anywhere else in its code (pinned by a test since B2-08, which also corrected the stated reason).
- **A client's remote sent before its admission could get it disconnected (A4-04, B1-07).** A client puts nothing
  on the wire until the server has admitted it. An unreliable remote is dropped — counted in
  `MirrorNetworkBridge.UnadmittedSendsDropped`, said once, never charged. Reliable `FireServer` calls and
  `InvokeServer` requests are held in order (at most 256 messages / 256 KiB), charged when held, and sent right
  after the admission is bound, before the readiness acknowledgement, so a script that fires at startup no longer
  loses them; one past the bound is dropped uncharged, counted and said once, and an `InvokeServer` among them fails
  at once. A held `InvokeServer`'s 30 s timeout runs while it is held, and a connection that closes before its
  admission drops the hold (`UnsentPacketsDropped`) and fails every held `InvokeServer`.
- **An admission outlived its connection (B1-08).** A client that stopped and started again within one frame kept
  the old admission. An admission now belongs to its connection: the new one starts unadmitted (`AdmittedActorId` is
  null until its own admission), calls on the old connection fail, and new sends are held
  until the new admission; a binding made before any connection belongs to the next one.
- **A malformed client payload threw inside the transport's handler (A4-06),** which on Mirror logged an error and
  dropped the client for one bad packet; the world drops and counts it.
- **`InvokeClient` to a player without a connection waited 30 s (A4-07);** it fails at once and leaves nothing
  pending.
- **A client's server time ran on while the server's stood still (A4-08, A3-04).** After the server's wall clock
  stepped back, its `GetServerTimeNow` held while clients extrapolated past it. The server world hands its clock to
  the bridge (`INetworkBridge.AttachServerClock`), anchors carry the held value and
  `CoreAiServerClockMessage.HeldAheadOfWallSeconds`, a hold change or a jump over 1 s sends a reliable step anchor
  at once, and a client holds while `INetworkBridge.IsServerClockHeld` is true.
- **One late clock anchor pulled a client's clock seconds back (A4-13, B1-10).** A single anchor more than 1 s
  behind the estimate is set aside (`ClockAnchorsSetAside`) and taken only when the next anchor, carried back to
  the moment the set-aside one arrived, reads the server's clock within 1 s of it; otherwise the new anchor is set
  aside in its place (the code used to take the set-aside anchor on any next one).
- **A host's own `DisconnectActor` left the connection open and bound to nobody (A4-09).** The client is sent a
  `Kicked` notice, the session is forgotten and the transport drops the connection on a later `Pump`
  (`WorldReleasedConnections`).
- **Mirror host mode's own local client was admitted as a remote player and dropped ten seconds later (A4-10);** it
  is refused as a player with a log line (`CoreAiMirrorSessionHost.HostModeConnectionsRefused`) and left to Mirror.
  The limits of the protocol-mismatch detection are written down in the code and the Mirror README (A4-11).
- **`os.time(t)` returned a negative number for a date before 1970 (A3-06);** it returns `nil`, as in Luau, and a
  field that is not a number counts as missing.
- **`camera_set_cframe`/`camera_follow` half-moved the camera in a world without one (A3-10);** they raise
  `BAD_ARGUMENT` before anything moves.
- **A mod whose first load failed kept answering clients as the host (A2-03).** Its `OnServerInvoke` callbacks,
  tweens and pending waits are removed with the failed load.
- **The caller of an `OnServerInvoke` callback stopped by its budget read Lua-CSharp's cancellation text (A2-07);**
  it is answered "the RemoteFunction callback was stopped: it exceeded its execution budget" — for a real budget cut
  only since B1-05 (below).
- **Mods restarted in id order, so a world whose mods use each other at init could not reload its own save (A1-02).**
  Both restart paths — `RehydrateFromStore` and a world restore — started mods by ordinal id and a world
  package recorded no order, so a mod that read at init what a later-id mod created failed, and the all-or-nothing
  restore refused the whole save ("Castle is not a valid member of Workspace"). A mod's manifest now records its
  load order (`LuaModManifest.LoadOrder`): a first load, and a mod created on the Hub, gets one past the highest
  value in the store, dormant mods included; a reload, a Hub edit, a bundled update and a seeder update keep it; an
  unload followed by a load moves the mod to the end; a rehydrate never stamps. Both paths start mods without an
  order (older stores and packages, freshly seeded bundled mods) first by ordinal id, then the ordered mods
  ascending, ties by id. The world package carries the field; `0` is not written, so an unordered package is
  byte-identical to before and `format_version` is unchanged, and a reader older than the field refuses a package
  that carries it explicitly instead of restoring it in the wrong order.
- **A world loaded from a package lost the server's clock hold (B1-01).** The world-session staging wrapper
  (`StagedNetworkBridge`) left `IsServerClockHeld`, `AttachServerClock` and `DetachServerClock` to their interface
  defaults, so every world opened from a package — at startup, from the Hub or by the AI — handed the transport no
  clock: clients read the server's raw wall clock with no hold (302 s apart instead of 0.5 s in the regression
  test). It forwards all three now; the attach is queued until the staged world goes live, so a world whose load
  fails never displaces the live world's clock. A drift guard checks that every `INetworkBridge` wrapper implements
  every default-bodied member.
- **Watching an unmodelled property leaked a connection per instance (B1-04).** The never-firing signal
  `GetPropertyChangedSignal` returns for a real Roblox property CoreAI does not model was not tied to its instance,
  so 50 respawned characters left 50 live connections on destroyed instances. The signal is kept per instance and is
  the same object for a name, as in Roblox, and `Destroy()` disconnects its connections.
- **A server remote fired every frame logged every frame on a client (B1-06).** A server payload naming an
  instance the client's registry does not hold (the client registry is not a replica yet) was reported on every
  payload; it is reported at the 1st, 2nd, 4th, 8th… such payload, like a client's, and counted
  (`UnresolvedInstanceReferences`, `UnresolvedInstanceReferencePayloads`).
- **Every stopped `RemoteFunction` callback was reported as a budget cut (B1-05).** An unload, reload, quarantine,
  a host cancel or a native `coroutine.yield` answered the caller "it exceeded its execution budget". The caller now
  reads `the RemoteFunction callback was stopped before it returned`, `the RemoteFunction callback was stopped: the
  world serving it was shut down`, `the RemoteFunction callback could not start`, or, when its earlier calls' threads
  fill a budget, `the RemoteFunction call was refused: threads this caller's earlier calls started are still running
  on the server`; a callback that dies before its first wait answers at once instead of after the 30 s timeout.
- **A failed reload wiped the `OnServerInvoke` callbacks it replaced (B1-03).** A load or reload that fails puts back
  every `OnServerInvoke`/`OnClientInvoke` its chunk replaced or cleared — another mod's too — while the slot is empty
  and the owner's generation is live; a successful reload replaces them as before.
- **A `RemoteFunction` error reached the caller as Lua-CSharp's rendering (B3-06).** `error("boom")` arrived as
  `Lua-CSharp: [string "sandbox_chunk"]:5: boom`, naming the engine and the host's internal chunk; the caller now
  gets the error value (`boom`). A host function's error still carries its `[mod:<id> …]` prefix (`TODO.md`).
- **A Full-capability mod broke the world that opens on the next start (B2-01).** The startup refresh recorded a
  world the startup restore refuses, so every later start silently fell back to the default world. The refresh runs
  the restore's own checks first; such a world keeps the previous entry, a `manage_mods` result carries a
  `startup_warning` field, `execute_lua` appends the note to its output, and the log says it once. The isolation rule
  for `Full` mods is unchanged.
- **Hub and host edits of the mod sources were lost at restart (B2-02, C2-02).** Only gated tool calls refreshed the
  startup selection. Every write to the session's source store is now recorded by the frame pump at the next frame
  (never under the shared gate, at most once per frame), gated changes record themselves once, and a Hub edit made
  while a confirmed load records its selection is kept.
- **The startup selection wrote a whole package after every gated call in a live world (B2-09, C2-03).** The refresh
  compared a digest of a whole capture, camera and part poses included. It now records a mod source change at once
  and a world-tree change (seen through registry events while the call runs) at most once per
  `RbxWorldRuntimeSessionController.StartupRefreshInterval` (5 s by default; zero records every change, a later change
  is recorded by the frame pump), and a call that changed neither — physics and camera motion included — writes
  nothing. A startup record that fails leaves a note in the tool result and in `StartupSelectionNote` (C2-06).
- **The boot restore ran outside the shared gate (B2-10).** A mod change or an `execute_lua` arriving during boot
  could land on the default world the restore then replaced; the restore now holds the gate.
- **A load refused after its chunk ran kept its formulas, attribution and connections (B2-04), and a second build
  of the same id could tear down the first (C2-01).** The checks that can still refuse a built candidate run inside
  the build's rollback, and a load or reload of an id whose build is running — a chunk loading its own id, a
  `ModTearingDown` listener reloading it — is refused before its chunk runs ("Mod '<id>' was loaded concurrently." /
  "reloaded concurrently.").
- **The session admitted a mod its store then refused to keep (B2-07, C2-04).** The session counted the manifests the
  store could list, the file store the folders holding a manifest, so one unreadable manifest let a 257th mod run
  without a saved source. Both now admit by one rule (`ILuaModSourceAdmission`, public); `FileLuaModSourceStore.Save`
  throws its refusal; the source is saved and checked inside the build's commit, so a store that did not keep it
  undoes the load as a full rollback (the displaced formula comes back, no revision is written) and the tool says why.
- **Past the mod limit, `unload` skipped its backup too (B2-13);** only `forget`, which frees a source, does now.
- **An `execute_lua` queued behind a confirmed load lost its own error (B2-06);** it keeps it, with the explanation
  that the world was replaced after it.
- **An autosave name that is a Windows device name opened the device (B2-14).** `CON.world`, `nul.WORLD`,
  `COM1.x.world` and `LPT9.world` are refused like a manual slot of that name ("Auto package name '…' is a reserved
  device name."), and `load_autosave` answers `read_failed` instead of throwing for any failure to open the file.
- **The Luau downleveler could crash the process on deeply nested source.** Its lexer and parser, which run on every
  Save & run, `execute_lua` and world restore before the VM's parser, recursed without a bound: about 2,000 nested
  brackets, tables, functions or blocks, 1,000 nested if-expressions or interpolations, or 3,000 nested backtick
  strings overflowed the .NET stack (confirmed on CoreCLR), and a saved mod like that crashed every start. Source
  nested more than 200 levels — the VM parser's own limit, checked construct by construct — is refused with a
  diagnostic; for plain Lua the line reads `syntax error:` (C2-09) instead of calling it a Luau error.
- **The Hub Mods and Logs tabs rebuilt once per notification, off the main thread.** Each `LogsChanged` queued a full
  rebuild (500 failing `Heartbeat` handlers, 500 rebuilds in one frame) and `ModsChanged` rebuilt the mod list
  synchronously on the raising thread (a rehydrate of 30 mods ran 30 `ListMods` of 900 entries). Both tabs now
  coalesce to at most one rebuild per panel update, on the main thread, and the Mods tab checks whether the editor is
  open first. With the downleveler entry above, these are the two causes found for the Unity crash when a mod was
  edited on the Hub.
- **Scripts written for Roblox failed on argument and property types Roblox converts (round-trip gap RT4).** Both
  script surfaces read arguments and property writes by one rule (`LuaCsValueMarshaller`), taken from Luau's
  `luaL_check*` and Roblox's setters: a string parameter or property takes a number as `tostring` gives it
  (`part.Name = 5`, `player:Kick(42)`, `FindFirstChild(5)` and `inst[5]` find the child `"5"`); a number one takes
  what Luau's `tonumber` accepts (spaces, sign, `.5`, `1e3`, `0x10`, `0x1p4`, `inf`, `nan`; `1e999` is infinity; the
  text is read up to an embedded NUL, C1-09), and `""`, `"abc"`, `"5x"` are refused; an integer parameter truncates
  toward zero (the mod-core int parameters used to round), and NaN or a value with no integer
  representation is refused; a boolean takes only `true`/`false`, an omitted one is `false` — also for
  `FindFirstChild`'s `recursive`, `GenerateGUID` (default `true`) and `PostAsync`'s `compress`, which read Lua
  truthiness before (C1-05); an Enum property or instance-method argument takes the item, its Name or its integer
  Value (`part.Material = "Wood"` or `512`, `Humanoid:ChangeState("Jumping")`, `UserInputService:IsKeyDown("E")`).
  `TweenService:Create` goals and datatype Enum members stay strict. The Full tier's `ConvertArg` follows the same
  rules — numeric strings, strict booleans, checked integer casts, exact enum names (C1-07) — and `Vector2` arithmetic
  takes a numeric-string scalar like `Vector3` (C1-08). The rule table is pinned on both surfaces (`RuleTable_*`,
  `Mvp8ValueObjectsEditModeTests`).
- **`IntValue.Value = 2^63` wrapped to a negative number (C1-04);** a value outside [-2^63, 2^63) is `BAD_ARGUMENT`.
- **`task.cancel(coroutine.running())` read as a wrong type (C1-11).** It has its own refusal ("task.cancel cannot
  cancel a coroutine.create thread or a coroutine.running() value …"); a running callback stops by returning.
- **Sandbox callbacks and error lines (B3-03 … B3-07).** A `gsub` replacement function or a `string.format`
  `__tostring` that ran long under `execute_lua`, whose guard hands the frame back, failed with an
  `ArgumentOutOfRangeException` from the VM's call stack; it is awaited and completes. The yield fence of such a
  callback holds after the callback resumed a coroutine of its own. The counted `tostring`, `print`, `pairs`, `ipairs`
  and `table.sort` call the native function with the caller's context: 1,088 B per 20,000 calls instead of 2.4 MB.
  The sandbox's own refusal and trip lines start with `sandbox: ` instead of a CLR class name (the codes are
  unchanged), `table.concat` names Lua types, and bad-argument lines read like Lua's (one closing parenthesis,
  `got no value` for a missing argument). The signal runners park with the native
  `coroutine.yield` captured before any mod code ran, so a mod that replaces `coroutine.yield` no longer breaks every
  `Heartbeat` handler.
- **Sandbox, round 3 (C3-04 … C3-07).** `xpcall` around plain recursion that fills the engine's value stack runs its
  handler with the engine's `stack overflow` line, as `pcall` returns it; the overflow used to escape the `xpcall` and
  end the run (C3-04). A counted call suspended by a yield (`pcall` around `task.wait`) allocates nothing per
  suspension (a pooled continuation, C3-05). A yield through any counted call back into Lua — `tostring`, `print`,
  `warn`, `table.sort`, `pairs`, `ipairs`, like `string.format` and `gsub` before — raises `attempt to yield across a
  C-call boundary`, as in Luau (owner decision C3-06); a yield across `pcall` still works, and an `execute_lua` frame
  yield is still awaited. The guard's trip lines carry the sandbox prefix — `sandbox: EXCEEDED_HARD_LIMIT_STEPS (N)`,
  `sandbox: EXCEEDED_MEMORY_BUDGET (N bytes)`, `sandbox: Lua exceeded N ms.`, `sandbox: Lua coroutine resume exceeded
  N ms.`; the step line used to start `LuaCsSecureEnvironment:` — and a step trip is told by its type
  (`LuaStepBudgetException`), never by that text; the sandbox's replaced functions name themselves in a bad-argument
  line as the native ones do (`coroutine.resume`, `string.rep` when called from host code); and a coroutine whose body
  is `coroutine.yield` gets a Lua line with the fix instead of "Index was outside the bounds of the array." (C3-07).
- **A reload stacked a second copy of everything the mod built at startup.** Saving a castle-building mod five times
  left six castles. A reload now cleans the previous run's startup objects first (Added: `ModReloadMode`); a reload
  that fails destroys what its own chunk built and puts the previous run's objects back exactly where they were. A
  clean reload also destroys the objects the same mod put inside its startup objects — a clicker's coins no longer
  pile up — while objects players or other mods own are moved out first (H1).
- **A mod stuck in a budget loop froze the game eight times, and again on the next start.** Two budget trips in a row
  (no clean call or frame between them) quarantine the mod and mark its stored package `Active = false` with
  `SuspendedAfterBudgetTrips`, which the world package keeps (H4), so neither a restart nor a world restore starts
  it; a load, a reload or the Hub's **Enable** clears it. Ordinary errors still quarantine at 8.
- **A host composed without `LuaCsModRuntimeFactory`'s teardown kept zombie loops after a reload.** The factory now
  wires the reload and unload teardown (threads, connections, tweens, the mod's instances) itself; the installer's
  duplicate wiring is gone (H5).
- **A load order past 2^53 saturated every later first load (C2-08).** `LuaModManifest.LoadOrder` is recorded from 1
  to 2^53 (`MaximumLoadOrder`); a larger stored value reads as unordered and is skipped when the next one is stamped,
  a world package that carries one is refused on read, a first load while the store cannot be listed stamps no
  order, and a capture from a store that cannot be listed fails instead of saving the world without its mods.

### Added

- **The world a player confirms reopens on the next start (W3.5).** `ConfirmManualLoadAsync(requestId, true)`
  records the confirmed package as the durable startup selection: `FileRbxWorldPackageStore` now also implements
  `IRbxWorldStartupStore` with a startup area `Saves/Startup/[Stores/<storeId>/]` of create-once `<N>.world`,
  `<N>.default` and informational `<N>.json` entries (the highest `N` wins), written through the same durability
  check (`CoreAiWebGlPersistence.SyncAsync` by default; `false` is a failure and keeps the previous selection) and
  serialized with the autosave ring. `RbxWorldRuntimeSessionController` implements `IRbxWorldStartupSelection`
  (`RestoreStartupSelectionAsync`, `ClearStartupSelectionAsync`, `ReadStartupSelectionAsync`), deliberately not part
  of `IRbxWorldRuntimeService`, so no AI tool reaches it. `RbxWorldLoadResult` gained `StartupSelectionPersisted` /
  `StartupSelectionError`. At boot the composition restores the selection through the same staged swap (no
  `load_world-pre` autosave) and falls back to the default world, with a diagnostic, on any failure. The Hub **World
  Loads** page shows "Opens on start: …" and a **Start with the default world next time** button, and its
  Confirm tooltip and outcome line say whether the world will reopen. `save_world` and a raw `LoadConfirmedAsync`
  never change the selection.
- `CoreAiModsInstaller.RegisterCoreAiMods(worldPackageStore: …)` — inject the world package store (tests no longer
  write into the real `persistentDataPath`); `RbxWorldPackageRestoreOptions.HostActorId`;
  `InstanceTreeSerializer.Restore(snapshot, registry, hostActorId)`; `RbxWorldPackageDiagnostic.Member` (the old
  constructor is kept); `RbxWorldLoadRefusedException` with `invalid_package` / `network_sessions_active` statuses.
- `ModScheduler.HostFaulted`, `ThreadResumeSucceeded`, `ConfigureSignalBudget(perOwner, queued)`,
  `DefaultMaxSignalInvocationsPerOwner` (16,384), `DefaultMaxQueuedSignalInvocations` (65,536), the
  `IRbxScriptThreadTerminalFault` capability, and `RbxScriptConnection.OwnerModId`.
- `LuaCsCoroutineHandle.UnlimitedLifetimeSteps`, `DefaultMaxAllocatedBytesPerResume`, `HasLifetimeCap`,
  `MaxAllocatedBytes` and a `maxAllocatedBytes` constructor/`Create` parameter; `LuaCsGuardTripKind.LifetimeSteps`.
- `LuaCsModRuntime`: the `emergencyMaxRegisteredInstances` constructor parameter, `EmergencyRegisteredInstanceCeiling`,
  `DefaultEmergencyMaxRegisteredInstances`, `WebGlEmergencyMaxRegisteredInstances` (4,032),
  `UnchargedWorldSkeletonAllowance` (64) and `MaxDistinctHostFaultsLogged` (64).
- `RbxInstance.Changed`, `NotifyPropertyChanged`, `MaxNameLength`; `ReplicationApplier.BeginResync(worldSequence)`;
  `ReplicationDirtySet.DeltasFor(ReplicationStream)`.
- `INetworkBridge.IsServerClockSynchronized` and `INetworkBridge.DisconnectActor(actorId, message)` (default interface
  members, so existing bridges compile unchanged; the world-session staging wrapper forwards both);
  `NullNetworkBridge.MaxPayloadBytesFor(reliability)` and `UnreliablePayloadCeilingBytes`;
  `RbxPlayers.KickPlayer(player, reason, message)` and `MaxKickMessageBytes` (1,024).
- `IInstanceRegistrationAdmission`, `InstanceRegistry.AddRegistrationAdmission`/`RemoveRegistrationAdmission`/
  `RegistrationAdmissionCount`; `AttributeContract.ValidateNewName`.
- `LuaCsRbxApiBindings.ActorModsDisconnected`, `AttachModLog(ILuaLogService)` and `LocalPlayerActorId` (the local
  player a click belongs to; unset, the pump uses the player the camera follows, or the only player).
- `LuaCsHostFunctionException` (with `HostException`), `IScriptHostFailure`, `ScriptExecutionErrors.NextCause`;
  `RbxError.TryParse`.
- **`CoreAiMirrorNetworkBridgeProvider.AttachWorld(Func<LuaCsRbxApiBindings>)`** — attaches the world the function
  returns at each admission and makes the session host that world's `Players.IdentitySource` (checked every frame and
  before every admission, so a world loaded later is wired too; an identity source the host already set is kept).
  The delegate overload remains for custom compositions. Paired with the world-side rule that a server world without
  an identity source refuses a transport-admitted actor (Security, above), the manual
  `Players.IdentitySource = provider.SessionHost` step is no longer needed.
- Mirror counters: `MirrorNetworkBridge.MalformedPacketsDropped`, `UnroutablePacketsDropped`, `LocalDeliveries`,
  `StaleResponsesDropped`, `OversizeResponsesFailed`, `SupersededConnections`, `CodecPayloadCeilingBytes`,
  `UnreliablePayloadCeilingBytes`, `MaxRequestPayloadBytes`, `MaxPayloadBytesFor(reliability)`;
  `CoreAiMirrorAuthenticator.IgnoredAdmissionRequests`, `AdmissionTimeouts`, `AdmissionTimeoutSeconds`;
  `CoreAiMirrorSessionHost.SupersededSessions`.
- Mirror (`com.neoxider.coreaimirror`): `MirrorNetworkBridge.Pump()` — the per-frame call the scene provider makes and
  a custom composition must make too (`PumpTimeouts()` alone performs no owed drops, readiness deadlines, clock anchors
  or acknowledgements) — `PerformOwedDropsNow()`, `DisconnectActor(actorId, message)`,
  `BindConnection(connectionId, peer, awaitClientReady)`, `IsServerClockSynchronized`, `LastDisconnectNotice`,
  `DisconnectNoticeReceived` and a `wallClock` constructor parameter (the `IRbxClockSource` server time is measured
  against; a world with its own clock source builds its bridge with that same clock); the counters
  `ReadyAcknowledgements`, `PacketsHeldUntilReady`, `NotReadyPacketsDropped`, `ReadinessTimeouts`,
  `ClockAnchorsSent`, `ClockAnchorsReceived`, `DisconnectNoticesSent`, `SelfKicks`; the constants
  `ReadinessTimeoutSeconds`, `MaxHeldMessagesPerJoiningConnection`, `MaxHeldBytesPerJoiningConnection`,
  `ReadyAcknowledgementRetrySeconds`, `ClockAnchorIntervalSeconds`, `ClockStepThresholdSeconds`,
  `DefaultKickMessage`, `SupersededNoticeMessage`, `MaxNoticeMessageBytes`; the messages `CoreAiClientReadyMessage`,
  `CoreAiServerClockMessage`, `CoreAiDisconnectNoticeMessage` and `CoreAiDisconnectNoticeKind`.
- Audit round 1: `LuaCsSecureEnvironment.MaxCCallDepth` (200), `CStackOverflowMessage` and
  `SchedulerThreadResumeRefusal`; `RbxWorldPackageFormatLimitException`; `RbxWorldLoadResult.Status`;
  `RbxWorldPackageNames.SessionUnavailableStatus` and `DescribeSessionUnavailable`;
  `FileRbxWorldPackageStore.DefaultMaximumManualSlots`, `DefaultMaximumManualSlotBytes` and the
  `maximumManualSlots`/`maximumManualSlotBytes` constructor parameters; `InstanceTagStore.MaxTagLength` and
  `ValidateNewTag`; `RbxHumanoid.MoveDirectionResolution`; the `RbxServerClockReader` delegate and
  `INetworkBridge.IsServerClockHeld`, `AttachServerClock` and `DetachServerClock` (default interface members, so
  existing bridges compile unchanged; the world-session staging wrapper forwards them, B1-01).
- Mirror (`com.neoxider.coreaimirror`), audit round 1: `CoreAiServerClockMessage.HeldAheadOfWallSeconds`;
  `MirrorNetworkBridge.IsServerClockHeld`, `AttachServerClock`, `DetachServerClock` and the counters
  `UnadmittedSendsDropped`, `WorldReleasedConnections`, `ClockStepAnchorsSent`, `ClockAnchorsSetAside`;
  `CoreAiMirrorSessionHost.HostModeConnectionsRefused` and an optional `log` constructor parameter (where a refused
  host-mode connection is reported; a Unity error by default).
- Audit round 2: `LuaModManifest.LoadOrder` and `LuaModManifest.NextLoadOrder(store)` (the shared rule for host
  tools that write manifests). Mirror: `MirrorNetworkBridge.MaxHeldSendsUntilAdmitted` (256),
  `MaxHeldBytesUntilAdmitted` (256 KiB) and the counters `SendsHeldUntilAdmitted` and `AdmissionHoldOverflowDrops`;
  `AdmittedActorId` now answers for the live connection only.
- **Reload modes (owner decision: both modes, clean by default).** `ModReloadMode` (`CleanStartupObjects`, the
  default everywhere; `KeepObjects`, the old hot reload), `ModReloadReport` (`CleanedObjects`, `KeptObjects`,
  `RescuedObjects`, `Describe()`), and `ILuaModRuntime.ReloadMod(caller, id, code, ModReloadMode)`, whose default
  body runs the mode-less reload and answers null (a wrapper must forward it, or the mode is lost). A run's startup
  objects are the instances its main chunk registered up to its first yield that the mod still owns
  (`Docs/CoreAIMods/mod-system.md` §5c). `manage_mods reload` takes an optional `keep_objects` (the MCP
  `manage_mods` forwards it) and reports the mode and what it cleaned. Hub: `IHubModService.SaveOrReload(id, code,
  ModReloadMode)` returning `HubModSaveResult`, `IHubModService.NewModTemplate`, `HubModTemplates` (a
  `Heartbeat`/`task.wait` template when the Rbx API is wired, `hooks_every` otherwise),
  `HubModRecord.SuspendedAfterBudgetTrips`, and a **Keep objects on Save & run** toggle stored under the PlayerPrefs
  key `CoreAI.Hub.Mods.KeepObjectsOnSave` (`PlayerPrefsHubModEditorPreferences.KeepObjectsOnSaveKey`; a host with
  its own settings store supplies an `IHubModEditorPreferences`); the Save & run status line says what the reload
  cleaned.
- Crash-loop protection: `LuaCsModRuntime.MaxBudgetTripsBeforeQuarantine`, `DefaultMaxBudgetTripsBeforeQuarantine`
  (2), the `maxBudgetTripsBeforeQuarantine` constructor parameter and
  `LuaCsModStackOptions.MaxBudgetTripsBeforeQuarantine`; `LuaModManifest.SuspendedAfterBudgetTrips` (omitted from
  JSON when false).
- Audit rounds 2 and 3: `ModScheduler.ConfigureInducedThreadBudget(perSender, allSenders, deferredPerSender,
  deferredAllSenders)`, `DefaultMaxInducedThreadsPerSender` (128), `DefaultInducedThreadsHostReserve` (64),
  `DefaultMaxDeferredListenerInvocationsPerSender` (256), `DefaultMaxDeferredListenerInvocationsAllSenders` (4,096)
  and the matching `MaxInducedThreadsPerSender`, `MaxInducedThreadsAllSenders`,
  `MaxDeferredListenerInvocationsPerSender`, `MaxDeferredListenerInvocationsAllSenders`;
  `LuaCsSecureEnvironment.LightCallLevels` (1) and `HeavyCallLevels` (2) (`MaxCCallDepth` is 128 now);
  `LuaStepBudgetException`, `LuaCsExecutionGuard.StepBudgetTripMarker` and `IsStepBudgetTrip(exception)` (a step
  trip told by type, like `IsMemoryBudgetTrip`);
  `IStartupAwareWorldMutationGate` (public; `ConfirmedWorldMutationGate` implements it),
  `RbxWorldRuntimeSessionController.StartupRefreshInterval`, `DefaultStartupRefreshInterval` (5 s) and
  `StartupSelectionNote`; `ILuaModSourceAdmission` is public; `LuaModManifest.MaximumLoadOrder` (2^53) and
  `IsRecordedLoadOrder`.

### Changed

- **Behaviour changes a mod may notice:** `task.cancel` on a finished thread no longer raises; a known Roblox class
  or service raises `NOT_IMPLEMENTED` instead of `BAD_ARGUMENT`/`UNKNOWN_SERVICE`; `GetPropertyChangedSignal`
  refuses a name that is not a property of the class (narrowed after the audit round, below); `CanCollide = false`
  parts fire `Touched` and are hit by raycasts; parts outside the Workspace are inactive; a mod without `WorldEdit`
  can no longer `TakeDamage`, tween or schedule Debris, and no mod can do so to another actor's instances; the
  one-off `execute_lua` surface refuses signal connections; names are truncated at 100 characters; more than 256
  attributes or tags, and trees deeper than 2,048 levels, are refused; NaN and ±Infinity travel as bare numbers on
  the remote wire (MP-17; the decoder always read them that way); the quarantine streak counts faulting frames.
  Later in the same waves: `task.*` accepts a task handle back; a native `coroutine.yield` outside a task, and a
  wait inside `coroutine.create`, is `CONTEXT_VIOLATION`; an `UnreliableRemoteEvent` over 1,000 bytes is refused in
  solo too; `CollectionService`'s tag globals ignore holders outside the DataModel; `MouseClick` passes the player;
  a character is not archivable; a new non-ASCII attribute name is refused; a read-only script sees an `Instance`
  global whose `Instance.new` raises the capability error; a disconnected actor's mods are unloaded; a load whose
  chunk kicks its own actor fails; a client's `GetServerTimeNow` is the local clock until its first synchronization;
  and every error a script receives is one line. After the first audit round: a budget trip can no longer be caught
  by `pcall`/`xpcall`; `GetPropertyChangedSignal` accepts every name except an event, a method, a near miss of a
  known property and a name over 100 characters (a real unmodelled property gets a signal that never fires); a new
  tag is at most 100 characters; a world holds at most 256 distinct mod sources; an instance quota refusal is
  `BUDGET_EXCEEDED`; a mod-API argument error reads `bad argument #n to 'fn' (x expected, got y)`; `task.*` threads
  started by a remote-started handler count against the sender; `os.time(t)` before 1970 is `nil`; a client sends no
  remote before its admission; `coroutine.resume` refuses a task, signal-handler or main-chunk thread; and library
  calls back into Lua count against a nesting cap. After the second and third audit rounds: a client holds its
  reliable remotes until its admission and sends them right after it (unreliable ones are still dropped); mods
  restart and restore in their load order; a string parameter or property of either surface takes a number as
  `tostring` gives it, a number one a numeric string, an Enum one the item's Name or Value, and an integer one
  truncates (the mod-core ones used to round), while `Random.new({})` is `BAD_ARGUMENT` and `inst[5]` finds the
  child `"5"`; `FindFirstChild(name, 1)`, `GenerateGUID(0)` and `PostAsync(…, 1)` are refused; `IntValue` refuses
  values outside [-2^63, 2^63); `warn`, `pcall` and `xpcall` count towards the C-call cap, which is 128 weighted
  levels per chain of nested runs (63 nested `table.sort` or `tostring` levels, 128 `pcall`s) instead of 200 per
  channel, with the text `more than 128 levels of nested calls`; a raw coroutine inside a task thread is held to
  that thread's remaining 10,000 steps / 500 ms (it had its own 500,000 / 1 s), a spawned child that exhausts a lent
  allowance also ends its spawner, and a memory-heavy immediate `task.spawn` in a main chunk can fail the load; the
  sandbox's own lines start with `sandbox: `, the guard's trip lines included; a yield through `tostring`, `print`,
  `warn`, `table.sort`, `pairs` or `ipairs` is refused like one through `string.format`; a `mods_call` export is
  held to what its caller has left and a runaway export ends its caller; a signal listener started by a client's
  remote waits for that client's induced budget instead of running at once or being dropped, and `Once` is used up
  only when its handler starts; a `RemoteFunction` caller reads a fixed line for a stopped callback and the error
  value for a failed one; a reload removes the previous run's startup objects unless `KeepObjects` is chosen, and a
  failed reload destroys what its chunk built; two budget trips in a row suspend a mod; Luau or plain Lua nested
  past 200 levels is a `syntax error:`.
- **Breaking for hosts that implement the interfaces themselves:** `IHubModService` gained
  `SaveOrReload(id, code, ModReloadMode)` and `NewModTemplate` without default bodies, so an external
  implementation must add them; `ILuaModRuntime.ReloadMod(caller, id, code, ModReloadMode)` has a default body, so
  a wrapper compiles unchanged but turns every reload into a clean one until it forwards the member; a custom
  `ILuaModSourceStore` should throw from `List` when it cannot be listed (an empty answer now means "no mods") and
  may throw from `Save` to refuse a new mod (`ILuaModSourceStore.cs`). A host that wired its own reload/unload
  teardown next to `LuaCsModRuntimeFactory` should drop it: the factory wires it now, and a second wiring tears
  down twice.
- **Breaking wire change (Mirror).** The readiness, clock and notice messages are new and the clock anchor gained
  `HeldAheadOfWallSeconds`, so server and client must run the same CoreAI version. A missing message fails loudly
  with Mirror's default `exceptionsDisconnect`: an older server has no handler for `CoreAiClientReadyMessage` and
  Mirror disconnects a newer client right after admission; an older client never acknowledges readiness and a newer
  server drops it at the 10 s deadline, with a log line naming the cause. An added field is not detected: the older
  reader throws inside Mirror's handler, which disconnects only with `exceptionsDisconnect` on and otherwise loses
  that one message. Nothing on the wire negotiates the version.
- **The "Rbx API" skill** describes all of the above (signals, budgets, datatypes, Enum, instances, tweens, Debris,
  part writes, `CanCollide`, Humanoid, errors) and lists the 42 service registrations instead of "13". The error
  section now documents the `[mod:<id> script:main.lua line:N]` prefix it used to deny. It also covers task handles
  and native `coroutine.yield`, the clocks, `typeof`/`warn` and the loud global stubs, the 1,000-byte unreliable
  ceiling, `ClickDetector`, the tag globals, `Humanoid:Clone`, the non-archivable character,
  `Player:Kick(message)`, new attribute names, and that a player's mods leave with the player. After the first
  audit round it also states that a budget cut cannot be caught by `pcall`/`xpcall`, the `GetPropertyChangedSignal`
  near-miss rule, `os.time(t)` returning `nil` before 1970 and the client clock hold, the `coroutine.resume` refusal
  of task threads (use `task.spawn(t)`), the library call cap, the instance quota's `BUDGET_EXCEEDED`, the
  100-character tag rule, readable removal handlers and the Lua-style `bad argument` errors of the mod-core
  functions. After the second audit round it says that the mod-core string parameters take a number as `tostring`
  writes it (a boolean or a table is refused), and that an unmodelled property's never-firing signal is the same
  signal for a name and is disconnected by `Destroy()`. After the third round it states the coercion rule of both
  surfaces (numbers ↔ numeric strings, integer truncation, strict booleans, Enum Name/Value on instance members,
  `Part.Anchored expects a boolean, got string` as the wrong-type example, `Kick(42)` sending `"42"`), the
  128-level weighted C-call cap and the nested-run budget, the reload rule with `keep_objects`, the two-trip
  suspension, and the 200-level Luau nesting limit; after round 3's sandbox fixes, that a yield is refused inside
  a `__tostring`, a sort comparator, a `__pairs`/`__ipairs` metamethod, `__index` or a gsub function; `RbxApi.txt`
  and `BuiltInRbxApiSkillText.cs` stay byte-identical.

## [7.46.0] - 2026-09-24

### Fixed

- **No more silent cuts on the way to the model or a store.** The places found in an audit of every package that shorten
  text before it reaches an LLM or a durable store now leave a marker that names the count and log the cut with its
  numbers (what, total, limit, dropped). The shared shape is `…[+N chars]` (`TruncationMarker`), the same idea as the
  tool-result marker `ToolExecutionPolicy` already used. Log previews (text cut only for a log line) and on-screen
  previews stay as they were. Pinned by the tests listed in `com.neoxider.coreaiunity`.
    - **Rolling-summary bullets.** A folded message longer than 280 chars ended in a bare `...`, indistinguishable from
      the
      speaker's own ellipsis, and nothing was logged. New bullets end in `…[+N chars]`, and each fold writes ONE Info
      line
      with the aggregate numbers (`Folded X message(s) … Y bullet(s) clipped to 280 chars: T chars total -> K kept, D
    dropped.`) - in the deterministic manager and in the LLM-assisted bullet fallback. The legacy probes still format
      the old way, so summaries persisted before this release keep their fold point.
    - **LLM-assisted compaction.** Lines over `MaxPerMessageChars` carry `…[+N chars]`. A compacted summary over
      `MaxSummaryChars` is clipped with the marker counted against the limit and logged as a Warning. The explicit
      `MaxRolledSummaryTokens` cap now reports `SummaryTokensDropped` on the snapshot as the deterministic manager
      already
      did, so the orchestrator logs it, and it fits the kept suffix one token short of the cap like the deterministic
      manager: fitted to the cap itself, the ellipsis left the stored summary one token over, and it was cut and
      reported
      again on every later turn.
    - **Compaction payload over `MaxPayloadChars` no longer loses messages.** The payload used to be cut at the end: the
      later dialogue lines and the closing instruction never reached the compactor, while the fold marker declared all
      of
      them retold, so a bounded store could evict them for good. Whole lines are now added while they fit, the
      instruction
      always closes the payload, the fold marker stops at the last line the compactor received, and the rest is folded
      by
      the next compaction. A Warning names how many messages were deferred (they are not in that turn's prompt). A first
      line longer than the whole payload budget is sent clipped to fit, with its count and a Warning, so compaction
      still
      advances by one message.
    - **Prompt history window.** `AiOrchestrator` logs one line per turn when stored messages do not reach the model
      verbatim, with the reason: pruned (superseded tool results, exact duplicates - Info), folded into the rolling
      summary (Info), or left out by the window / budget with nothing retelling them (Warning). With summarization off
      the store
      applies `MaxChatHistoryMessages` itself; the orchestrator now reads one extra message, sends the cap, and warns
      `≥1 older message(s) not sent (MaxChatHistoryMessages=N)` - a Warning the first time per role and cap, Info after
      that. Messages the compactor deferred are reported as deferred, not as folded.
      `ConversationContextSnapshot.PrunedMessageCount` and `DeferredFoldMessageCount` are new.
    - **Summary request budget.** The existing warning named only the request reserve even when the context manager's
      own cap did the cutting; it now splits the drop between the two and states the tokens sent.
    - **Tool results stored in history.** A `Full` detail over 2000 chars is cut head + tail with
      `...[truncated N chars]...` (was count-less); compact lines use `…[+N chars]` (240 chars). One Info line per
      stored
      block with the totals. `AiOrchestrator.ExtractToolTraceMessage` keeps its pre-7.46.0 contract - a JSON
      `message`/`error` whole, plain text clipped to 240 - with the marker on the plain-text clip, and the tool-only
      reply
      logs a clip.
    - **Chat failure text** shown to the user is clipped at 400 chars with the marker; the log line carries the text up
      to 8000 chars (marked beyond that).
    - **Prompt building blocks.** Lua repair error / failed code (`AiPromptComposer`, 500 / 1200) carry the marker and
      log each cut. Stored Lua / data snapshots in `LuaScriptVersionPromptFormatter` (6000),
      `DataOverlayVersionPromptFormatter` (8000) and `MutationStatePromptFormatter` (5000) end in `…[+N chars]` on its
      own line inside the fence (was `\n...`). Tool descriptions in the tool contract (`AiToolContractPromptFormatter`,
        500) and parameter schemas in retry hints (`ToolExecutionPolicy.CompactSchema`, 1200) carry the marker too. The
             marker depends only on the clipped text, so the cacheable prefix stays byte-identical from turn to turn;
             these
             repeating cuts are logged once per distinct input (`TruncationMarker.LogOnce`, keyed by tool / snapshot and
             length;
             reset at `SubsystemRegistration` so a session with Domain Reload disabled logs again).
    - **Tool-loop replies.** The "tool calls in a row failed" reply (`ToolExecutionPolicy`, 200 chars of the last
      failure)
      and the response-length cap in `SmartToolCallingChatClient` (`MaxResponseChars`) name the dropped count and log
      it.
    - **Lua mods (`com.neoxider.coreaimods`).** `manage_mods get_source` (16 000 chars) ends in `--[[ …[+N chars] ]]`
      and
      logs the cut; revision previews in `versions` use the marker; Lua result summaries and error text in
      `LuaCsGameToolExecutor` / `LuaCsAiEnvelopeProcessor` use the marker (was ` ...(truncated)`) and log each cut.
    - Every clip keeps surrogate pairs whole, including the existing `MaxToolResultChars` tool-result cut and the kept
      suffix of `ConversationRolledSummaryLimiter`.
- `ICoreAiChatOptions.MaxMessageLength` is documented: it bounds typed input only (see `com.neoxider.coreaiunity`).

## [7.45.0] - 2026-09-24

### Security

- **A host Lua binding could be handed a capability tier the host withheld.**
  `LuaCsModStackOptions.AdditionalGameplayBindings`
  — the seam a scene uses to register its own Lua functions — received the tiers the SCRIPT ASKED FOR, while the
  built-in surface next to it registered `host ceiling & request`. A mod whose manifest said `capabilities: All, Full`
  under a composition without `enableFullLuaAccess` therefore handed the `Full` bit to every host extension that
  gates privileged APIs on it, and the one-off `execute_lua` path passed `OneOffCapabilities` without applying the
  ceiling at all. The seam now always receives the effective set, computed in one place
  (`LuaCsGameplayBindings.EffectiveCapabilities`): the ceiling intersected with the request for a persistent mod, and
  the ceiling intersected with the one-off tier for `execute_lua` (all three actor/envelope registrations included).
  The built-in surface was never affected — it withheld those APIs correctly.

### Fixed

- **`call_skill_tool` refuses a type-mismatched argument BEFORE binding.** `{"accepted": "yes"}` for a `bool` used to
  fail inside MEAI's binder — the same failure 7.44.2 fixed for a MISSING argument: a bare binder message, and a call
  the policy had to treat as possibly executed, so the turn could not retry. `TryResolveInvocation` now runs the same
  structural preflight as the direct path (`LlmToolArgumentPreflight`) against the binder that will actually bind, and
  the refusal names the tool, the argument, the expected parameters and says the tool was NOT executed. An enum name
  and a JSON object argument still bind exactly as MEAI binds them.
- **A missing required argument is refused from the bound function's own schema too.** `ValidateRequiredArguments` read
  only the tool's metadata schema, so a tool publishing `{}` (a multi-function wrapper, or a tool that never declared
  one) let a missing argument reach the binder and fail inside the invocation. Required names are now the union of the
  metadata schema and `AIFunction.JsonSchema`; the retry hint falls back to the function schema.
- **Multi-function tool wrappers are callable again.** Since the fail-closed name repair in 5.6.0, a call to a function
  of an `IAIFunctionsLlmTool` (`camera_look`, `camera_list`, `screenshot`, `find_objects`, `get_hierarchy`,
  `get_transform`, `set_transform`, `capture_camera`) was refused before execution with
  `Unknown tool 'camera_look'. Available tools: [camera]` — the provider is offered the functions, the policy knew only
  the wrapper. `ToolExecutionPolicy` now resolves every callable function name to its wrapper (built once per policy),
  so those calls run, under the wrapper's `ToolTimeoutMsOverride` / `EndsTurn` / `IsMutating` / `AllowDuplicates`, with
  the existing casing repair and ambiguity rule. The "Available tools" list in the prompt and in refusals, the
  text-shaped call extraction and the stripping of a leaked text call all use the same names.
- **`AiTaskRequest.AllowedToolNames` understands wrapper function names.** Allowing `camera_look` used to drop the whole
  `camera` wrapper; it now keeps the wrapper narrowed to the allowed functions, while the wrapper's own name still
  allows all of them.
- **A failure reported after the caller cancelled is the caller's cancellation, everywhere.** `LlmCancellation.Classify`
  said so for a thrown fault, but `ClassifyCode` rewrote only `Timeout`, so a failed result or terminal chunk kept its
  own code and the same user Stop was reported two ways — and a non-`OperationCanceledException` fault raced by a Stop
  was still classified `None` and surfaced as a provider error. Both now follow one rule: once the caller's token is
  cancelled, any fault and any failure code is `Cancelled` (`"cancelled"` text), for the user-facing code, the
  completion metric and the circuit breaker alike. Endpoint health is the documented exception — see
  `com.neoxider.coreaiunity`.
- **`CircuitBreakerLlmClientDecorator` no longer counts a cancelled turn as a backend failure.** A `Timeout` or
  `ProviderError` chunk, or a typed/untyped throw, arriving after the caller cancelled was recorded as a failure and
  could open the breaker on a backend nobody was waiting for; the half-open probe slot is released instead. Transport
  timeouts with the caller alive (typed `LlmClientException(Timeout)`) still count.
- **`DeadlineCancellation` is recorded for a library timeout however it arrived.** The default pipeline's
  `TimeoutLlmClientDecorator` yields a `Timeout` CHUNK on the streaming path and throws only on the other one, so the
  same dead backend produced two different metrics — the chunk counted as `ProviderFailure`. Stream open and the pump
  loop now agree. A library timeout that the caller's own Stop had already raced is attributed to the caller.
- **Decorators no longer mutate a result the inner client returned.** `TimeoutLlmClientDecorator` (non-streaming) and
  `AiOrchestrator.NormalizeTaskFailure` rewrote `ErrorCode`/`Error` in place on an instance an inner client may reuse
  or cache; they now return a `WithError` copy. A `Cancelled` result rewritten to `Timeout` also carries the
  "LLM request timed out." text, matching the streaming path.
- **The role history is read once per request.** The resend-of-an-unanswered-turn rule added a second
  `GetChatHistory(roleId, 1)` on every request — on `FileAgentMemoryStore` a synchronous gate wait on the Unity main
  thread behind any in-flight append. The decision now comes from the same read that builds the prompt, and is still
  made once and consumed by both the prompt and the teardown append. The one-message read remains only for teardown
  paths that never built a request.
- **The world-package tools refuse an invalid name as a tool result, not an exception.** `save_world`, `load_world` and
  `load_autosave` passed the name straight to the store, which threw `ArgumentException` from inside the tool body —
  traced "native", so the turn could not retry. They now validate first (blank or whitespace, 1-64 characters of
  letters, digits, `-` and `_`, no reserved Windows device name; autosaves: exactly one `.world` file name without a
  path) and return `success:false` with an actionable `error` (`status:"invalid_argument"` for the load tools) without
  calling the service. `FileRbxWorldPackageStore` still throws the same messages for direct callers.
- **The "Rbx API" skill listed neither `Humanoid` nor `Backpack`** among the classes `Instance.new` can create, although
  `ClassCatalog` marks them creatable — the section closes with "any other name errors", so the omission read as a ban.

### Changed

- `LlmCancellation` gained `WrapAsCancellation` (raise the caller's cancellation with the fault attached),
  `FindClientException` (the typed refusal behind such a cancellation) and `CancelledErrorText`;
  `LlmCompletionResult.WithError` / `LlmStreamChunk.WithError` are the copy-on-write rewrites every layer now uses.
  `ClassifyCode` applies the rule above — **behaviour change** for a host that read a provider code off a result whose
  caller had already cancelled.
- `LlmToolRequiredArguments` moved to its own file and `ToolExecutionPolicy`'s structural preflight became the shared
  `LlmToolArgumentPreflight`; a `SkillToolDescriptor` parses its schema once, and a wrapper's callable function names
  are built once per wrapper instance instead of on every prompt, policy and allowlist pass (an `IAIFunctionsLlmTool`
  must therefore keep a fixed function set per instance — now documented, as is the allowlist proxy that forwards only
  the `ILlmTool` members).

## [7.44.2] - 2026-09-17

### Fixed

- **`call_skill_tool` now rejects a call with a missing required parameter BEFORE binding, with an
  actionable message.** Before, the call reached MEAI, which threw `The arguments dictionary is missing a
  value for the required parameter 'x'` from inside the invocation boundary: the model saw a bare binder
  message (no tool name, no expected parameters, nothing about the key it sent instead), and the policy had
  to treat the call as possibly executed. Observed in production: a model sent `comment` instead of `reason`
  and the turn ran out of time instead of retrying. `CallSkillToolLlmTool` now checks the target's schema in
  `TryResolveInvocation` (`SkillSetToolResolver.DescribeMissingRequiredArguments`) and returns
  `Tool 'x' is missing required argument(s): … Unknown argument(s) ignored: … Expected parameters: name
  (type, required|optional), … The tool was NOT executed. Retry call_skill_tool …`. Through
  `ToolExecutionPolicy` it surfaces as a `schema-validation` failure. Unknown keys alone are still ignored;
  an unreadable schema disables the check.
- **Delegated refusals are visible in the call log.** When `ToolExecutionPolicy` refuses a resolved proxy
  call before binding (missing required argument, unknown skill tool, malformed `arguments_json`), it now
  writes the same `[ToolPolicy] … rejected` warning and `[ToolCall] … status=FAIL` line as the direct
  schema-validation path. Before, such refusals left only a trace entry.

### Changed

- **One rule for "a required argument is missing" on both tool paths** (`LlmToolRequiredArguments`, used by
  `ToolExecutionPolicy` and `call_skill_tool`): missing means the key is absent or its value is `null` /
  JSON `null` / undefined. **Behaviour changes:**
    - `call_skill_tool`: a required parameter sent as JSON `null` is now refused before binding. Before, the
      `null` reached the delegate (a `string` parameter received `null`).
    - Direct tool calls: an empty or whitespace-only string for a required parameter is now a PRESENT value
      and reaches the tool. Before, `ToolExecutionPolicy` refused it as missing while `call_skill_tool`
      accepted it. Tools give `""` a meaning ("the current item"); a tool that must reject an empty value has
      to check it itself. The built-in `execute_lua` (`LuaTool`, `com.neoxider.coreaimods`) now does:
      whitespace-only Lua code is refused with `Lua code is required` and never reaches the executor (it used to check
      only for an empty string); covered by `LuaToolEditModeTests`.
- **`call_skill_tool` description** no longer demands `read_skill` unconditionally: read the skill first
  unless the request already gives the exact tool name and argument keys. A host that hands the model the
  exact call shape (a check request, a card result) no longer pays an extra round for `read_skill`.

## [7.44.1] - 2026-09-17

### Fixed

- No core changes. Lockstep release for the `com.neoxider.coreaiunity` fix: destroying `CoreAiChatPanel`
  mid-turn raised `ObjectDisposedException` instead of reporting a cancellation (see that changelog).

## [7.44.0] - 2026-09-17

### Added

- **`LlmCancellation`** - the one rule for telling a library timeout from a cancellation:
  `Classify(exception, callerToken)`, `ClassifyCode(code, callerToken)`, `IsTimeout`, `IsCancellation`,
  `FindTimeout`. A cancelled caller token wins over everything; `LlmOperationTimeoutException` (also inside
  an `AggregateException`) is `Timeout`; any other `OperationCanceledException` is `Cancelled`. The
  `InnerException` chain is walked only when the caller's token is cancelled. `Classify` / `ClassifyCode`
  overloads with a separate `deadlineToken` report a host deadline that fired while the caller was alive as
  `Timeout`. `QueuedAiOrchestrator` now uses this rule instead of its private copies.

### Fixed

- **A resend of a cancelled turn was stored and sent twice.** Every terminal path records the learner's
  message (the 7.41.0 rule), a caller cancellation included. A host that cancelled a service turn and
  re-submitted the same payload therefore got the message twice in the role history and sent it twice to
  the model - once as history, once as the live payload (observed in production with a help request).
  `AiOrchestrator` now treats a history that already ends with a byte-identical `user` message as this
  very turn: nothing is appended, and the copy is left out of the request's history. A user message at the
  tail is unanswered by construction, so the rule needs no marker and survives a reload; an identical
  message after an answer, or a different message after a cancelled one, is recorded as before. The
  decision is made once per request from the raw store tail and shared by the prompt and the teardown
  append, so pruning a tool message out of the prompt cannot make the two disagree. A turn with
  attachments is never collapsed (history keeps only a name/type/size descriptor, so two different
  images can describe identically). A failed read of the tail never blocks the append. Rolling the record back on cancel
  was rejected: it would
  reopen the 7.41.0 hole where the question stayed on screen and the model never learned it was asked.
- **A library timeout thrown inside a stream was reported as `Cancelled`.** `AiOrchestrator`'s streaming
  loop labelled every `OperationCanceledException` from the provider `Cancelled`, so the chat could not tell
  a dead backend from a stopped turn. It now classifies through `LlmCancellation`: the terminal chunk says
  `Timeout` (and the completion metric `DeadlineCancellation`, both when the stream fails to open and
  when it fails mid-way) unless the caller had cancelled.
- **A retry could start after the caller had cancelled.** `LoggingLlmClientDecorator` relied on the
  host-provided delay to observe the token before retrying a rate-limited or unavailable backend; it now
  checks the caller's token itself before every retry.

### Upgrade notes

- A custom `IAgentMemoryStore` must return the **latest** messages, oldest first, for
  `GetChatHistory(roleId, n)` (now stated in the XML doc); the orchestrator reads `n = 1` before recording a
  user turn.
- Hosts that re-submit a turn after cancelling it no longer need to deduplicate the history themselves.

## [7.43.0] - 2026-09-16

### Added

- **`INetworkBridge.DisconnectActor(actorId)`** - the transport half of a kick: it ends one admitted
  actor's connection from the server side. It has an empty default body, so an existing third-party
  bridge still compiles; the null/loopback bridge validates the id and has nothing to close, the
  staging wrapper queues it in order with `UnregisterActor`, and the Mirror bridge runs the peer's
  teardown as `ServerClosed` and drops the socket.
- **`MirrorNetworkBridge.UnsentPacketsDropped`** - counts client sends dropped because the client had
  no connection to send them on.

### Fixed

- **A world that failed on admission left a Mirror peer half-authenticated.** The provider's accept
  listener is added in the mods scope's `Awake`, the `NetworkManager`'s at `StartServer`, and a
  `UnityEvent` runs them in that order - so a synchronous failure inside the world's admission (the
  registry refusing the actor, the Player's setup throwing), rethrown by the session host, escaped the
  event before Mirror's own listener could mark the connection authenticated. The client already held
  `Admitted = true`, the admission record was already released, and the connection sat there as a peer
  nothing could ever admit. The provider now contains the throw at its listener, logs it, and drops the
  connection; a world that refuses the actor after admission is dropped the same way, and the catch-up
  path shares the outcome. The drop is deferred to the provider's next `Update` (and flushed when the
  provider is disabled or released): on kcp2k a disconnect raised inside the accept event runs
  synchronously, so `NetworkManager.OnServerDisconnect` would have run BEFORE Mirror marked the
  connection authenticated and called `OnServerConnect` on a connection it had already removed - a
  disconnect-before-connect that leaks any per-connection state a `NetworkManager` subclass keeps. A
  connection that left on its own before the flush, or whose id was reused, is not touched.
- **`Player:Kick()` did nothing over the transport.** It removed the `Player`, queued
  `PlayerRemoving` and unloaded the character, but never touched the bridge: the socket stayed open,
  the connection still resolved to the actor, and the kicked client's very next `RemoteEvent`
  re-created its player through the server's inbound dispatch, while the session host kept the entry
  forever. The engine-free `INetworkBridge` gained `DisconnectActor`; the Mirror bridge maps it onto
  the peer's teardown as `ServerClosed` plus `conn.Disconnect()`, the staging wrapper queues it in
  order, and `Players.KickPlayer` routes through it after removing the Player. Both ends are
  exception-safe: `KickPlayer` calls the bridge in a `finally`, so a throwing Player teardown (character
  unload, instance destroy) still ends the connection, and the Mirror bridge releases the binding and
  closes the socket in a `finally`, so a world whose disconnect teardown throws cannot leave the kicked
  client connected as an authenticated nobody. The exception still reaches the caller.
- **`AttachWorld` documented a world swap the code did not perform.** A second call handed none of
  the live sessions to the new world and sent their later disconnects to a world that never created
  them, so the first world kept ghost players. A second call now throws; the sessions belong to the
  world that created them, the rule `Role` already follows. To follow a world loaded at runtime, the
  Mirror README now has the lambdas resolve the live world through the container's `LuaCsModStack`
  facade instead of capturing one bindings instance.
- **A RemoteFunction completion could abort the bridge's timeout pump.** Both pending-request loops
  read a pre-collected key list back through the indexer, and a completion that reached
  `UnregisterActor` removed other entries first - `KeyNotFoundException` out of `Update`. Both loops
  now remove-and-test.
- **A client that fired while disconnected spammed Mirror errors and inflated `PacketsSent`.** Client
  sends are guarded on connectivity: a remote with no connection to leave on is dropped, counted in
  the new `UnsentPacketsDropped`, said once per disconnected stretch, and a `RemoteFunction` call
  fails immediately rather than thirty seconds later. The guard runs before the client's rate
  limiter, so a burst fired while disconnected is dropped and counted, never answered with a
  budget error, and does not spend the budget the reconnected client will need.

### Upgrade notes

- A custom `INetworkBridge` that owns real connections must override `DisconnectActor`; the default
  body keeps it compiling but leaves `Player:Kick()` at the Player teardown, with the socket open.
- `CoreAiMirrorNetworkBridgeProvider.AttachWorld` may be called once per provider; a second call now
  throws instead of silently leaving the live sessions with the first world.

### Known limits

- **On the in-process loopback a kick is the Player teardown only.** `NullNetworkBridge` has no
  connection to end and keeps the actor registered, so that actor's next remote, `Players.LocalPlayer`
  read or new mod context is a fresh join: the Player is re-created and `PlayerAdded` fires again.
  Only a transport that owns the connection makes a kick final. Pinned by a test.
- **A runtime world load does not hand live Mirror sessions to the new world.** Sessions admitted
  before the load are not re-announced (their Player appears in the new world on its first remote),
  and the new world's `Players.IdentitySource` has to be set again by the game. Tracked in `TODO.md`.

## [7.42.0] - 2026-09-16

### Added

- **Mirror multiplayer can be switched on from a scene for the first time.** The transport existed
  and was tested, but nothing in production ever built it: `MirrorNetworkBridge` and
  `CoreAiMirrorSessionHost` were constructed only in EditMode tests, and `CoreAiModsInstaller` always
  fell back to `NullNetworkBridge` because nothing registered an `INetworkBridge`. A game that
  installed Mirror still had to write the wiring itself. The seam that closes this follows the
  character-motor precedent: `RbxNetworkBridgeProviderBehaviour` (an explicit serialized reference -
  no scene reflection, no static singleton), an optional field on `CoreAiModsLifetimeScope` that
  registers it LAZILY as `INetworkBridge`, and `CoreAiMirrorNetworkBridgeProvider` behind the `MIRROR`
  define. An empty field leaves behaviour byte for byte identical, so every existing scene is
  untouched. Two limits are documented on the provider rather than hidden: the side (server or client)
  is an explicit serialized choice, because the bridge is built inside the installer's build callback
  while still in `Awake`, where Mirror has not started and `NetworkServer.active` is false; and the
  game still calls `AttachWorld` and sets `Players.IdentitySource` itself.

### Fixed

- **`FireClient` and `FireAllClients` never reached a mod, and disconnected the client.** The client
  half of the bridge built every inbound message with a null actor identity, because the client was
  never told which actor the server admitted it as - the admission response carried only a flag and a
  refusal reason. The world refuses a null identity, that refusal was rethrown, and Mirror's handler
  wrapper logs it and drops the connection, so with matching remote ids the FIRST server-to-client
  remote kicked the player. `OnClientEvent` also hard-coded the direction, which made the broadcast
  branch unreachable. The admission response now names the admitted actor (on acceptance only - a
  refusal still tells the client nothing), the client bridge stamps it on inbound messages, broadcasts
  keep their direction, and a packet that arrives before admission is counted and dropped instead of
  taking the connection down.
- **The bridge went deaf after a server restart, and kicked the client on the first remote.** Mirror's
  `Shutdown` clears its handler table, and the bridge registered handlers only in its constructor, so
  after a stop/start the bridge received nothing while Mirror answered the first packet with "unknown
  message id" and disconnected the sender. Handler registration is now re-runnable and idempotent, and
  the provider re-arms it on the inactive-to-active edge of its own side.
- **An enum passed by name was refused before the tool ran.** 7.41.2 made the structural argument
  preflight read a string argument as JSON content only, so a bare enum name failed with "'G' is an
  invalid start of a value" even though the binder accepts it. The defect was never enum-specific -
  the same path refused `Guid`, `DateTime`, `TimeSpan`, `Uri`, `char` and nullable enums. The preflight
  now mirrors the binder's own two readings in its order - the string as JSON content first, then, only
  when that is not JSON at all, as a JSON string value - so a value the binder would bind is no longer
  rejected, while an unknown enum member still fails both readings and is still refused.

- **A client admitted before the world existed got no player, and its remotes were dropped.** The
  bridge is built lazily, but it subscribed to the authenticator's accept event at construction and
  never looked at what had already happened, so if Mirror's `NetworkManager` admitted a connection
  before the mods world was first resolved the accept had already fired and nothing bound the actor -
  every server-to-client remote was then dropped after one warning. It now catches up from whichever
  of the bridge and the world arrives last. A naive replay would have been worse than the bug: with no
  world attached the admission is refused and the record erased, so the server no longer admits before
  a world is there, and a departing connection's record is released even when it was never bound.
- **A stranger could inherit a departed player's identity.** The session host released a connection by
  calling the world's `PlayerRemoving` path - arbitrary mod code - before unregistering the actor, so a
  throw from that code left the actor in the bridge's and the authenticator's tables. kcp2k reuses
  connection ids, and the next connection on that id was resolved as the departed actor. The
  unregister is now unconditional, the connect path is symmetric, and an unauthenticated connection on
  a reused id is never replayed as the previous occupant.
- **`FireAllClients` reached connections that were never admitted.** The broadcast iterated every
  Mirror connection rather than the admitted set, so a peer that connected and simply never sent an
  admission request received world events until Mirror's authentication timeout, if one was configured
  at all. It now goes to the admitted set only.
- **A role conflict stopped request timeouts and latched forever.** The provider threw out of `Update`
  when Mirror started as the other side, which skipped `PumpTimeouts` for that frame and, once
  latched, never re-checked a corrected role - and during the conflict it still attached handlers. It
  now reports once, keeps pumping, and re-evaluates every frame. A bridge disposed by its owner ends
  the provider with one message instead of an exception per frame.

### Breaking

- **`CoreAiAdmissionResponseMessage` gained an `ActorId` field.** Server and client must run the same
  CoreAI version: an older server sends the shorter message, a newer client reads past its end and
  Mirror drops the connection. There is no compatibility shim.

### Known limits shipped in this release

Recorded in `Assets/CoreAIMirror/README.md` and tracked in `TODO.md`, none of them new but all of them
newly REACHABLE now that a scene can build the transport: world-state replication still does not cross
the wire (remotes do); host mode - server plus local client in one process - has no client-side
remotes; a refused client cannot tell "refused" from "server vanished" because the refusal's batch is
discarded by the synchronous drop; and the rate limiter runs on the outbound path only, so an admitted
peer can flood the server's world dispatch. That last one is deliberately not fixed here: the limiter
throws, and the inbound handlers run inside Mirror's wrapper where a throw disconnects the client, so
it needs a drop-and-count design rather than a two-line insertion.

## [7.41.2] - 2026-09-11

### Fixed

- **A tool with a typed object argument failed before its body ran.** The orchestrator hands an
  object argument to the tool as a compact JSON string, and the structural argument preflight wrapped
  that string in a JSON string element and then required an object from it - reporting "argument is
  not of the expected type" even though MEAI itself binds the string's content fine. Because of that
  mismatch a call such as `spawn_quiz` with a no-right-answer card (`correct: []`) was rejected before
  the tool: the model saw "Value cannot be null. Parameter name: format" plus the schema hint and
  retried without success. The check now mirrors the binder: a string under a complex parameter is
  parsed as JSON instead of being wrapped.
- **An infrastructure null argument from the serializer was reported as a model argument-shape
  error.** The argument preflight no longer rejects a call on an `ArgumentException` from the
  serializer (the decision is left to MEAI), and the conversion classifier no longer treats
  `ArgumentNullException` as a shape error - a schema hint telling the model to "re-send JSON matching
  the schema" would not have helped on that cause and only misled the model.

## [7.41.1] - 2026-09-10

### Fixed

- **An ordinary short message stopped working once a conversation had grown.** CoreAI sent a request of 61,849
  tokens to a backend window of 40,192, and the history size was not the cause: the accumulated summary of about
  272 thousand characters was added AFTER the budget was computed, so it was not counted at all, and its own limit
  was zero, which meant "unbounded". On top of that, CoreAI took its own window to be 16 million tokens. The budget
  now covers the whole outgoing request, the summary has a share of that budget, and a summary that does not fit is
  trimmed before sending, keeping its newest part. Zero keeps its documented meaning "no explicit limit" but no
  longer means "no limit at all".
- **A backend's context-overflow refusal was not recognised, so recovery never started.** The response is now
  recognised both by its structural type and by five human-readable phrasings, because backends word it
  differently. The retry itself stopped being an empty formality: it shrank the history by a quarter per attempt,
  which is pointless against a multi-million-token allowance. The retry now fits within the limit the backend
  ITSELF reported and remembers it for the route, so later calls are sized correctly from the start.
- **An action that requires a tool call could "succeed" without doing anything.** The contract promises a
  guaranteed call; the non-streaming path checked it, the streaming path did not: it nudged only a completely
  empty answer. The model wrote text describing what it would do, made no calls, and the caller was told it
  succeeded. There were three ways the requirement got lost, not one: the ordinary finish, the final turn when the
  round-trip limit ran out, and the mode resetting to "auto" after the first iteration. The requirement now holds
  until the first real call; without one there is a bounded corrective attempt, and when that runs out, an explicit
  error. Text the model wrote as code is NOT executed: that would turn a contract violation into arbitrary code
  execution.
- **The "the model called tools" check accepted someone else's traces.** It looked at any historical event, so
  calls from a fixture that had run earlier in the same run satisfied it: it reported "eight calls", and all eight
  belonged to another test. The window is now limited to its own call, and the failure message says how many
  foreign events were discarded.

### Changed

- **Storing and sending the summary are separated.** A merge with a parallel line collided two legitimate
  invariants: their test requires the STORE to keep the summary whole (evicting the oldest message is safe only
  because it has already been summarised), while this change limited the summary so the request would fit the
  backend. The conflict was in the design: one field of the manager served both the store and the request. The
  manager now limits what it stores only by the user's explicit limit and keeps the text whole, and the
  orchestrator limits the COPY that goes into the request without touching the snapshot. A test pins exactly this
  contradiction so the two budgets cannot be merged into one again.
- **The version bump tool no longer silently skips documents.** It rewrites the release line from hard-coded
  patterns, and the package count in the prose changed from six to seven — the pattern stopped matching, the line
  kept the old version, and the release gate failed later, naming the file but not the cause. Both places now say
  seven, and a line that is not found stops the bump where the problem arises. Verified by deliberately breaking
  the prose.


- **The MVP closure record matches the code.** The MVP8 acceptance manifest listed frozen ids that are not on disk,
  and the existing cross-check compared the catalog with the files without reading the markdown — so the manifest
  could be wrong without limit; a check that parses the list straight from the manifest was added. Both closure bars
  are recorded: the plan's (MVP2.5 = MVP3 + MVP8 + MVP11 + MVP12) and the owner's (core Lua scripting plus the core
  foundation of multiplayer), because most of the disagreements in this file's history came from two people
  silently measuring against different bars.

### Notes

- Run on this tree: EditMode 4498 / 4489 passed / 0 failed / 9 skipped; full PlayMode 149 / 134 / 5 / 10, with no
  abort. Not a single context-overflow error is left in the log. The five remaining failures need a live model:
  three wait timeouts and one outright "model unloaded".

## [7.41.0] - 2026-09-10

### Fixed

- **A turn that broke while building its context threw the learner's message away.** 7.40.0 introduced
  `UserTurnHistoryLatch.SummaryPreflightPending`: raised as soon as conversation context building began,
  lowered only once the rolling summary had been durably written, and while raised it made
  `EnsureUserTurnRecorded` return without writing anything. Everything that can go wrong in that window
  landed on the learner: the caller cancelling, a summary file that will not read, an LLM-assisted
  compaction that is itself a network call and takes seconds. The question stayed on screen in the chat
  while the model's history never learned it had been asked, and the next turn answered a conversation
  with a hole in it. The gate is removed; the write-once user turn is unconditional again on every
  terminal path — which is what the surrounding design already assumed, in `IUnstartedAiTurnRecorder`
  and in the authority-denial branch of `RunTaskResultAsync` that exists purely so a refused turn cannot
  bypass the same boundary.
- **The gate could not have protected what it was defending, either.** Its stated purpose was to stop a
  bounded store from evicting old messages that a still-unconfirmed summary retells. Skipping one append
  does not save those messages: the next turn appends and evicts them just the same, so the guard bought
  one turn of delay for the oldest message by destroying the newest one outright. Eviction safety is
  owned where the eviction happens — the fold is committed before dispatch, so by the time any append
  runs, whatever it can evict is already retold. In the shipped stores the two thresholds are not even
  close: `FileAgentMemoryStore` and `InMemoryAgentMemoryStore` trim at 500 messages while folding is
  driven by the context budget and starts around thirty, so the gate would have had to sit through
  hundreds of consecutive failing turns — dropping a message each time — before it protected anything.
- **The price of the fix, stated plainly: a resubmitted turn now records the learner's message twice.**
  The latch is per orchestrator invocation, not per message — nothing in the store identifies a message
  as the one already written — so a host that retries a request that died during context building
  appends the same intent again. Under the removed gate that retry produced exactly one copy, because
  the first attempt had written nothing. This is the trade being made and not a side effect that was
  overlooked: a duplicated question is a conversation the model can still read, a missing one is not.
  The retry scenarios in `AiOrchestratorRefactorEditModeTests`, its streaming mirror and its queued
  mirror assert the full append sequence, so the count cannot drift back to a swallowed turn or on to a
  third copy without a test saying so.

### Changed

- **A failed turn leaves the summary it prepared, and the test now says so.**
  `RunTaskAsync_ContextOverflowRetriesFail_DoesNotPersistAttemptSummaries` was written against the
  pre-7.40.0 ordering, where the summary was committed only after the owning request had succeeded, and
  had been red since that ordering changed. It is renamed `…_StillCommitsTheSummaryTheAppendReliesOn`
  and asserts what the new ordering requires: the fold covering the oldest source is committed, because
  the teardown append relies on it, and the turn records the learner's message once. This is a retelling
  of messages the store still holds, not new content, so the cost of a failed turn is a rolled summary
  rather than a lost message.
- **The summary-preflight tests assert the boundary they actually guard.** `AssertOldSourceRetained` split
  into `AssertPreparationInFlight` (nothing dispatched, published, or appended while context is being
  prepared) and `AssertUndispatchedTurnKeptUserIntent` (a turn that never reached the provider still holds
  the learner's message exactly once, and the bounded window shows the append landing last). The ordinary,
  streaming, and queued mirrors of that scenario were updated together, and `MEMORY_STORE_CUSTOM_BACKENDS.md`
  no longer promises that a failed preflight suppresses the user append — it now spells out the three
  consequences a custom backend has to plan for instead: write-once is per invocation, a teardown append
  that throws is only warned about, and the chat cap has to be sized against the fold window rather than
  against a single turn.

## [7.40.1] - 2026-09-10

### Fixed

- **The full PlayMode run across every assembly no longer disappears whole.** It aborted with
  "Playmode tests were aborted because the player was stopped" and wrote no results file at all, so
  the task list carried "nobody knows whether this ever ran here". It did — except on machines with
  Mirror installed locally. The package is optional and is not in the repository, so the scenes carry
  no network identity; with Mirror present the shared character controller becomes a networked
  component, Unity mints an identity on the fly with a zero id, and Mirror's handler responds by
  leaving play mode. The player stops, and the runner loses the entire run rather than one test. The
  demo-scene smoke test now hands such objects an id one order of execution before Mirror's handler.
  That handler is found globally by the editor, so it is kept behind three locks: play mode only,
  refusal during a player build, and armed for exactly one scene at a time. Domain reload is off in
  this project, so statics outlive the session — hence it is also disarmed on leaving play mode.
- **Tests that need graphics are marked skipped honestly.** Six failures the abort had been hiding
  turned out to be environmental. Five need a loaded model and are deliberately left strict. The
  sixth compared rendered pixels, and without a graphics device both samples return the same default
  — that reads as "the edit never reached the shader" while proving nothing. An audit confirmed there
  is no material-pipeline defect here.

### Notes

- Two rejected versions, so they are not tried again. Cancelling the stop from inside the test is not
  possible: it was measured that Mirror's error arrives LATER than the test's own post-load code runs.
  A list of problem scenes is the wrong shape — skipping one scene simply moves the stop to the next,
  because the cause is the shared controller, not the scene.
- Run on that tree: EditMode 4481 total / 4472 passed / 0 failed / 9 skipped; the full PlayMode run
  across every assembly 149 / 135 / 4 / 10, with no abort. The remaining four need a live model.

## [7.40.0] - 2026-09-10

### Fixed

- **Every RunService signal fired twice per frame, because the merge left two frame authorities in
  the tree.** The publication wave had made `LuaCsRbxApiBindings.PumpSchedulerPhase` route all six
  scheduler phases instead of only input processing — a real production fix, since the shipped host
  (`LuaModRuntimeTickDriver` → `RbxWorldRuntimeSessionController.PumpFrame`) advances the scheduler and
  does nothing else, so any phase not routed there never fires its signals in a built player at all.
  7.39.0 branched before that change and kept the older host shape, in which the caller fires the
  signals itself through the public `Pump*` methods and then advances the scheduler to drain them.
  Merging the two took the routing and inherited the older callers, so each frame ran twice: `Stepped`,
  `Heartbeat` and `RenderStepped` fired once from the scheduler phase and again from the pump beside it.
  A mod's per-frame counter doubled, a Heartbeat handler cut for a runaway loop was cut a second time in
  the same frame (`ModHandlerErrored` and `ThreadFaulted` each raised twice for one offence), and the
  observable phase order came out `SSDHHIRR` where the contract is `SDHIR`.
- **The scheduler is now the single frame authority, and the duplicate route is gone rather than
  filtered.** `ModScheduler.Advance` walks the phase pipeline and the bindings that own both that
  scheduler and the RunService instance fire each phase exactly once from `PhaseReached`.
  `LuaModRuntimeTickDriver` no longer subscribes to `PhaseReached` and no longer accepts the three
  per-phase pump delegates it used to re-invoke; one frame is one `Advance`, and the reasoning is
  recorded in the driver, in `CoreAiModsInstaller` and on `LuaCsRbxApiBindings.PumpFrame` so the second
  route cannot quietly return. The affected EditMode fixtures emulate the host the same way — one
  `Advance` per frame — instead of pumping and advancing; their expectations were already correct and
  are untouched.
- **A cancelled `LuaCsExecutionGuard.ExecuteAsync` was pinned to an exception type Unity never
  delivers.** `AsyncExecute_HonoursCancellation` demanded Lua-CSharp's `LuaCanceledException`. The VM
  does raise exactly that — measured against `Lua.dll` directly, for a token cancelled before the run
  and for one cancelled mid-loop, with and without the guard hook installed — but it cannot survive the
  trip out: `ExecuteAsync` is an `async Task`, a cancellation escaping one completes the Task as *canceled* rather than
  faulted, and Unity's runtime drops the original exception at that transition (desktop .NET 8 keeps it, which is why
  the expectation reads as correct). Both types are
  `OperationCanceledException`, and that is the contract CoreAI can actually keep: it is what a host
  needs to tell "the run was cancelled" from "the mod's script failed", and nothing in the codebase
  switched on the subtype. The guarantee is now written on `ExecuteAsync` and the test asserts it; the
  test's real subject — the state stays usable, because the guard hook is restored either way — is
  unchanged.
- **A mistyped tool argument cost the learner the whole turn.** `arg-conversion` is emitted again — by
  the structural preflight `ToolExecutionPolicy.TryBindArgumentsStructurally`, which runs MEAI's own
  coercion standalone *before* `function.InvokeAsync` — but `LoggingLlmClientDecorator.TraceIndicatesInvocation`
  was never told, so the source fell through to the fail-safe `default` and counted as "a tool ran".
  The consequence was the exact inverse of the danger that default exists for: a turn in which the model
  merely typed `"many"` where an `int` was declared, and in which **nothing executed at all**, was
  reported as having mutated the world — so a 429 or 5xx arriving in that same turn could neither be
  retried by the decorator's own loop nor failed over by `FallbackLlmClientDecorator`, and the student
  got a hard error instead of an answer. The branch is restored, and the reasoning now sits in the code:
  this source is *proof* of non-invocation, not an inference from a stack shape.
- **The branch had been deleted as dead, correctly, and then the source came back without it.** 7.39.0
  removed `arg-conversion` from the classifier because nothing emitted it any more — argument failures
  had stopped being classified from stack frames (IL2CPP/WebGL strips them) and were all traced `native`.
  That removal even predicted the failure mode, warning that the string's "future reuse" would be
  silently misclassified; the reuse arrived with the structural preflight in the same wave, and the
  prediction came true in the opposite direction. `TraceIndicatesInvocation_ClassifiesSourcesCorrectly`
  now pins the case explicitly, with the history written next to it, so it cannot read as dead a third
  time.
- **A third source had the same defect and had simply never been looked at.** `tools-disabled` is
  recorded when the request arrives with `ToolMode = None` and the policy refuses the call before
  reaching the function - the same shape as `arg-conversion`, nothing executed - yet it sat on the
  fail-safe `default` and suppressed retry and failover exactly as the other one did. Fixed. The
  neighbouring `blocked` is now documented as a deliberate `true` rather than a fourth oversight: it
  marks a turn in which an EARLIER invocation stopped observing its deadline, so that body may still
  be running and replaying the turn could execute it twice. A lost turn is cheaper than a mutation
  applied twice.
- **The door this defect keeps arriving through is now guarded.** Three times the classifier's
  `default` branch - right for an unknown source, silent for a known one - has swallowed a source
  nobody added to the list, and each time the only symptom was a lesson turn lost to an error that
  could have been retried. `EveryEmittedTraceSource_IsClassifiedOnPurpose` reads the sources
  `ToolExecutionPolicy` actually emits and fails if any of them is not pinned by name in the
  classifier test. An omission is now loud where it happens, not where a learner feels it.

### Changed

- **Two tests that pinned the interim "the distinction is gone entirely" state were corrected, not
  deleted.** `DelegateLlmTool_ArgumentCoercionFailure_IsTracedAsInvoked` (in both
  `ToolContractPromisesEditModeTests` and `RetryFallbackToolTraceSuppressionEditModeTests`) asserted
  `native`/invoked for a coercion failure — right for the window in which the argument-vs-body
  distinction had been deleted outright, wrong once it returned as a structural proof. Both are renamed
  to `…_IsRejectedBeforeInvocation` and carry a WHY recording why the previous expectation was correct
  when written and is not now; this supersedes the 7.39.0 note "An argument-coercion failure is traced
  as invoked, not as never-invoked", whose reasoning still holds only for failures thrown *across* the
  invocation boundary. The delegate case is kept rather than folded into the raw-function one because it
  is the only guard that the preflight still sees `UnderlyingMethod` through
  `DelegateExceptionBoundaryAIFunction`'s `DelegatingAIFunction` wrapper — were that forwarding ever to
  stop, the preflight would silently degrade to the conservative verdict with no other test noticing.

### Added

- **A custom character controller can report a measured speed and refuse a jump.**
  `IRbxCharacterMotor` gained `double? MeasuredSpeed` and `bool TryJump(...)`, both with a default
  implementation, so a third-party motor written before this version still compiles and behaves the way
  it did. Why: `Humanoid.Running` multiplied the UNIT `MoveDirection` by `WalkSpeed`, so it could only
  report zero or full speed, and it fired once on entering the state. The mirror says something else:
  the signal fires when running speed CHANGES, and reports zero on stopping. It now does, and
  `UnityRbxCharacterMotor` reports the speed the solver allowed, so a character pressed against a wall
  reads as standing even though its requested speed never changed. **Signal order is now part of the contract:** leaving
  the running state reports the stop BEFORE the
  state changes — that is, before `FreeFalling` or `Jumping` — while entering a run ALWAYS reports the
  speed, even when the value did not change. Without the first rule, a handler that picks the idle pose
  from a zero beat the falling handler in the same frame and the character stood in mid-air. Without
  the second, landing at rest was never reported at all and the script never left the falling pose. The
  bracket sits in the state transition itself, so it covers all three exits from running — flight, jump
  and death. A motor whose body has been destroyed returns `null` rather than zero: a body that is gone
  is not a character that stopped.

### Fixed

- **Foreign code throwing during world shutdown no longer leaves the world half torn down.**
  `IRbxCharacterMotor.Release` is game code, and it was called unguarded in three places. `Dispose` was
  the worst: the "already destroyed" flag was set first, so one exception aborted the rest of the
  teardown forever — the scheduler kept calling the destroyed object, connections and threads stayed
  alive, and a second attempt returned immediately. Motor ownership is now released BEFORE the foreign
  call, each call is isolated, and a failure goes to the registry diagnostics.
- **`ScriptContext:SetTimeout` no longer turns a large value into a small one.** The check caught
  infinity but not range, and casting an out-of-range number to an integer is undefined — on x64 it
  yields the minimum integer, which read back as the short default. The ceiling is now named explicitly (2147483.647 s,
  about 24.8 days), and anything above it is rejected with a stated reason instead of
  being silently replaced.
- **A character's death reports zero speed.** The handler refuses to measure a dead character, so with
  auto-respawn off the animation script kept its last non-zero value forever. Zero is sent once, before
  the death signal, so no late "return to idle" instruction can arrive after the death handler.
- **Jitter at the stopping threshold no longer sends an event every frame.** Instead of a single
  threshold there is hysteresis: a walker stops below 0.1 studs/s, and a standing character has to reach
  0.2 to count as walking again. The band is exactly one resolution step wide, so a change smaller than
  the smallest one ever reported cannot flip the state back and forth.
- **Replication core: three defects.** Diagnostics on the recovery paths went around the wrapper that
  absorbs a throwing receiver — a failing logger aborted the resync request after a partially applied
  batch, and the replica stayed out of sync. Initial player creation carried the display name and the
  character reference past the allowed-field list, so the filter honestly protected edits but leaked on
  the first snapshot. An empty display name was replaced by the login even though the serializer
  explicitly permits it and stores it verbatim; the profile value is now chosen at the moment the player
  is admitted, and both recovery and the replica receive what was stored verbatim.

### Changed

- **Game-creation benchmark: suite version 1.7 → 1.8.** A review of group G6 found several wounds the
  benchmark had inflicted on itself. The prompt promised the model a countdown that this build did not
  have, so the model built blind until the cut-off. The tool carried a limit of 20 calls per minute
  while the prompt requires calling it up to a thousand times, and every refusal counted as a failed
  call and cost points. The advice "set a colour, keep the shades natural" was actively harmful: the
  shader builds colour as texture × part colour, the multiplier is never above one, so any colour set
  only darkens — the example in the prompt itself produced three quarters of stone's brightness. The
  prompt is rewritten around the measured formula, section size is lowered to 10-20 parts, and the cost
  of a single failure is stated honestly. The countdown had to be fixed twice: the first attempt
  corrected the result only when it was a string, while the library returns parsed JSON, so the note
  never appeared at all — proven by a separate program run against the very build of the library that
  sits in this project. In every group a batch spawn is now recorded as N separate spawns with
  production names; a batch used to be one opaque command — invisible to spawn scoring, and a violation
  in the group where only spawning is allowed. The G6 numbers on the leaderboard were produced on the
  OLD tool (the table was last updated 2026-07-11, G6 moved to the Roblox API 2026-09-03) and do not
  carry over to the current suite.

### Notes

- The assumption that large sections do not fit the coroutine budget (10 000 steps) was TESTED AND
  DISPROVED by measurement: a single `execute_lua` runs under its own limit of 50 000 000 steps and
  10 s, and one part costs about 50 instructions. The real ceiling is Lua's limit of 200 local
  variables.

## [7.39.0] - 2026-09-10

### Added

- **The Lua execution budget is the game's to set, and to change while the game runs.** The
  per-resume instruction and wall-clock caps were CoreAI constants: a game could not raise them for
  a heavy simulation or lower them for untrusted mods. `LuaCsCoroutineBudgetSettings` is now a
  serialized field on `CoreAiModsLifetimeScope`, resolved by every coroutine site, and every resume
  re-reads it instead of freezing it at construction — so a change reaches a pooled signal runner
  that was created long before, on its very next resume. The mirror's own
  `ScriptContext:SetTimeout(seconds)` moves the wall-clock half live, gated to the host actor the
  way Roblox gates it to plugins. Non-positive values fall back to CoreAI's defaults rather than
  reading as "no limit", because a per-instruction hook has no sane interpretation of a zero budget.
- **Replication has a core, and it is engine-free.** Nothing in production ever fed the dirty set:
  its only caller was a gateway production never constructs, so the join snapshot and the delta
  publish were both waiting on the same missing wiring. The registry is now the source itself —
  every setter reports the member it changed, a `RevisionAdvanced` event is raised once the mutation
  gate is released, a per-recipient `ReplicationStream` turns the dirty set into an ordered
  Spawn/Patch/Remove plan, and a `ReplicationApplier` applies it to a second registry marked as a
  replica. `GuardedReplicationFilter` is a floor a game's own filter cannot open: the server
  containers, `Camera` and `PlayerScripts` stay invisible to everyone, another player's `Backpack`
  and `PlayerGui` stay invisible to anyone but their owner, and a filter that throws hides rather
  than leaks. Every rule was taken from the mirror's own class tags, and a test walks what the
  bootstrap actually creates and fails if any of it replicates against those tags, so the next
  service added to the tree cannot leak in silence. This is the layer under MVP11/MVP12, not those features themselves —
  a late joiner with no
  join snapshot still asks for a resync rather than guessing, and that boundary is pinned by a test.

### Fixed

- **A mod could escape a tightened budget through a child coroutine.** The guard armed around a raw
  `coroutine.resume` used its own fixed constants and never read the live settings, so moving a
  runaway loop into a child coroutine outlived a budget the host had just cut — the parent's hook
  cannot intervene until the nested resume returns. The raw-coroutine bound is now derived from the
  live settings rather than declared independently of them, so it keeps its deliberately larger
  headroom and still scales down with the host's number.
- **Two more Lua surfaces ignored the configured budget entirely.** The one-off `execute_lua`
  executor and the AI envelope processor each build their own engine over the shared sandbox, and
  each defaulted its budget — a private object nothing could reach. A host that tightened the budget
  constrained every loaded mod while admin- and AI-issued chunks kept running on the untouched
  default. Both now receive the same live object the runtime reads.
- **A player could steal another player's respawn.** `Character` is writable from Lua with no
  ownership check, which is correct — a script writing to a property it owns needs no authorization.
  But the death handler resolved the owner of a dying character through that field, matching the
  first player whose `Character` pointed at it. An actor that joined earlier could point its own
  `Character` at someone else's and collect their respawn, while the player who actually died was
  never rebuilt. Lifecycle decisions now resolve ownership through the reference the character
  factory itself set; the Lua-visible lookup keeps Roblox's semantics unchanged.
- **A runaway mod was reported as a bad-argument error, not a budget kill.** This one predates the
  branch and was never a regression: the coroutine guard threw with a constructor that carries an
  inner exception, and Lua-CSharp's protected resume reads the error OBJECT, which that constructor
  never sets. The value reaching the scheduler was nil, so the classifier fell through to
  `BAD_ARGUMENT` and the fix hint told the author to fix a Lua error that did not exist. No committed
  test asserted the text on the coroutine path, which is why it survived this long. Budget trips are
  now classified by a typed trip kind rather than by matching a substring in a message, and the
  message itself carries the bound and the author's line again.

### Notes

- The dedicated-thread wrapper around the MCP notification loop is gone. It was added to fix a POST
  that timed out behind an open stream; that cause was later measured to be a client-side connection
  budget instead, and the loop it wrapped awaits inside itself, so it never held a pooled worker
  between iterations. It cost a real thread for the few microseconds before the first await.

## [7.38.0] - 2026-09-09

### Added

- **A game can now drive Rbx characters with its own character controller.** `Humanoid` movement
  was always executed behind `IRbxCharacterMotor`, but the only way to supply a different one was to
  reach into the bindings after composition had already run. A host now registers an
  `IRbxCharacterMotorProvider`: every Humanoid that gets a body asks it first, and returning null
  declines that character to CoreAI's own motor. The common case needs no composition code at all —
  derive from `RbxCharacterMotorProviderBehaviour`, drop it in the scene, and hand it to the
  lifetime scope's new inspector field, the same explicit serialized reference the world host
  already uses. `Docs/CoreAIMods/CHARACTER_MOTOR_BRIDGE.md` is the guide, including the rule that
  matters most: the Humanoid is the only thing allowed to say where a character goes, so a bridged
  controller must stop reading input or the body is driven twice.

### Fixed

- **The fixed-step pump only advanced CoreAI's own motor.** It tested the concrete type, so a host
  motor's `MoveTo` never progressed: the character stood still until the Humanoid's eight-second
  arrival timeout. `IRbxCharacterMotor` gained `Step(deltaSeconds)` with a no-op default and the
  pump now calls it on every motor.
- **A stale motor was only ever rebuilt for CoreAI's own type.** Writing `Anchored` on a root part
  destroys its body and clearing it builds a new one; the rebuild check recognised only the bundled
  motor, so a host motor held a destroyed body forever. Availability is now part of the contract (`IsAvailable`, default
  true) and asked through the interface.
- **No motor was ever stopped or released.** Replacement, unregistration and disposal simply dropped
  the reference. That is harmless for a motor holding a Rigidbody Unity destroys anyway, and a leak
  for a host controller holding subscriptions, a rig, or a walk still in flight. `Release()` (no-op
  default) is now called on every path that drops a motor, exactly once.
- **A destroyed scene provider was still called.** The invocation used C#'s `?.`, which is reference
  equality and not Unity's overloaded comparison, so a provider whose scene had unloaded was called
  anyway and its throw killed character creation. Liveness is checked first, a throwing provider
  falls back to CoreAI's own motor rather than leaving the character unable to move, and both
  failures report through the registry diagnostics the character pipeline already uses.

### Notes

- Two contract limits are recorded in `TODO.md` rather than papered over, and they apply to CoreAI's
  own motor exactly as much as to a bridged one: `Running(speed)` reports the configured
  `WalkSpeed` once on entering the state rather than a measured speed, and `Jump` returns nothing,
  so a controller that refuses a jump cannot say so.

## [7.37.0] - 2026-09-09

### Added

- **The character pipeline is no longer a stub: joining a player now puts a Model into
  Workspace.** `RbxCharacterFactory` builds the mirror's minimum character shape — a Model
  holding a HumanoidRootPart and a Humanoid, parented into the world — and `LoadCharacterAsync`
  genuinely yields to the scheduler instead of resolving inline, so a script awaiting it observes
  the same ordering Roblox does. `CharacterAdded` fires for the new character and
  `CharacterRemoving` for the outgoing one before it is destroyed, in that order, so a handler
  reading `Player.Character` never sees a stale reference. `DistanceFromCharacter` reads the live
  root part position instead of raising `NOT_IMPLEMENTED`. This is a world-visible side effect
  worth stating plainly: any script, demo or save that inspects `Workspace` after a join now finds
  a character Model where before there was none.
- **`Players.CharacterAutoLoads`** now actually gates the join-time spawn described above (it
  previously existed only as inert state a script could set and read back, with nothing
  consuming it).
- **The join-time character spawn is deferred past the triggering dispatch, and a respawn no
  longer parents its replacement while the dead body is still in the tree.** `Players.EnsureActor`'s
  auto-load used to spawn a character inline, mid-dispatch — before a script had any chance to flip
  `CharacterAutoLoads`, and inside whatever remote-dispatch `try`/`catch` was already on the stack.
  It now schedules the spawn as a zero-delay host callback that re-reads `CharacterAutoLoads` and
  re-checks `Player.Character` is still nil once the current dispatch has fully drained — an
  explicit `LoadCharacterAsync` may already have beaten it there. A caller with no `Scheduler`
  bound (raw-registry tests) keeps the old inline spawn, since there is nothing to defer past.
  Separately, `RbxCharacterFactory.Load` now unloads the outgoing character first and assigns
  `player.Character` only once the new model is genuinely parented into the world, so a respawn
  never leaves both models in the world at once for a synchronous registry listener to observe,
  and a refused parent leaves the player with no character rather than with a detached model no
  script can reach.
- **A dead character respawns after `Players.RespawnTime` seconds, when `CharacterAutoLoads` is
  still on.** `RespawnTime` previously had no consumer at all. The Lua-CSharp bindings now wire
  every character's `Humanoid.Died` to a scheduled reload; `CharacterAutoLoads`, whether the player
  is still connected, and whether `Player.Character` still points at the dead body are all
  re-checked when the timer fires, not captured at the moment of death, so a script flipping
  `CharacterAutoLoads` off or an explicit `LoadCharacterAsync` that already replaced the corpse
  correctly cancels the respawn.
- **The character motor now steps on the fixed-step pump, not the render frame.**
  `UnityRbxCharacterMotor.Step()` used to run from `PumpPreSimulation`, driven by render-frame `dt`,
  so a velocity-driven walk applied a variable number of times per simulated physics step moved
  characters at a rate that depended on frame rate. `LuaCsRbxApiBindings.StepCharacterMotors` is now
  pumped from `LuaModRuntimeTickDriver.FixedUpdate`, alongside the physics-step opening and gravity,
  unconditionally — a character motor is driven by the fixed step even in a world whose physics port
  is the null one.
- **The agent skill document gained a `Players & Characters` section.** `BuiltInRbxApiSkillText`
  said nothing about `Players`, `player.Character`, `LoadCharacterAsync`,
  `CharacterAdded`/`CharacterRemoving`, `DistanceFromCharacter` or `RespawnTime` — an agent authoring
  mods had no way to learn about the character API landing in this same release. New §8 documents
  all of it, including that `CharacterAutoLoads` must be set from host composition rather than a
  script, since a joining actor's character can already be queued to spawn before any mod chunk has
  run.

- **A loaded world keeps its physics.** Loading a world at runtime replaces the world host's physics
  port, but the incoming Rbx API was handed the OLD port while the replacement was still being
  staged — the very port `Commit` then disposes. Gravity and character motors hid the damage,
  because the tick driver already resolved those from the live session every step; everything that
  goes through the port itself did not. In any world loaded after the first, `workspace:Raycast`
  always missed and `Touched`/`TouchEnded` never fired, with nothing in the log. The session
  controller now attaches the post-publish port to the incoming API right after `Commit`, and a test
  drives a stage-then-commit cycle and asserts a raycast reaches the new port.
- **A joining player no longer drops an unanchored box on the world origin.** The character's root
  part was materialized from the part sink's plain default — 4x1x2 studs, collidable, at (0,0,0) —
  so every join spawned a falling block inside whatever already stood there. The root part is now
  seeded with the mirror's HumanoidRootPart size and a spawn height above the origin, pushed through
  the part sink by the bindings layer (the character factory lives in the engine-free assembly and
  cannot reach the sink itself).
- **A failed spawn or respawn costs one player its character, not the whole frame.** Both the
  deferred join-time spawn and the death-triggered respawn run from the scheduler's host-callback
  slot, outside any mod's dispatch `try`/`catch`. An instance cap or a refused parent there used to
  propagate out of `Advance` and end the frame for every mod in the world; both are now contained
  and reported through the registry's diagnostics.

## [7.37.0] - 2026-09-09

The release that puts CoreAI back on the Microsoft.Extensions.AI version a Unity consumer can actually
load, and fixes what that move uncovered. Verification state, stated plainly: the portable .NET leg
(`dotnet test tools/portable/Tests/CoreAI.Portable.Tests.csproj`) is green; the full Unity
EditMode/PlayMode run was not part of this release's gate, and the browser evidence quoted below comes
from a served WebGL player built on 2026-09-09, not from an automated suite.

### Changed

- **Microsoft.Extensions.AI is pinned to 9.10.2 — a ceiling, not a preference.** Unity 6000.x ships its
  own `System.Text.Json` (assembly version **8.0.0.0**) in `Editor/Data/BCLExtensions` and substitutes it
  for any copy a project vendors. Every MEAI **10.x** assembly is built against `System.Text.Json`
  10.0.0.0, so under Unity it does not fail to compile — it fails to **load**, at the first call into
  MEAI, in the running game. 9.10.2 is the newest release built against the 8.0.0.0 line. The pin is now
  stated in one place per consumer and held together mechanically:
    - `Assets/packages.config` — `Microsoft.Extensions.AI` and `.Abstractions` 10.9.0 → **9.10.2**; the
      transitive set follows the same floor (`System.Text.Json` 10.0.11 → **8.0.6**,
      `System.Threading.Channels`, `Microsoft.Bcl.AsyncInterfaces`, `Microsoft.Extensions.Primitives`,
      `Microsoft.Extensions.Caching.Abstractions`, `…DependencyInjection.Abstractions`,
      `…Logging.Abstractions`, `System.Text.Encodings.Web` → 8.x; `Microsoft.Bcl.Numerics`,
      `System.Numerics.Tensors` → 9.0.10; `System.Diagnostics.DiagnosticSource` → 8.0.1;
      `System.IO.Pipelines` dropped, nothing referenced it).
    - `tools/portable/CoreAI.Core.csproj`, `tools/G10Harness*`, `tools/ScaleHarness` and
      `Assets/CoreAI/package.json` (`nugetRefs`) now name the same version. Building the core against the
      consumer's floor turns "the game cannot load this" into a **compile error here** instead of a
      `CS0234` or a link failure days later inside someone's project.
    - **New guard `MeaiVersionFloorEditModeTests`** (6 tests). It reflects the loaded
      `Microsoft.Extensions.AI.Abstractions` version (never older than the floor anywhere; exactly the
      floor inside this checkout), requires `Assets/Packages` to hold exactly the two 9.10.2 folders and
      nothing else (a leftover second vendored copy makes the assembly Unity compiles against a coin
      flip), and re-reads `packages.config` and `tools/portable/CoreAI.Core.csproj` so the pins cannot
      drift apart silently. Outside a CoreAI checkout it ignores itself instead of failing a consuming
      game. It does **not** cover `package.json` `nugetRefs`, `INSTALL.md` or the harness `HintPath`s —
      those are still manual.
    - Source consequence, written down so nobody "modernizes" it back: the approval type is
      `FunctionApprovalRequestContent` (not 10.x's `ToolApprovalRequestContent`),
      `FunctionCallContent.InformationalOnly` does not exist, and `FunctionInvoker` **wraps** what the
      invoker returns. `MEAI_TOOL_CALLING.md` has the full list.
- **Cached-prompt and reasoning token counters travel in `UsageDetails.AdditionalCounts`**, under their
  dotted wire keys, instead of the typed `CachedInputTokenCount` / `ReasoningTokenCount` properties —
  those exist only in MEAI 10.x. `LlmUsageAccumulator.Accumulate` delegates the addition to the native
  `UsageDetails.Add`, which merges `AdditionalCounts` key by key, so vendor counters survive a
  multi-roundtrip tool turn. **A consumer reading the typed properties now gets null.**
- **`AiOrchestrator` and `QueuedAiOrchestrator` expose typed task results** through the new
  `IAiTaskResultService` (`SupportsTaskResults`, `RunTaskResultAsync`). `RunTaskAsync` became a thin
  wrapper over it. The reason is a correctness one: a legacy `string` result cannot distinguish "the
  model answered nothing" from "the provider failed", and the streaming fallback used to infer failure
  from emptiness. Terminal chunks and failure results now carry the model id, every token counter and
  the executed tool calls. `SupportsTaskResults` is false when the inner orchestrator is a legacy
  decorator, and `RunTaskResultAsync` then throws rather than inventing a success.
- **A context-overflow retry is refused once the failed turn already executed tools or produced
  content**, and a structured-output validation failure after tool execution returns an `InvalidRequest`
  failure instead of retrying. Retrying past a side effect re-applies it.
- **Conversation-summary preflight is committed before any provider or tool side effect**, and
  `UserTurnHistoryLatch.SummaryPreflightPending` blocks user-turn appends until the write is
  acknowledged — bounded history can no longer evict the messages a still-unconfirmed summary retells. *Half of this is
  superseded by 7.41.0: the commit-before-side-effect ordering stands and is what
  eviction safety now rests on, but `SummaryPreflightPending` is removed — it dropped the learner's
  message whenever a turn broke during context building. This pointer is here because the symbol is
  gone from the code, so a reader who finds only this entry would take a removed API for a current one.*
- **Async context building requires an async summary store.** `BuildSnapshotAsync` used to call the
  synchronous `LoadSummary`; against `FileConversationSummaryStore` that API is fail-fast while the file
  gate is busy, so an overlapping async operation turned an ordinary compaction into an
  `InvalidOperationException`. A sync-only custom backend must now be wrapped explicitly
  (`BlockingSyncSummaryStoreAsyncAdapter`, or `allowBlockingSyncFallback: true`) — the
  `NotSupportedException` says so by name. `ConversationContextSnapshot.Commit()` likewise rejects
  snapshots built by the async path, and `CommitAsync` rejects sync-path snapshots.
- **Role skill catalogs are case-sensitive and role ids are trimmed.** `_roleSkillCatalogs` moved from
  `OrdinalIgnoreCase` to `Ordinal`, matching every other role dictionary: `"Merchant"` and `"merchant"`
  used to share one skill catalog while holding separate tool lists. `ApplyToPolicy(null)` throws
  `ArgumentNullException` instead of `NullReferenceException`; a blank role id throws
  `ArgumentException`.
- **`AskAsync` no longer replaces a role.** Two configurations for the same role keep first-ready
  behaviour; replacement is `ApplyToPolicyAsync`.

### Fixed

- **The model was shown a type name instead of the tool's answer.** `SmartToolCallingChatClient`'s
  native invoker returned `ToolCallResult.Result` — a `MEAI.FunctionResultContent` — and MEAI wraps
  whatever the invoker returns into a result content of its own. The model therefore received the
  rendered container, i.e. the literal string `Microsoft.Extensions.AI.FunctionResultContent`. The tool
  ran, the game state changed, and the model answered as if the tool had produced garbage. The invoker
  now unwraps the payload (`ToolPayloadOf`) and lets MEAI own the pairing. Pinned by
  `MixedBatch_InventedNameBeforeRealCall_ModelReadsTheRealToolResult` and the strengthened
  `NativeLoop_ServerHandledCallBesideLocalCall_IsNotInvokedAgain`, which assert on the result text.
- **An invented tool name burned the whole roundtrip budget instead of stopping on the error counter.**
  Unknown names were answered through bindings registered into `ChatOptions.AdditionalTools` *after* the
  model had already named the tool — but MEAI resolves `AdditionalTools` **once per request, before the
  first provider call**, so the binding was never consulted. MEAI answered "Requested function … not
  found" itself, `ToolExecutionPolicy` never saw a failure, `_consecutiveErrors` stayed at 0, and the
  loop ran to `MaxToolCallRoundtrips` (**20 full provider requests** of latency, tokens and money) for a
  model that was simply hallucinating a name. Unbound calls are now resolved inside the loop, through
  the policy, where the error counts: the model gets `Error: Unknown tool 'X'. Available tools: […]` and
  the turn ends on `IsMaxErrorsReached` (3 in a row). Pinned by
  `MixedBatch_RepeatedInventedName_StopsOnErrorGuardNotRoundtripBudget`.
- **A mixed batch of known and unknown calls desynchronized its indexes, so a tool that succeeded was
  reported as failed — and could run up to twenty times.** The invoker looked its result up by
  `context.FunctionCallIndex`, MEAI's index over **every** call in the model's message, while
  `_batch.Results` held only the calls the policy was asked to execute — server-handled,
  approval-required and invented neighbours are filtered out. One such neighbour and the lookup returned
  the wrong call's result or ran past the end; the `IndexOutOfRange` reached the model as an invocation
  failure for a call that had in fact succeeded, so the model reissued it, and with varied arguments the
  echo guard does not suppress the repeat. Results are now matched by **call id**, never by position,
  and service-answered calls are looked up separately. Covered by the five new `MixedBatch_*` tests,
  which also assert exactly one result per call id (two is a shape providers reject).
- **The audit log's prompt hash did not cover the conversation.** `AuditContext.SetPromptHash` hashed
  `string.Join("\n", (System.Collections.IEnumerable)chatHistory)` — cast to the non-generic
  `IEnumerable`, that binds to `string.Join(string, params object[])`, so `Join` received a one-element
  array holding the list and called `ToString()` on it. What went into the digest was the constant text
  `System.Collections.Generic.List\`1[Microsoft.Extensions.AI.ChatMessage]`. Two entirely different
  conversations produced the **same** `promptHash` whenever the system prompt and user text matched, so
  the field could neither distinguish nor reconstruct the context a model actually answered on. Replaced
  by `AiOrchestrator.ComputePromptHash`, which hashes system, user and every history message in order.
  Pinned by `PromptHash_CoversTheConversationHistory`.
- **The streaming queue reader could drop the terminal chunk.** `AsyncChunkQueue.Write` enqueues into a
  lock-free queue *before* signalling, so the reader's "empty, then completed" pair of looks had a hole:
  producer enqueues the `IsDone` chunk, marks the queue complete, reader reads `_completed` and stops
  with the chunk still queued. That chunk is the only carrier of the token counters, the executed tool
  call list and — on the failure paths — the error itself, so a turn could end reporting nothing at all.
  The reader now takes one more look after observing completion; completion is set after the write, so
  a single extra dequeue is exact. Pinned by
  `QueueReader_CompletionObservedRightAfterAnEmptyLook_StillDeliversTheLastChunk`, which scripts the
  interleaving instead of hoping for it.
- **A streaming chunk that carries only an error code is a failure, and is now pinned as one.**
  `RetryingStreamingLlmClientDecorator` matched a failing chunk on its error *text*, so a provider that
  set `ErrorCode = RateLimited` (or `Timeout`) with no message rode through as a benign hint: the
  category was dropped, whatever followed the failure was forwarded as if it belonged to the answer, and
  the turn ended as `EmptyResponse`. The decorator now uses the same predicate the orchestrator uses to
  end a turn — error text **or** a non-`None` code — which is what it already did for `IsDone` chunks and
  now also does mid-stream. Three tests hold it: a transient code without text is retried, a permanent
  one (`PaymentRequired`) ends the stream with its own classification, and a chunk with neither text nor
  code stays a forwarded hint. In the same decorator: a failure after the retry budget keeps its real
  classification instead of collapsing to `ProviderError`/"stream failed after retries"; null control
  chunks no longer end the stream; the provider stream is opened lazily and the token is checked at
  entry, per attempt and before each retry, so a pre-cancelled or mid-retry-cancelled request never
  opens (or re-opens) the provider; and a `DisposeAsync` failure is attached to the real outcome instead
  of replacing it.
- **The comment guarding the double-execution check is back.** The order "retryable **and** not already
  committing" is not stylistic: deciding on the error code alone would leave the protection resting on
  producers happening to leave `ErrorCode = None` on a chunk that carries `ExecutedToolCalls`. Label such
  a chunk `Timeout`/`BackendUnavailable` honestly and `spawn_quiz` runs a second time while memory is
  written twice. Covered by `ErrorChunkAfterToolExecution_IsNeverRetried_EvenWithRetryableCode`
  (verified: removing the `!IsCommittingChunk` term turns it red).
- **An argument-coercion failure is traced as invoked, not as never-invoked.** The old classification
  read the stack frames, which IL2CPP/WebGL strips — so a failure thrown by the **tool body** looked
  like a binding failure and the retry decorators replayed a mutation that had already been applied.
  Pinned by `DelegateLlmTool_ArgumentCoercionFailure_IsTracedAsInvoked`.
- **`AgentBuilder` published a half-configured role.** `ApplyToPolicy` mutated the policy step by step
  and read persisted skills from storage in the middle, so a racing ask — or a store read that threw
  partway — left the role registered with tools but without its `read_skill` / `call_skill_tool`
  proxies, its extra system prompt or its streaming override. The role is now assembled detached and
  published under one lock; a failed hydration leaves the previously ready role untouched.
- **A role without skill authoring got no live catalog**, so later catalog changes were invisible to its
  `read_skill` / `call_skill_tool` and the policy's view of skills could disagree with the agent's.
  Re-applying a config also used to silently strip or duplicate the skill proxies; both directions are
  now explicit.
- **`AskWithCallback` never fired its callback on WebGL** — it awaited with `ConfigureAwait(false)`,
  and a detached continuation in a browser player is a continuation that never runs. The request looked
  like a hang with no error.
- **A host scope change mid-request could write one user's summary into another user's partition.** The
  context managers resolved the storage key twice — once to load, once to save, possibly deferred. The
  binding is now pinned for the life of the snapshot (`ScopedConversationSummaryStoreDecorator.BindAsync`).

### Removed

- **The artificial slicing of the model's stream.** Every text-only SSE delta longer than 24 characters
  was thrown away and replaced by manufactured pieces of ~6 characters (`SplitForSmoothStreaming`), with
  a 15 ms `Task.Delay` between them (`DelayBetweenSyntheticStreamPiecesAsync`). On editor and standalone
  that meant the answer was rendered **slower than it actually arrived** — a 300-character delta became
  30–50 pieces, half a second to three quarters of pure invented latency, per delta. On WebGL there was
  no delay, but the delta was still shredded into per-piece allocations on the single thread. And
  everywhere it hid the truth: a provider that batches tokens looked smooth, so nobody could see the
  batching, let alone fix it. The provider delta is now passed through exactly as it arrives. The test
  that pinned the old behaviour (`…_SplitSmoothing_PropagatesNativeContracts`, which asserted the delta **must** be
  split) was replaced with `GetStreamingResponseAsync_LargeTextDelta_ReachesTheConsumerWhole`. **Cost worth knowing:** a
  consumer that paced its display per chunk will now see the provider's real
  chunking.
- **Hand-rolled code that duplicated Microsoft.Extensions.AI.** Each of these was a private
  reimplementation of something the library already does, and each had drifted from it: the
  `DelegatingChatClient` that stripped the native tool channel for text-only endpoints (now the native
  `ConfigureOptionsChatClient`); the hand-built `UsageDetails` summation that added only input/output/total
  and the dictionary, silently dropping every typed counter (now `UsageDetails.Add`, which is what carries
  prompt-cache reads through a multi-roundtrip tool turn); `ReadUsageInt64` and `EnumerableContents`; the
  hand-concatenated streaming text and final-assistant text (now `update.Text` / `message.Text` — note
  `ChatResponse.Text` must never be used, it concatenates **every** message and pastes the tool transcript
  into the reply); the `AdditionalTools` failure-binding trick for unknown tool names, which MEAI resolves
  once per request and therefore never consulted; and `BuildToolsCatalogBlobForWordCount`, which
  materialized the whole tool catalog just to count its words.
- **The dead `arg-conversion` branch in `LoggingLlmClientDecorator.TraceIndicatesInvocation`.** Nothing
  emits that trace source any more — tool-argument coercion failures stopped being classified from stack
  frames (IL2CPP/WebGL strips them) and are traced as `native`, i.e. as having crossed the invocation
  boundary. The branch only made a future reuse of that string silently retry-eligible; without it the
  fail-safe `default` counts an unknown source as invoked. Its assertion in
  `RetryFallbackToolTraceSuppressionEditModeTests.TraceIndicatesInvocation_ClassifiesSourcesCorrectly`
  went with it; the `some-future-source` case still covers the fail-safe.

### Performance

Measured on the portable .NET harness (`CoreHotPathAuditEditModeTests`, 4000 chunks, single-threaded
pump that mimics WebGL). The executable guard is a budget of **≤192 bytes per chunk over the inner
stream**, not the individual figures below; the allocation assertions run on the portable leg only and
`Assert.Ignore` under Unity.

- **`TimeoutLlmClientDecorator`: 512 → 128 bytes per streamed chunk.** The per-chunk wait was
  `MoveNextAsync().AsTask()` + an async helper + `Task.WhenAny` — five or six heap objects for every
  token a learner reads. Replaced by one `IValueTaskSource<bool>` race object per **request**, with a
  reusable core, one cached callback and one cancellation registration; a synchronously completed move
  now allocates nothing.
- **`QueuedAiOrchestrator`: 289 → 96 bytes per chunk.** The reader parked on a `TaskCompletionSource`
  that was replaced on every signal. The queue is now its own `IValueTaskSource<bool>`; a write with no
  parked reader costs nothing.
- **`AuditHash.ComputeParts`** hashes the UTF-8 bytes of a concatenation without building it, through
  pooled buffers and a stateful encoder (a surrogate pair split across parts encodes identically). The
  orchestrator fingerprints the whole prompt every turn; joining first cost a copy of the prompt plus
  its encoding — hundreds of kilobytes on a long lesson — purely to feed the hash. Equality with the
  single-string form is pinned across surrogate and chunk-boundary cases.
- **`AuditContext` retention is bounded** (`MaxTrackedTraces = 256`). The only caller of `Cleanup` is the
  Unity audit interceptor, so a headless or portable host leaked one prompt hash and model name per
  request for the life of the process.
- **Skills over a live catalog stop rebuilding themselves.** `call_skill_tool` and `read_skill` rebuilt
  their whole tool map / skill index on **every call and every per-request allowlist probe** —
  re-creating each skill's MEAI function by reflection and re-serializing every JSON schema — for a
  catalog that changes only when the model authors a skill. Both now cache against a new monotonic
  `MutableSkillCatalog.Version`. `ReadSkillLlmTool.ParametersSchema` is computed once instead of on
  every read, and a skill call's argument JSON is parsed once instead of three times.
- **`AgentMemoryScope` memoizes storage keys** (bounded, 512 entries). Every scoped memory or history
  operation — several per turn — used to build a fresh `SHA256`, encode, and format 32 hex strings. The
  test asserts the memoized key is still byte-identical to the digest that was persisted before.
- **`AiToolContractPromptFormatter`** memoizes canonicalized tool schemas (bounded, 256), so the
  text-shaped tool contract is not re-parsed and re-sorted per request.
- **`LoggingLlmClientDecorator`** computes its prompt-budget line once per request instead of twice, and
  counts the tool catalog's words per field instead of materializing tens of kilobytes of schema text to
  count them; the prompt preview no longer copies the whole prompt just to trim it.
- **`ExtractToolTraceMessage` gained a first-character gate.** A plain-text tool result used to cost a
  thrown-and-caught `JObject.Parse` exception on every tool call.
- **SSE parsing** frames `data:` lines without copies and decides tool-argument completeness
  incrementally; the old code called `StringBuilder.ToString()` and re-scanned everything accumulated so
  far on every line, i.e. quadratically in the argument length. Pinned by measurable claims: a 42-delta
  tool call materializes its buffer **once**, a text-only stream **zero** times.

### Added

- **An asynchronous, cancellable surface for the stores that sit inside an LLM turn.** New
  `IAsyncSkillStore` (`LoadAsync` / `ListAsync` / `MutateAndPublishAsync`), `IAsyncLuaScriptVersionStore`,
  their `InlineAsync…Adapter` opt-ins for stores that really are fast and non-blocking,
  `SkillStoreDurabilityException` (committed, not durable, not published, **do not replay**) and a
  `SkillOperationGate` that fails a synchronous caller **promptly** instead of blocking while async work
  is pending. `SkillAuthoringCoordinator` gained async twins of every operation, sharing one
  `Prepare*` implementation with the sync path so the "an update rewrites only the entry document,
  reference documents pass through" rule has exactly one owner. `manage_skills` is now genuinely async,
  honours its cancellation token, and reports durability and publication failures as typed envelopes.
  Before this, every `manage_skills` action did file IO inside the turn — on a single-threaded player
  that is a freeze, not a stall.
- **`AgentBuilder.BuildAsync` / `ApplyToPolicyAsync` / `WithAsyncMarshaler`,** and a shared registration
  gate: the first `AskAsync` now hydrates persisted skills before dispatching, concurrent first asks
  share one hydration, a ready role skips the storage read, and a cancelled waiter does not poison the
  others. Documented in `Docs/AGENT_BUILDER.md` → "Asynchronous skill readiness".
- **A licence-free CI gate for the core.** New `tools/portable/Tests/CoreAI.Portable.Tests.csproj` runs
  the existing engine-free EditMode fixtures against the real `netstandard2.1` `CoreAI.Core` assembly on
  plain .NET 8 — no Unity, no editor symbols, no licence — and a new `portable-core` job in
  `.github/workflows/ci.yml` runs it first with coverage. Fixtures are linked **file by file, not by
  glob**: a new engine-free test must be added to the project explicitly or it never runs in this leg.
  This is also what makes the MEAI floor enforceable — an API that exists only in a newer MEAI now fails
  here rather than in someone's game.

### Mods / Rbx API

- **`Player:LoadCharacterAsync()`, `LoadCharacter()`, `DistanceFromCharacter()`, `CharacterAdded`,
  `CharacterRemoving`** are implemented; they were loud "planned" stubs. `Players.CharacterAutoLoads`
  now actually spawns a character (a `Model` with a `Humanoid` and a `HumanoidRootPart`). The new
  `RbxCharacterFactory` parents the model **last**, so a `ChildAdded` handler never observes a half-built
  character, and destroys the partial character if anything throws.
- **A disconnect used to leave a ghost character standing in the world** — `RemoveActor` now unloads it
  before destroying the `Player`. Auto-load runs **after** `PlayerAdded` fires, so a handler reading
  `Character` with auto-load off sees `nil` rather than a race.
- **`MoveTo` reported instant arrival and `WalkSpeed` moved nothing in real scenes**: composition never
  supplied an `IRbxCharacterMotor` factory, so every `Humanoid` silently got the null motor with its
  position pinned at zero. **`Humanoid.RootPart` returned the character `Model`** — the wrong object of
  the wrong class, with no error. **In a built player no frame signal fired at all**, because the
  production driver advanced the scheduler for a single phase only.
- **`RunService.Step` boxed its delta before checking for handlers** — one guaranteed allocation per
  frame in a scene with zero connections.
- **`Clone` lost external `BasePart` state** (size, CFrame, colour, anchored came out default on
  non-Lua clones) and could leave an orphan partial subtree on failure. The registry gained a
  `CopyBackingState` seam so the engine-free side can trigger the copy without knowing the Unity sink's
  type.
- **New `LuaCsAllocationBudget` (256 MB) closes the concatenation bomb.** `s = s .. s` is plain VM
  opcodes with no library call site to cap, and it outruns the step and time budgets. It samples the
  cheap `GC.GetTotalMemory(false)` every 4 instructions and confirms a crossing with **one** collecting
  read, re-baselining when the growth turns out to be garbage — so a mod cannot force collections, and
  cannot forge the trip either: it is classified by exception type, not by a text marker. This also
  replaced a hand-copied, already divergent second copy of the rule in `LuaCsSecureEnvironment`.
  The documented mechanism was wrong before, too: the docs claimed a 64 MB budget policed by
  `GC.GetAllocatedBytesForCurrentThread()` on every instruction, and **Unity's Mono returns 0 from that
  API unconditionally**.
- **New `IScriptFrameYielder` / `PlayerLoopScriptFrameYielder`:** a legitimate long `execute_lua` chunk
  used to freeze a single-threaded player — a measured runaway held the browser main thread for ~6 s
  inside its ~10 s wall-clock budget. The async path now releases the frame every 6 ms and subtracts the
  yielded time so the budget still measures executed work. Deliberately **not** armed on the synchronous
  `Execute` overloads (a blocked caller awaiting from inside the hook is a guaranteed deadlock on the
  single WebGL thread), nor on the actor-scoped and mutation-envelope `execute_lua` overloads, which run
  under a monitor with an ambient mutation envelope; that limitation is stated in
  `LUA_SANDBOX_SECURITY.md` rather than papered over.
- **`HttpService:JSONEncode/JSONDecode` and the network codec are not the same serializer**, contrary to
  the MVP2 acceptance text. The new `RbxJsonContractEditModeTests` pins each one's actual behaviour and
  compares them differentially: empty tables, JSON `null` inside arrays, mixed key types, sparse arrays,
  whole numbers, `NaN`/`Infinity` and cross-decoding all diverge, and now that divergence is written down
  instead of assumed away.
- The MVP1 conversion lint no longer misses an **aliased** `MetersPerStud` (`float s = …;` used lines
  later), and it now scans the demos and the Unity layer, not only `Runtime/`.

### MCP

- **A JSON-RPC `id`, tool name or string argument that looked like a timestamp was silently rewritten.**
  `JToken.Parse` applies Newtonsoft's default `DateParseHandling`, which coerces date-shaped **strings**
  into `DateTime` tokens — so a client using timestamp ids could not match its own responses. Parsing now
  runs through an explicit reader with `DateParseHandling.None`, and still rejects trailing content.
- **The dispatcher validated nothing before dispatching.** A *number* was accepted as a method name (`42` → `"42"`), an
  `initialize` with no `jsonrpc` created a real session, and `{"name": 123}` invoked
  a tool registered as `"123"`. The envelope is now checked (`jsonrpc == "2.0"`, string `method`,
  scalar-or-null `id`, object-or-array `params`) and `tools/call` reads `name` only when the token is a
  string; a malformed `id` is echoed back as `null`. Ten `[TestCase]`s plus round-trip pins for
  date-shaped ids, names and arguments.
- `McpServerInfo.Version` is bumped by `tools/bump_version.py` together with the manifests, and
  `McpPackageVersionEditModeTests` fails when they drift.

### Docs

- **Three entry points for three audiences.** The repository `README.md` was rewritten (−666/+326) from
  "LLM agents that play your game" to "a C# agent runtime you embed in your own application" — games
  first, Unity no longer the only door — and `Assets/CoreAI/README.md` is **new**: until now the core
  package had no README at all. Every "properties worth knowing" claim names the test that backs it, and
  each README ends with an explicit **Limits and non-goals** section (no MCP client; no provider
  abstraction beyond OpenAI-compatible HTTP; the tool loop does not run while streaming; "never blocks
  the frame" is deliberately **not** claimed; `netstandard2.1` is not .NET Framework).
- **The tool-calling docs were describing an API that does not exist, and behaviour that is the
  opposite of the truth.** They told hosts to add a name to `ToolExecutionPolicy.SerializedMutatingToolNames`
  (no such member — the extension point is `ILlmTool.IsMutating`) and cited `CheckDuplicate` and hard
  line numbers. They described duplicate suppression as an **error** feeding the consecutive-error
  counter, when it is a success no-op (`{"ok":true,"duplicate":true,…}`) that takes no part in that
  counter — so "show me that again" three times used to look, in the docs, like a turn abort. They
  described mutating streaming calls as deferred to turn finalization when they execute on arrival, and
  they promised tool results reach the model verbatim when the policy makes exactly two documented edits (truncation at
  `MaxToolResultChars` with a marker, and the empty-result envelope). All corrected.
- **New guard `ToolDocsPolicyReferenceEditModeTests` compiles the prose.** It extracts every
  `ToolExecutionPolicy.<member>` mention from the four tool-calling documents and resolves it by
  reflection, and it asserts the docs quote the **exact** duplicate no-op payload the code emits. It
  fails on a broken reference, not on a mention, and it runs on the portable leg too.

## [7.36.0] - 2026-09-08

### Changed

- **Single `LlmToolArgumentNormalizer` chokepoint for tool argument normalization.**
  The three copies of the Newtonsoft-to-CLR rule (native `ToolExecutionPolicy`, text-extracted
  `SmartToolCallingChatClient`, `SkillSetToolResolver`) are unified; behavior is pinned by
  `LlmToolArgumentNormalizerEditModeTests` (9 tests).
- **`RbxInstance.Clone()` completes BasePart spatial/appearance state**, closing the gap recorded
  in the closure audit (MVP1 finding 3): the C# `Clone()` path used to skip Size/CFrame/Color/
  Anchored and the rest, because that state lives outside the engine-free assembly in the Unity
  binder, which `Instances` cannot reference directly. A new seam,
  `IInstanceBackingBinder.CopyBackingState`, is declared on the interface `Instances` already owns
  and implemented on the Unity side (`InstanceGameObjectBinder`), so `CloneSubtree` can ask for the
  copy without ever seeing the sink's type. A clone made from C# now matches what the Lua binding's
  `CopyPartSinkState` already produced. The interface member ships with a default (no-op) body,
  added after the interface had already shipped, so a host implementation outside this repository
  keeps compiling without picking it up.
- **The four modern `RunService` events are bound for C# listeners, not only Lua.**
  `PreAnimation`/`PreSimulation`/`PostSimulation`/`PreRender` shipped in 7.35.0 already worked from
  mod scripts, but only `Heartbeat`/`Stepped`/`RenderStepped` were wired to the scheduler at the C#
  binding layer — a signal with no scheduler bound refuses a direct C# `Connect` outright, so a host
  listening for the modern names had no way to. All seven signals are bound the same way now.
- **`HttpService` and the remote-replication codec are confirmed to be two independent JSON
  encoders, by design, not by omission.** The closure audit (MVP2 finding 2) found the claim that
  they were "the same component" was structurally false — `HttpService` uses `LuaCsRbxJson`,
  remotes use `LuaCsRbxNetworkCodec` — and asked for a decision rather than a test that papers over
  it. The decision: keep them separate, and pin the boundary with a contract test (`RbxJsonContractEditModeTests`, 654
  lines) so a future change to either encoder's round-trip
  behavior is caught instead of silently diverging further.
- **A failed tool-argument binding is now proven structurally, before the tool body ever runs.**
  `ToolExecutionPolicy.TryBindArgumentsStructurally` round-trips each declared parameter's raw value
  through the same `JsonSerializerOptions` MEAI itself binds with, reflecting the target CLR type off
  `AIFunction.UnderlyingMethod` — entirely before `InvokeAsync` is called. Previously an
  argument-conversion failure was only guessed at by pattern-matching the invocation exception's
  message (`LooksLikeArgumentConversionError`), which cannot tell a true binding failure apart from a
  tool body that legitimately throws `ArgumentException` after already mutating state; every
  exception that still reaches the catch block downstream is now unconditionally traced as `native`
  (blocking retries after a possible side effect), because a binding failure can no longer be one of
  them.
- **`TimeoutLlmClientDecorator` no longer relies on `TaskCompletionSource`'s
  `RunContinuationsAsynchronously` option, and its timeout is now reliably observable as a `Faulted`
  task.** WebGL has no thread pool, so a continuation deferred there under
  `RunContinuationsAsynchronously` is posted nowhere and never resumes — a silent permanent hang.
  `CompleteAsync` is also no longer `async` all the way through: the compiler puts an async method's
  own task into the `Canceled` state (not `Faulted`) when its body throws
  `LlmOperationTimeoutException`, and a caller that re-observes an already-completed `Canceled` task (rather than
  awaiting it live) is not guaranteed the exact exception type back on every runtime. It
  now runs detached against an explicit `TaskCompletionSource`, whose `TrySetException` always
  produces a `Faulted` task that replays the exact exception. A bounded ~20 ms real-time grace window
  also now gives a cooperative inner operation a genuine chance to finish its own cancellation unwind
  before its result is discarded as a bare timeout, instead of a single scheduler hop whose ordering
  against the same cancellation token is not a documented .NET guarantee.

### Tests

- **Criterion 6's scaled-time half is covered.** `RbxScaledTimeEditModeTests` sets a non-unity
  `timeScale` and asserts the scheduler's clocks actually scale with it — previously no test
  anywhere did this, and the roadmap now records that `os.clock()` is monotonic wall time, not CPU
  time, as a deliberate deviation rather than an oversight.
- **U1–U7 stance conformance now has an observable pass condition.** `Mvp2StanceConformanceEditModeTests`
  cites each stance by name; before this, criterion 15 had nothing a reviewer could point at.
- **The conversion-lint text heuristic was widened, closing both escapes the closure audit
  named.** `Mvp1ConversionLintEditModeTests` now also catches `float s = RbxSpace.MetersPerStud; x
    * s;` — a variable aliasing the constant a few statements before the arithmetic, tracked by brace
  depth rather than by line — and the scale-arithmetic check (not the raw-literal one, which stays
  Runtime-only on purpose: a bare `0.28` has unrelated legitimate meanings outside it) now also
  scans `Assets/CoreAI.Demos` and `Assets/CoreAiUnity`, both of which reference `RbxSpace` but were
      previously unscanned.

### Notes

- **Two process defects reached this branch and were caught, not just code defects.** The commit
  that landed the above did not compile as committed — a `double` literal was passed where a
  constructor expected a `float` — and a separate EditMode fixture deadlocked the whole editor: a
  synchronous test blocked the main thread while awaiting a continuation that only the main thread
  could ever run, so nothing ever resumed it. Both are recorded here because the failure mode is
  the process, not the individual line: a single 41-file, ~2900-insertion commit mixing the
  character pipeline with unrelated hardening (`McpRpcDispatcher` JSON-RPC validation, a
  `FileTokenCalibrationStore` rewrite, cross-instance path locking, a new portable test project and
  a CI job) is exactly the shape of change where a compile break or a main-thread deadlock hides
  until the next full run.
- A follow-up review round on this same commit found further defects in the character pipeline (join-time spawn
  ordering, `RespawnTime` having no consumer, the motor stepping on the wrong pump,
  and a skill-text gap for agents); all four are fixed — see the Added/Changed entries above. The
  same round found a broader main-thread-deadlock guard gap in the EditMode test assembly, tracked
  and being closed separately, outside this entry.

## [7.35.0] - 2026-09-06

Release following the MVP1, MVP2 and MVP2.5 closure audit (its open findings are items in `TODO.md`).
Three independent checkers verified each criterion against a green run, not against the source. **Honest verdict: MVP1
is closed, MVP2 is not, MVP8 (and therefore MVP2.5) is not.** Below is what was fixed;
what remains is named in TODO and in the audit by name.

### Added

- **Modern per-frame `RunService` events: `PreAnimation`, `PreSimulation`, `PostSimulation`,
  `PreRender`.** They did not exist at all — only internal scheduler phases — and a script copied from
  the current Roblox documentation with `RunService.PreRender:Connect(...)` failed with "not a valid
  member of RunService". This is a parity gap in exactly the direction that matters most: the modern
  names are the ones Roblox teaches today. The legacy aliases `Stepped`/`RenderStepped` keep
  the legacy signatures, the modern ones take only the delta.
- **The render phase does not run where nothing is rendered** — new `IRbxRuntimeTopology.RendersFrames`.
  The gate is exactly this one, not `IsClient`: a solo CoreAI process renders and is the
  server at the same time, while `IsClient` there is intentionally false, so a gate on it would silently kill the
  per-frame
  handler in every solo game. This is covered by a guard test.
- **`Players.CharacterAutoLoads`, `Players.RespawnTime`, `Players.MaxPlayers`.** All three were listed in
  the plan as shipped but were actually missing — not a stub, but "not a member", which an author
  reads as their own typo. `MaxPlayers` is read-only: assignment is rejected, not
  ignored. A negative or non-finite `RespawnTime` is rejected at the assignment site.
- **`Humanoid` state in the world packet.** It was silently lost: save a world with an NPC at 30/100 —
  get 100/100 with no diagnostics at all. Now `Health`, `MaxHealth`, `WalkSpeed`, `JumpPower`,
  `JumpHeight`, `UseJumpPower` and `DisplayName` survive the round-trip, and a corrupt packet is rejected
  atomically, before any registry mutation.
- **`RbxStubRaiseObserver`** — an observation point for loud-stub firings.

### Fixed

- **`Touched` suppression on `CFrame` teleport was dead code.** `NoteTeleport` is called
  from Lua, i.e. from `Update()`, while `BeginPhysicsStep()` cleared the mark in the next
  frame's `FixedUpdate()` — before the simulation step the mark was made for. `Touched` fired on every
  scripted teleport. The old test passed only because it called everything in an order that never
  happens in production. `Orientation` and `Rotation` writes now also mark a teleport.
- **`Raycast` silently missed** past the 32nd collider: the fixed `RaycastNonAlloc` buffer without
  sorting dropped the needed part and returned a "miss".
- **Contact-pair leak**: a part destroyed while in contact left the pair key behind forever, and when
  the id was reused the next genuine `Touched` was deduplicated.
- **`Humanoid.Jump` always read as `false`** — now answers with the state, otherwise the
  `if humanoid.Jump then` branch is dead by construction.
- **The demo-scene smoke** was not "hanging since August 30". Three causes, two of them introduced by
  the demo work: the frozen list grew to 17 scenes while `Assert.AreEqual(15, ...)`; a failure before the first
  `Single` load left the test-runner bootstrap scene loaded, and the sandbox unloaded the scene
  together with the runner itself — a failed assert turned into a dead batchmode editor. Third:
  a locally installed Mirror halts Play Mode on its `NetworkScenePostProcess`.

### Changed

- **The `SetNetworkOwner` family — loud backlog stubs** instead of a silent absence. Along the way
  this fixes the negative twin of gate R12.5, which was already broken on the missing member.
- **The Rbx API skill for agents has been rewritten.** Until now it told the model that `TweenService` and
  `CollectionService` raise `NOT_IMPLEMENTED`, and it had no sections on `Humanoid`,
  `workspace:Raycast`, `workspace.Gravity`, `Touched`/`TouchEnded` and Value objects. Agents
  writing mods are the main consumer of this API, so this is an operational defect, not a documentation
  trifle. A ratchet was added: the test reads the "shipped/stub" truth from `ServiceCatalog` at
  run time, so the next rung cannot go stale silently.
- **The "zero stub hits" gate in the corpus became real.** Before it grepped the log text for
  `NOT_IMPLEMENTED`, while at runtime nobody writes anything at the throw site — a fixture hiding
  a stub inside `pcall` passed cleanly. Now counting happens at the error-construction site, and a hostile
  fixture proves that such a wrapper is classified as a failure.
  The first attempt used `AppDomain.FirstChanceException` — the framework's standard answer to exactly
  this task — and under Mono in Unity it **never fires**: the counter showed zero on a throw
  that definitely happened. Caught by a run, not by reading.

### Tests

- Destroy sequence order (D6) and connection teardown: the old tests checked only
  the final state and stayed green when steps were reordered.
- A destroyed tween target does not report `Completed`; `timeScale = 0` freezes `Debris`.
- `task.cancel` on a dead thread is pinned to the exact CoreAI text (Roblox gives no wording mirror
  — the divergence is recorded, not papered over).
- `OnServerEvent` does not run synchronously inside `FireServer` — checked BEFORE the scheduler pump.
- `RbxRunService.Step()` has no callers in production; the test keeps its signal order
  equal to `PumpFrame()`, so the unused pump does not drift from the working one.

### Verification

- Full EditMode **3694 total / 3685 passed / 0 failed / 9 skipped** (`artifacts/testresults/verify4.xml`).
- PlayMode `FastNoLlm` + Mods **100 total / 99 passed / 0 failed / 1 skipped**
  (`artifacts/testresults/pm6.xml`), including the 17-scene demo smoke — the first green run of that
  test since August 30.
- Modularity confirmed by a run: with `Assets/Mirror` removed the tree compiles with 0 errors and
  `CoreAI.Net.Mirror.dll` is not built at all.
- Five camera "failures" in PlayMode are a `-nographics` artifact (`RenderTexture.Create failed`), not a
  regression: with graphics all are green. Camera PlayMode runs must not be launched without a graphics
  device.

### Notes

- **What remains unclosed and why** — in `TODO.md` and §4 of the audit: the character pipeline together with
  the motor (one slab: a character that does not move, and a motor without a character, are not worth shipping
  separately), the MVP11 join-snapshot, wiring the intent gateway to the MVP12 wire, a two-process
  run over a real socket, MVP2 criteria #12 and #14 (they need a decision, not a test).
- The note in 7.34.0 that the demo-scene smoke hangs "for reasons unrelated to this work" was wrong; the causes
  were found and recorded above.

## [7.34.0] - 2026-09-06

### Changed

- **IMGUI has been removed from the demos entirely.** All ten controllers were moved to the shared
  `CoreAiDemoPanel` (a real Canvas): DirectorAi, LiveMechanics, LiveMechanicsMods (mod manager
  with rows, an editor and per-mod buttons), LuaMods, ModdableUnits, Qwen Genie, Qwen
  Spellcraft, Skills, WebGL Lua self-test, WorldCommands. The exception list in the demo ratchet
  is empty — a new file with `OnGUI` now fails the test immediately.
  The reason is not cosmetic: immediate-mode UI renders nothing in a built player, so an `OnGUI`
  demo works only on the machine where it was written — and the demo is the first thing opened during evaluation.
- One shared panel instead of a panel per demo: ten scenes, each with its own Canvas, would be ten places
  to get anchors wrong, and ten visually different products. It builds itself at runtime rather than
  arriving as a prefab: a prefab is a binary whose diff is unreadable, and it would have to be copied into every scene.

### Notes

- **The demo-scene smoke (16 scenes) hangs and crashes the editor — this is not from this work.** Verified
  A/B: the same run with temporarily hidden conversions fails exactly the same way, and with the
  two new scenes excluded from the list as well. The last green run of this test was August 30, before the whole
  MVP8–MVP12 series. Recorded in TODO as a separate task with evidence; not claimed green here.

## [7.33.0] - 2026-09-06

### Added

- **MVP11/12 demo scene "Online Authority".** MVP11 and MVP12 consist of denials, and a denial is not visible
  on a screenshot. Here the visitor plays as a guest: they ask to move a statue and watch how one and the same
  request is first denied, then — after the host grants it — succeeds, and is denied again the
  very moment the host revokes the grant; the reason is printed every time. The rules are real: the same
  registry, the same gateway, the same check order that the tests pin down.
  A separate "host moves the statue" button shows what is hardest to explain in words: a host
  write does not travel the intent path at all and does not ask the registry — "the host holds all rights" means
  exactly that, not a row in a table.
  What the demo does **not** claim: that the request travelled over the network. It runs the authorization path in one
  process; the transport has its own gates, and passing a local call off as the wire would be a demo that lies.
- PlayMode gate for it: the "denied → granted → denied" sequence is verified by pressing
  real buttons and reading the real panel, because a demo made only of denials is easiest
  to fake with a label.

## [7.32.0] - 2026-09-06

### Added

- **MVP8 demo scene "Gameplay Services".** A single Lua script any Roblox developer will recognize:
  a door sliding up on a tween over two properties at once; a kill-brick found by tag and killing
  via `Touched`; a coin counted in `leaderstats`; a ray finding the floor; gravity that can be
  toggled before your eyes. The compatibility corpus proves these idioms execute, but
  a passing test cannot be shown — this scene is the same idioms, only with a body, and the claim "a
  Roblox developer's code works here" can be checked with your eyes, not by a test name.
- PlayMode gate for the demo itself: it presses the button the visitor would press and then looks at
  the world the tour was supposed to build. "The scene opens" is what the shared smoke proves, and
  it is compatible with a demo whose buttons do nothing.

### Fixed

- **NeoxiderTools has been cut out of CoreAI.** The demo build referenced `Neo.Tools.Move`, the showcase builder
  imported `Neo.Tools`, and the scene held its component. A dedicated three-line `CoreAiConstantRotator` was written,
  the reference removed, the scene regenerated. The demo is what gets opened first during a package evaluation, and
  a foreign component in it means either installing somebody else's product or a broken scene.
- The package-independence test holds this going forward: no CoreAI assembly references a foreign one, no
  `.cs` imports a foreign namespace, no demo scene stores a foreign component. A line
  in an asmdef is added in a minute and compiles here, where both products are on disk — and fails for the person
  evaluating CoreAI on its own.

## [7.31.0] - 2026-09-05

### Added

- **Intent gateway (MVP12).** A single place where a client's request to change the world is judged — because
  a second path means a second place to forget a check, and checks forgotten here stay invisible until
  somebody exploits them. The order is strict, and on any denial the world state
  stays untouched: the sender is taken from what the bridge stamped, not from a packet field; **an unrestricted actor is
  denied** — host writes are born in the server process and never travel as intents,
  so a forged host identifier can only lead to a denial, never to
  privilege escalation; the intent budget lives in a separate bucket (an intent costs a world mutation plus fan-out —
  far more expensive than a RemoteEvent call); size; a host grant for exactly this action and exactly this target; **a
  world ACL that the grant does not extend** — a client with rights to a Workspace subtree still cannot
  tear down a host-protected singleton or somebody else's owned instance; a mutation envelope making
  a retry idempotent and a stale revision a denial.
- Application is factored into a delegate, while value decoding lives one layer up: this way the whole check
  order is tested without a serializer, transport or scene — twelve gates, each step with
  its own negative twin.

## [7.30.0] - 2026-09-05

### Added

- **Filtered replication (MVP12).** `IReplicationFilter` and the default filter: `Workspace`,
  `ReplicatedStorage` and `Lighting` go out, while `ServerStorage` and `ServerScriptService` never do.
  The word "Server" in the name is the contract: a client that received them would hold the server's
  private contents on its own disk. An instance under none of the listed containers is not
  replicated — what nobody decided to show is safer left unshown.
  A client receiving the whole tree reads other people's private state and the answers to any world puzzles
  with no exploit at all — just by looking at what arrived; that is why the filter sits at the source, the single
  place a modified client cannot bypass.
- **`ReplicationDirtySet`.** A script that wrote five properties in a frame produces one delta per instance,
  not five packets with four stale views of the same object. Deletion always beats a same-step
  change: a client told "changed" but not "gone" would keep
  drawing something that no longer exists. Visibility is computed per recipient at publish time: two clients
  in one world see different things, and a shared batch would either leak to the narrower one or short-change the
  wider one.

## [7.29.0] - 2026-09-05

### Added

- **Client-write policy and mutation intent (MVP12).** `ClientWritePolicy` with exactly two
  values: `RobloxParity` (the write applies locally and is overwritten by the next server
  delta — Roblox's own behavior) and `Strict` (the write fails immediately, so the script breaks where
  the error is instead of silently rolling back). There is no `Open` value **and there never will be**:
  "apply locally and let it stand" is a client authoritative over the world — exactly what server-side
  replication exists to prevent. The absence is verified by a test: a third value would be reachable via settings,
  and settings get copied from tutorials.
- A write covered by a host grant is **not applied locally**; it leaves as an intent and waits for
  the authoritative answer. Applying and sending at the same time means predicting, and a prediction
  the server then rejects leaves the client with a world that never existed.
- `MutationIntent` carries **no actor, no owner, no role, no grant id, no
  capability** — and that is not an omission but the design: a field the client can set is a field the server must not
  take on trust, and a field that does not exist cannot be forgotten in a check. The bridge stamps the sender
  from its own connection map. `ExpectedRevision` makes a stale intent deniable,
  `OperationId` makes a retry harmless.

## [7.28.0] - 2026-09-05

### Added

- **Write-rights registry (MVP12).** `WriteGrantLedger` — what the host uses to let a specific client
  change the world: scope (a single instance / a subtree / the whole world), an action set (property, attribute, tag,
  reparent, creation, deletion), expiry and revocation. "May write" is not
  a property of a person but a permission for a target, granted by someone at some moment, and it can be taken away;
  a boolean flag on the actor would not answer "for what exactly", would never expire, and would leave nothing
  to examine when a damaged world needs explaining.
  Scope resolves against the **live** tree: a part moved out of a subtree stops being
  writable that very instant. Permission from the grant-time snapshot would leave the client with access to
  what the host already took back. **There is no host in the registry.** It holds all rights because its writes never
  enter the client
  path at all — they are born in the server process under an unrestricted context from composition. There is no
  "host" row to forge and no `IsHost` field on the wire; the absence of a special case is itself
  the security property. Only an unrestricted actor can grant and revoke, and such a context
  exists solely inside the server process — no remote message, no Lua, no intent can reach the registry.
  Every grant and revocation is written to the audit log: "who opened the door" is the first question asked.

## [7.27.0] - 2026-09-05

### Added

- **Topology and clock from the bridge (MVP11, N11.6).** `RbxBridgeRuntimeTopology` derives
  `RunService.IsServer`/`IsClient` from the transport, not from a separate setting: CoreAI already had
  a second answer to "am I the host?" in the AI authorization layer, and two independently configurable answers
  sooner or later diverge — and then the script hears one story while the command pipeline hears another. The bridge
  knows the truth because it is the thing connected to the other side.
  On the host `IsClient` answers **false**: in Roblox that is the truth inside a client-side execution
  context, and mods cannot declare a context in CoreAI yet — telling server Lua that it is
  a client is worse than the cautious answer, because it is a wrong answer that scripts branch on.
- **`workspace:GetServerTimeNow()` on the client adds the bridge offset.** Local clocks are the clocks of
  their own machine, and a player whose clock runs an hour ahead would otherwise disagree with the server about when
  things happened. On the server and on loopback the offset is zero, so solo behavior stays byte-for-byte identical.

## [7.26.0] - 2026-09-05

### Added

- **Admission/world linkage (MVP11).** `CoreAiMirrorSessionHost` stands between admission and the world:
  admission decides WHOM to let in, the world decides WHAT a player is, and joining the two in one class would
  give a security decision and a game object a shared lifetime — and a failure of exactly that ("a rejected
  connection still created a Player") is what MVP11 forbids. The order is explicit: admit, bind the
  connection, create the actor; nothing happens before admission returns. If the world refuses after
  an admission "yes", the binding is removed — otherwise the connection would stay bound to a player that does not
  exist, and it is exactly that binding the sender resolution trusts.
- **`IRbxActorIdentitySource`.** `Player.UserId` no longer has to be a session counter: the admitted
  identity comes from admission and is the same on every join. Without it, any script saving by
  `UserId` would write to a new key on every visit and silently lose player data. A host without a source (solo,
  loopback, tests) keeps the old counter — single-player keeps working with zero
  configuration.

## [7.25.0] - 2026-09-05

### Added

- **Mirror-bridge rule gates (MVP11).** Twelve checks on the receive path: a packet from an
  unadmitted connection reaches nowhere and is counted (separately for events and for requests —
  a rule honored in one handler and forgotten in another is only caught by a pair); the sender
  comes from the server map, not from the packet; a response closes a request only when both
  the connection and the correlation number match; a response arriving after a timeout is dropped, not
  applied — otherwise a script would get two results for one question, the second after it already
  gave up; a dropped link fails open calls instead of waiting forever; budget and packet-size
  overruns are refused before the wire.
  The receive paths take a connection id, not a Mirror object — which is exactly why the rules
  are verifiable without a live transport. What these gates do **not** prove and do not claim: that bytes
  travel over a real socket; that is a separate two-process run.

### Notes

- **Modularity verified by a run.** `Assets/Mirror` removed from the project entirely: 0 compile errors,
  `CoreAI.Net.Mirror.dll` not built at all, EditMode 3588/0 failed — exactly 19 fewer than with
  Mirror, and those are only the Mirror package's own gates. The whole Lua layer, mods and host work without it.
- Installing Mirror appends its defines to `ProjectSettings` (WebGL target). This was rolled back: had it
  landed in the repository, every consumer's WebGL would build with `MIRROR` but without Mirror itself — exactly
  the breakage the transport was extracted into a separate package to avoid.

## [7.24.0] - 2026-09-05

### Added

- **Mirror transport: admission and bridge (MVP11).** `CoreAiMirrorAuthenticator` decides admission BEFORE
  the connection is authenticated — the only moment when nothing has been created for the stranger yet:
  no `Player`, no chat session, no mod ownership, no world access. The decision lives in a
  separate `Decide` method because what matters here are the denials (provider not configured, provider
  threw, forged key), and a rule verifiable only through a live socket gets verified
  rarely and late. A provider that throws **does not** admit anyone: otherwise any bug in somebody else's
  authentication would become an open door. The client is only told "not admitted" — the detailed
  reason goes to the host log: telling which half of a forged key to fix is the one thing
  a denial must not do.
- **`MirrorNetworkBridge`.** The on-the-wire envelope carries **no actor id at all**: the sender
  is filled in from the bridge's own connection map, which only the admission adapter populates.
  The missing field is the protection — a field that exists but is ignored is one
  refactoring away from being trusted. A packet from an unadmitted connection is dropped and
  counted. A response closes a request only when BOTH the connection AND the correlation number match,
  so a foreign or replayed number closes nothing. Client traffic goes through
  the same shared limiter as the loopback bridge. The packet ceiling is read from the transport at runtime:
  KCP, websockets and the LAN transport never agreed on a size, and the unreliable channel is exactly the one
  carrying the gameplay burst.
- `InternalsVisibleTo` for the transport: `RbxNetworkRequestResponder` deliberately cannot be constructed
  publicly, so a mod cannot answer a request nobody asked. The first-party transport is
  exactly the caller that needs this, and the only one granted it.

### Notes

- The Mirror package gates run only where Mirror is installed. Without it, assemblies behind
  `defineConstraints: ["MIRROR"]` do not compile at all, while the solo manifest and the package-boundary test
  pass as before — and that is the verifiable half of N11.7.

## [7.23.0] - 2026-09-05

### Added

- **Bridge seam v2 and shared rate limiter (MVP11).** `INetworkBridge` gained
  `MaxPayloadBytes`, `ServerClockOffsetSeconds` and the `PeerDisconnected` event. The payload
  ceiling is asked of the bridge, not taken as a constant: the loopback bridge has no MTU, a real
  transport has one, and a message that passes in solo and silently vanishes on the network is the worst shape
  this seam can take. Disconnect is an event because CoreAI does not initiate it, while
  player teardown (PlayerRemoving, killing threads, freeing quotas) must run both when a client
  says goodbye and when the cable is cut.
- **`RbxNetworkRateLimiter`** was extracted from the loopback bridge into a shared type. The limit grew up inside one
  bridge, and the Mirror bridge, written later, could simply forget to call it — a transport without a budget facing
  a real network, exactly where a budget is needed. Now a new transport cannot lose it through
  forgetfulness: losing it requires deleting the dependency. The window is fixed, not sliding;
  clocks stepping backwards reopen the window — otherwise a host that corrected its system clock would deny
  all clients until time catches up, looking like a dead server.

## [7.22.0] - 2026-09-05

### Added

- **Tier-B compatibility corpus and the MVP8 bar (slice 8.7).** Ten pinned fixtures — not
  probes of individual APIs but whole gameplay idioms: kill-brick, coin pickup with a `leaderstats`
  score, a tweened door, a ground ray, damage over time, a tag spawner with `Debris`, save-on-player-exit,
  tween cancellation, attribute-driven config, low gravity. Each crosses three or four
  services: an API set can pass all twenty Tier-A lines and still fail to run
  a kill-brick — and that gap is exactly what Tier-B catches.
  The gate: **at least 60% of Tier-A + Tier-B run with zero source edits**, and a fixture that
  "passed" through a `pcall` around `NOT_IMPLEMENTED` does not count — the harness treats a stub hit
  as a failure. Negative twins: corrupted copies of three named fixtures must
  fail, each for its own reason.
- The corpus harness gained a connected server-side player and a controllable physics port. A Roblox server
  always has players, and the idioms the corpus measures are server code; an empty `Players` would measure
  the harness, not the API. Collisions for the kill-brick are injected manually: the headless corpus has no engine, and
  without this the most common Roblox idiom would stay unverified — while the fixture source
  remains exactly what a developer writes.

## [7.21.0] - 2026-09-05

### Added

- **`Humanoid` and a built-in character motor (MVP8, slice 8.6).** Health clamped to
  `[0, MaxHealth]`, `WalkSpeed` 16 studs/s, `JumpPower` 50, `JumpHeight` 7.2, `UseJumpPower`,
  `TakeDamage` (negative heals), `MoveTo`, `GetState`, `Humanoid.Jump = true`; `Died` signals (exactly once — the dead
  stay dead), `HealthChanged`, `MoveToFinished`, `Running`,
  `Jumping`, `FreeFalling`, `StateChanged`. The `MoveTo` timeout is eight seconds of **scaled**
  time: while paused the world cannot "give up" on the player's behalf.
  Movement is done by a motor behind the `IRbxCharacterMotor` interface; in the box — `UnityRbxCharacterMotor`.
  No CoreAI package had a controller of its own, and taking somebody else's would mean re-deriving every
  number of the metric contract from foreign settings — and none of them could then be
  asserted in a test. The PlayMode gate measures: 16 studs/s means 16 × 0.28 m/s ±2%.
- `Enum.HumanoidStateType` is registered **in full, per the mirror**, although the state machine only enters five
  states: an enum is a dictionary, and a script writing `Enum.HumanoidStateType.Seated` must
  fail on the `ChangeState` call, where it says what is missing — not on the enum lookup, which would read
  as "Roblox has no such state".

### Notes

- There is no passive regeneration in the class and there never will be: the mirror says directly that it is introduced
  by a **script**
  placed into the character, and it is disabled by an empty script named `Health`. Regeneration baked into the class
  would make this documented opt-out impossible.

## [7.20.0] - 2026-09-05

### Added

- **World physics (MVP8, slice 8.5): `workspace:Raycast`, `Workspace.Gravity`, `Touched`/`TouchEnded`.**
  A ray is origin + direction, **the direction length is the range**, and anything beyond 15,000 studs
  is rejected, not clamped: clamping would silently test a shorter ray than requested and return
  a miss the script cannot explain. `RaycastParams` carries a descendant filter,
  `Enum.RaycastFilterType` (exactly `Exclude`/`Include` — the mirror does not document the old
  `Blacklist`/`Whitelist`), `RespectCanCollide` and `AddToFilter`. `IgnoreWater` and `BruteForceAllSlow`
  are accepted and do nothing (no Terrain, a single broadphase) — they cannot change the answer;
  but a `CollisionGroup` other than `Default` is refused loudly, because a foreign group would change
  which parts are tested at all.
  Gravity is 196.2 studs/s² by default and applies **per body**: a world changing
  its gravity does not touch the host scene's `Physics.gravity` (DEV-6).
  `Touched`/`TouchEnded` fire on **both** parts and only from physical motion: a part
  moved by assigning `Position`/`CFrame` is not a touch in the mirror — nor here.
- **The mod package's first PlayMode folder** (`Assets/CoreAIMods/Tests/PlayMode/RbxApi/`) and a pump on
  `FixedUpdate`. A force applied on a render frame would be applied a varying number of times per
  simulated step — parts would fall at an FPS-dependent speed.
- **MVP11, admission port.** `IActorAdmissionProvider` with `ActorCredential`/`ActorAdmissionResult`:
  the result cannot be built in a dangerous shape — "admitted" without a context, with the host's unrestricted rights,
  or a denial without a reason are rejected in the constructor. There is no implementation in CoreAI and there never
  will be: "admit everybody" is exactly the hole the port exists for.
- **Seventh package `com.neoxider.coreaimirror`** (skeleton, `defineConstraints: ["MIRROR"]`) and a boundary
  test: only this package may reference Mirror, and no `.cs` outside it writes
  `using Mirror`. The check reads files, not loaded assemblies: an assembly that fails to compile
  is absent from the domain — and such a test would go silent exactly when it must scream.

### Fixed

- The `WorldRoot:Raycast` and `Workspace.Gravity` stubs were removed, and the "not yet implemented" probes moved from
  tests
  to live examples (`HumanoidStateType`, `RunService:BindToRenderStep`) rather than deleted:
  a test that fails on success is fixed by moving, not by cutting.

## [7.19.0] - 2026-09-05

### Added

- **`Players`/`Player` in full (MVP8, slice 8.3).** `GetPlayerByUserId`, `GetPlayerFromCharacter`,
  `Kick` (reason `CreatorKick`), `Name`/`DisplayName` via the `IRbxPlayerProfileProvider` port (a synthetic profile by
  default), the empty `Backpack`/`PlayerGui`/`PlayerScripts` containers
  Roblox creates on join. Everything beyond the slice — ban APIs, appearance loading,
  the social graph — stayed a loud stub marked "not planned": a silent `nil`
  instead of a platform answer is worse than an honest refusal.
- **`TweenService`, `TweenInfo` and animation enums (MVP8, slice 8.4).** A complete `Play`/`Pause`/`Cancel`
  state machine, 11 easing styles, `repeatCount`/`reverses`/`delayTime`,
  `Completed(PlaybackState)`, cancellation of the previous tween on a same-property conflict.
  The driver lives on the scheduler's `Heartbeat` and counts **scaled** time, so
  `timeScale = 0` freezes tweens exactly like `task.wait`. Engine classes stay unaware —
  property writes go through the `RbxTweenPropertyHost` seam.
- Compatibility corpus: `TAC-019-tween-create` moved from "failing" to **"works unedited"** —
  the canonical `TweenService:Create` + `TweenInfo.new` + `Completed` idiom now executes as written.

### Fixed

- **The `PlayerRemoving` handler could not read the leaving player.** The mirror describes this
  event directly as the place where player data is saved to a `GlobalDataStore` — with
  `player.UserId` as the key. Signals in CoreAI are deferred, so by the time the handler runs the `Player` is already
  destroyed, and only a "tombstone" allowed reading it — covering exactly three members (`Name`/`ClassName`/`Parent`).
  The canonical "save on exit" handler failed on its very first
  line, and since a callback error goes to the mod's error stream rather than outward, it looked like
  "the handler wrote nothing". Now the tombstone allows **any read** — but still only on the instance
  handed to the handler, and read-only: writes, method calls
  and reads of any other destroyed instance are refused as before.

## [7.18.0] - 2026-09-05

### Added

- **Value objects (MVP8, slice 8.1).** `IntValue`, `NumberValue`, `StringValue`, `BoolValue`,
  `ObjectValue`, `Vector3Value`, `CFrameValue`, `Color3Value` — with the `Value` property, the
  `Changed` signal and world-packet support. The last is not a trifle: the serializer **rejects** unknown
  classes, so without it any saved world with `leaderstats` would stop loading.
  The plan prescribed leaving three datatype classes as stubs, but the mirror documents all eight
  as full-fledged — all eight were built.
  `leaderstats` is absent from the mirror: it is **a Roblox convention, not an API**, and it is recorded
  in the class documentation as such, so the convention is not mistaken for a guarantee.
- **`CollectionService` (MVP8, slice 8.2).** `AddTag`, `RemoveTag`, `HasTag`, `GetTags`, `GetTagged`,
  `GetAllTags`, `TagAdded`/`TagRemoved` and per-instance signals — on top of the existing tag
  storage, with no second store. Pinned from the mirror with quotes: a repeated `AddTag` does not fire
  again, and already existing instances do **not** raise the event at subscribe time.

### Fixed

- **A value write moved the revision twice, and an empty write — once.** The setter itself moves the revision
  strictly on a real change, while the Lua binding called `RecordMutation` on top unconditionally.
  Only the second case was visible; nobody caught the double count on the normal path because there was no
  "exactly one" test — only checks that the revision does not change. The revision is responsible for denying
  stale writes and for marking changed objects during MVP12 replication, so a phantom
  increment would mean a broadcast empty update plus a denial of a write that conflicts with nothing.
- **Signal-argument marshalling handed Lua `nil`** for long, CFrame and Color3: `Changed` on three of the
  eight Value types would arrive empty.

## [7.17.0] - 2026-09-05

### Fixed

- **After switching to the fallback provider, memory silently stopped working.**
  `LlmPipelineInstaller.BuildSecondaryHttpClient` built the client with an empty store even though
  `memoryStore` was in scope. The role prompt kept promising `memory`, the model kept
  calling it, and every call was cut out without executing: the agent works, memory is never written, no errors.
- **The live-test harness hid the same problem.** The wrapper returned a client without a store under the
  WebGL target and dropped the allowed streaming settings everywhere else. Now, with a live backend and no
  rebuild path, it throws instead of returning quietly.

### Added

- **The "prompt — tools" contract is pinned by a test.** Every tool name the role's system
  prompt tells the model to call must be a tool CoreAI actually provides. The check looks
  only at call phrasings: the first version caught any snake_case and produced six false hits —
  an argument value, a sub-action, a **negative example** ("never call made-up
  `game_rules`") and payload field names. A check that screams at everything will be disabled.
- **The live scenario names the cause, not the symptom.** A failure used to look like "expected 40
  parts, got 0". Now a dedicated check catches "the model made zero calls" and directly
  distinguishes two identical-looking failures: a weak model wrote the call as prose, or the tools never
  reached the request — those are different investigations. **Prose-call parsing was deliberately not added:** a tool
  call is a protocol, and a guessing
  error would execute something the model never asked for.
- **Per-role MCP residency defaults.** `McpToolResidencyPolicies.Lean(...)`: permanently resident are
  `read_skill` and `memory` — without them the agent cannot even start looking for the rest — and a role pins
  its own with a single line, e.g. `Lean("execute_lua", "manage_mods")` for the programmer. The library
  default stays "everything native" so existing compositions do not change.

### Measured

- Live run on a real model (`qwen2.5-vl-3b-instruct`, LM Studio): **7 of 9**. The eighth is the model's
  limit: the 3B writes `execute_lua('...')` as prose instead of a call. The `ling-3.0-tiny` reasoning model is
  unfit for agent scenarios: asked to answer with a single word, it spent 387 of 411 tokens
  on thinking and never followed the instruction.

## [7.16.0] - 2026-09-05

### Fixed

- **Assistant replies were glued together — the stream had no message boundary.** One request produces
  SEVERAL replies: after each tool round the model speaks again, but it leaves outward as
  one continuous stream of chunks. The `AiOrchestrator` accumulator appended `chunk.Text` back-to-back, and
  the glue landed both in the role history and in `ApplyAiGameCommand`. In production it read as
  "Check yourself:**Turn over — waiting for the student's reply on the card.**" — a colon glued to a capital
  letter, two different messages in one line.
  The contract was fixed, not the display: the boundary cannot be guessed from punctuation — a reply may well end in
  a colon and may well start with a lowercase letter, so any heuristic is wrong in both directions and
  makes the defect unreproducible.

### Added

- **`LlmStreamChunk.StartsNewMessage`** — a flag meaning "this chunk starts the NEXT reply of the same
  stream". `MeaiLlmClient` sets it EXACTLY on the first visible chunk of every tool-loop iteration,
  except the very first one (and before the tool-free final turn). `AiOrchestrator` uses it — and only
  it — to insert an empty line into the accumulator, appending exactly what is missing: a reply that already
  ended with a paragraph gets no extra blank line. A chunk without the flag behaves exactly as
  before, so consumers unaware of the field lose nothing.

- **`StreamedMessageJoiner`** — the single owner of the reply-splitting rule. There are three accumulators:
  the orchestrator (history and `ApplyAiGameCommand`), the chat panel (full answer text) and consumers outside
  CoreAI. While the rule lived as a copy in each, the copies drifted apart: two treated a whitespace-only accumulator
  as "already split", the third appended a blank line to it. Such a divergence does not fail
  a test — it silently changes what the student reads. Now `AiOrchestrator` and `CoreAiChatPanel` call
  one helper, and external consumers receive it as part of the stream's public contract:
  `Docs/STREAMING_ARCHITECTURE.md` shows it in the example instead of `label.text += chunk.Text`.

## [7.15.0] - 2026-09-05

### Fixed

- **The memory gate measured the garbage collector, not the program — and failed everything, including twenty actors.**
  `heapSlopeMegabytesPerMinute` was built from `GC.GetTotalMemory(false)` readings, i.e. live
  objects **plus not-yet-collected garbage**. A collection landing inside the window collapsed the value, and the slope
  came out negative: three identical runs at one hundred actors gave −45.6, −70.4 and −93.3 MB/min against
  a +1 budget. The noise exceeded the threshold 3–48x, and the sign was unstable.
  The gate now stands on two reproducible numbers: retained memory (both window ends taken
  after a full collection with finalizer drain — 0.13 MB spread) and allocations per actor per frame (**0.00 bytes**
  spread). The slope remains in the report for reference and decides nothing anymore.
- **Chat intake denied a hundred actors because of a 64-slot default.** `MaxPending` is a hard
  refusal, not backpressure: an actor past the limit is turned away before any work. On a synchronous
  burst of one hundred actors, 96 of 600 requests were refused.

### Added

- **`AiOrchestrationQueueOptions.ForActorCount(n)`** — queue size and lane count are derived from the
  expected actor count instead of staying a small-session constant. Plain construction
  without this method is unchanged.
- **`Debris:AddItem` — the first slice of MVP2.5 (MVP8).** The service stopped being a stub: `AddItem(item,
  lifetime = 10)`, a hard cap of 1000 objects with instant eviction of the oldest, a rights
  check **at call time** and again at fire time — if ownership changed after scheduling,
  the destruction is declined, one line is logged, the canonical state does not change.
  The caller's identity comes from the trusted `ActorContext`, not from a Lua argument.
  The semantics were checked against the local mirror of the Roblox docs: lifetime there is a **maximum**, not an exact
  duration, and the one-thousand cap is pinned with a quote.

### Measured

- **Two hundred actors pass the 60 Hz frame budget, the memory gate and the chat gate**: 400 requests offered,
  400 served, zero refusals, p95 end-to-end latency 1346 ms against a 5000 budget. Before these fixes not a
  single ladder rung passed, including twenty actors.
  The 4 ms budget at two hundred still does not hold (median 7.37 ms) — that is a 240 Hz-level goal. **This is the
  CoreAI limit, not a deployed system's**: the rig runs a fake provider with a 100 ms delay,
  while measurement on a real one showed p95 17.4–38.5 s on a single lane. No player-count claims may be made
  publicly from these numbers. Analysis — `dev-docs/CAPACITY_UNBLOCKED_2026-09-05.md`.

## [7.14.0] - 2026-09-05

### Added

- **A multi-document skill reads in parts.** `read_skill(name)` now returns the **entry
  document plus a table of contents** for the rest, and `read_skill(name, section)` brings a single section. A skill of
  five documents no longer arrives as one lump for the sake of one paragraph. A skill from a **single** source
  returns exactly as before — no table of contents, no section marker.
  This is the third disclosure level, as in harnesses like Claude Code, but with one deliberate difference:
  there the agent follows a `references/*.md` link with its own file tool, while a CoreAI agent has no file
  system — a link would be dead text, so the second level was made an argument.
  Tool schemas are served on **every** level: a reader that took a single section must still know
  what it may call.
- **MCP tools can be made dynamic instead of permanently resident.** Every tool
  is now either `Native` (as before, in `tools/list`) or `Dynamic` — not in the list, reachable via the
  `coreai_tools` broker (`list` / `describe` / `call`). Two override channels: the host policy (a function) and the
  `COREAI_MCP_NATIVE` / `COREAI_MCP_DYNAMIC` variables. Priority: explicit NATIVE >
  explicit DYNAMIC > host policy > default. **The default is unchanged**: a composition configuring nothing behaves as
  before.
  Measured on a real composition: `tools/list` — **9,324 bytes vs 768** with all dynamic,
  down 91.8%. Hiding from the list saves context; it is **not access control**: a tool
  called by name directly still works.

### Fixed

- **Half the per-frame garbage in the signal phase.** Every signal firing created a new stream
  record: at twenty actors that is 1200 creations per second for handlers that never
  yield. Records of finished handlers are now returned to a pool with a full reset of
  every field — one mod's state cannot leak into another. A failed handler's record is **not** returned to the pool, and
  the generation counter deliberately keeps growing: otherwise a stale
  timeout record could wake somebody else's tenant. The pool does not count toward the emergency thread cap.
  Measured: 103.1 → 51.3 KB per frame at 20 actors, 263.6 → 132.0 at 50.

## [7.13.0] - 2026-09-04

### Added

- **Clocks, and time can be overridden.** `time()`, `os.time()`, `os.clock()`, `tick()` and
  `workspace:GetServerTimeNow()` arrived with Roblox names and semantics, but take their values
  not from the system clock directly but through the `IRbxClockSource` port. A game plugs in its own source
  with a single constructor line — accelerated days, deterministic replays, server clocks.
  The side benefit matters more than the feature itself: `GetServerTimeNow` monotonicity is now verified by a test
  that hands it a backwards-stepping source instead of moving the machine clock.
  `os` here is **not** the standard library: the sandbox holds a table of exactly `time` and `clock`,
  verified by pair count, while `execute`/`remove`/`rename`/`exit`/`getenv`/`tmpname` stay nil.
  `tick()` is marked legacy and warns once per mod, not per call.
- **`RunService` topology queries.** `IsServer`, `IsClient`, `IsStudio`, `IsRunning` are no longer
  loud stubs and answer through a swappable `IRbxRuntimeTopology` — MVP11 will swap the source without
  touching the Lua binding. `BindToRenderStep`/`UnbindFromRenderStep` remain stubs: that is a binding
  to the render step, not topology.
  `IsClient()` returns **false**, and that is not a simplification: per the Roblox documentation `IsClient` describes
  a script context, not a session, and CoreAI mods are server-side. The original task assumed
  the opposite and was corrected against the documentation mirror.

### Changed

- **The roadmap was brought back to the MVP2 truth.** It claimed the clocks, the topology and the Tier-A corpus
  gate "remain". The gate stood and was verified all along (30% threshold, actually three times higher);
  clocks and topology now exist. Also recorded: the G10 capacity gate cannot be closed by code — with a provider p95 of
  17.4–38.5 s and a single lane, forty requests cannot fit into 60 seconds under any
  implementation.

## [7.12.0] - 2026-09-04

### Added

- **Guard observability seam — groundwork for the MVP2 frame gate.** The acceptance manifest
  recorded that the frame budget cannot be honestly measured: the production path exposed zero counters,
  and reading a private field via reflection means bypassing the very path being measured — such a number
  is worth nothing. Now `LuaCsExecutionGuard` takes an `ILuaCsGuardObserver` through the plain
  constructor (and through `LuaCsScriptEngine`, i.e. via the production composition), and after every
  guarded execution hands over a `LuaCsGuardExecutionRecord`: steps charged, ticks, whether execution ran
  to completion and which budget tripped — steps, timeout or memory. Without an observer the path does not change
  at all: one field read and one null check, no allocations.
  The trip kind is written by the hook itself at throw time, not by parsing the error text — a forged `error()` from a
  mod
  cannot swap the classification.
- **The seam gives a lower bound, not an exact counter, and that is pinned by a test.** The hook fires once per
  `HookInstructionBatch` instructions and charges the whole batch, so a body shorter than the batch honestly
  reports zero. `ShortBodyBelowTheHookBatch_ReportsZeroSteps` pins this as the contract: anyone
  deriving a frame budget from these records must treat `Steps` as a batch-granular lower bound.
- **Regression test for telling cancellations apart from provider failures.** The 2026-09-01 G10 measurement showed
  23 provider failures that were absent from the LM Studio log: those were our own cancellations, which
  `MeaiLlmClient` reports as an unsuccessful result with `ErrorCode = Cancelled`, while the measuring client counted
  any unsuccessful result as a backend failure. The code was fixed back then, but without a test — and every
  capacity conclusion stands on that counter. `G10CancellationClassificationEditModeTests` closes all
  four boundary outcomes, including the negative twin (a genuine backend error never becomes a
  cancellation) and an `Ok` with an empty body that would otherwise inflate the served share.

## [7.11.0] - 2026-09-04

### Fixed

- **Replacing a role's tool list silently disabled all of its skills.** `SetToolsForRole` returned
  `read_skill` and `call_skill_tool` only if the role had a live catalog registered, which appears
  only with skill authorship enabled. For an agent built with a plain `WithSkill(...)`, both proxies
  simply vanished, and no skill tool could be called anymore. There was almost nothing to notice it by:
  `call_skill_tool` answers a missing tool with a plain result, not an exception, so the model
  read "not found", apologized in prose and moved on — from outside only the missing action was visible.
  Now the proxies survive replacement regardless of the catalog
  (`ReplacingARolesTools_KeepsTheSkillMetaToolsReachable`).

### Added

- **A skill can consist of several files.** `SkillSet.FromFiles` and `SkillSet.FromTextParts`
  assemble instructions from multiple sources in order, each under its own
  `## file-name` heading, empty parts skipped. The inspector `SkillSetAsset` gained a list of
  extra `TextAsset` entries — the surface people work with without code. The join rule is one
  for both paths (`SkillSet.JoinInstructionParts`), and the test requires the asset and `FromTextParts` to yield
  an identical document: otherwise the same skill would read differently depending on which path
  built it.
  A skill from a **single** file keeps its text byte-for-byte and gets no heading — otherwise every
  existing asset's instructions would have been silently rewritten.
- **The tool-availability contract is pinned by tests.** A skill tool is callable at any moment; only
  the instructions are deferred. Verified: a tool works without a single `read_skill`, reading one skill
  does not block another skill's tools, the catalog in the system prompt carries only names and descriptions without
  instruction bodies, and a skill added after the proxy was built (the model wrote it for itself)
  is callable immediately.

## [7.10.0] - 2026-09-04

### Added

- **A framework game can define its own materials and swap them live — `MaterialVariant`.**
  Forty-five `Enum.Material` values were the ceiling: there was no way to add your own material or swap one
  on a part mid-game. Now the Roblox mechanism works: a `MaterialVariant` instance in
  `MaterialService` with `BaseMaterial`, `ColorMap`, `NormalMap`, `RoughnessMap`,
  `MetalnessMap`, `StudsPerTile`, and a part picks it via the `BasePart.MaterialVariant` string.
  No custom API and no new `Enum.Material` values — the same script runs in
  Roblox. Map paths are plain project `Resources` paths, so "your own texture set" means dropping
  files in and naming them from Lua. An unset map inherits from the base material, so a variant
  that only changes color takes three lines.
- **Editing a live variant repaints the parts wearing it.** Changes to maps, `BaseMaterial` or
  `StudsPerTile` reach every part wearing the variant; same on rename,
  deletion and reparenting of the variant itself. The shared `Material` is edited in place, not reallocated,
  so no part needs touching.
- **Variants survive world saves.** Both the `MaterialVariant` itself and the part's reference to it travel
  in the world packet; the field is optional, so packets written earlier read unchanged
  (`ReadPackage_WorldJsonWithoutMaterialVariantKeys_DeserializesWithNullVariant`). A packet where a part
  references a nonexistent variant, or where a variant has a dishonest `BaseMaterial`, is rejected with
  a clear error.
- **A live render proof instead of trusting the mock.** Rendering EditMode tests run a fake texture
  loader — that verifies the wiring, not the pixels. `RbxMaterialVariantRenderPlayModeTests`
  photographs three slabs (plain Brick, Brick with a grass-map variant, plain Grass) and requires
  the variant part to leave brick behind and stand next to grass. Measured: brick (155,119,106),
  variant (76,94,62), grass (94,106,61). Snapshot — `artifacts/materialvariant-render.png`.

### Changed

- **An unknown variant name is not an error.** A part naming a nonexistent variant renders with
  its plain `Material`; diagnostic magenta remains only for a material missing from the
  catalog entirely.
- **The packaged-set documentation was brought back to the truth.** `RBX_API.md` and `TEXTURE_MATERIALS.md`
  still claimed the package holds six CC0 sets, while since 7.9.0 there are thirty-six.

## [7.9.0] - 2026-09-04

### Added

- **The package includes all 36 CC0 sets, not six.** The catalog shipped inside the package described
  six materials, while the project override described all thirty-six; so for a consumer who
  did not import the sets themselves, thirty of thirty-six materials fell back to the procedural shader.
  Now `Resources/CoreAIRbxTextures` holds all sets in 1K (Color, NormalGL, Roughness and Metalness
  where the source provides it), and `RbxMaterialTextureCatalog.asset` describes them all.
  Verified like this: the project override was removed from the project entirely, after which all 36 materials were
  photographed again — the picture did not change, meaning the package really serves them, not an ignored folder.
- **The `CoreAI/Materials/Rebuild packaged catalog from packaged textures` command.** Rebuilds the
  packaged catalog from whatever lies in the folder, applying the same surface profiles. Adding a
  set is now two steps: drop the maps in and run the command.
- **A guard against runtime-list vs catalog drift.** `PackagedTexturedMaterialIds` is a handwritten
  list next to a generated asset, and such a pair already drifted apart silently in this repository.
  `PackagedTexturedCatalog_MatchesRuntimeTexturedListExactly` requires the "name → value" pairs to match
  exactly in both directions.

### Changed

- `RbxMaterialCatalogEditorUtility.MergeCatalogAt` takes a path: the same merge now builds
  both catalogs — the project override and the packaged one.
- Materials that previously had no packaged set (`Concrete`, `DiamondPlate` and the other
  thirty) take the textured path instead of the procedural one. The procedural implementation is kept for all of
  them as a fallback: the "every textured material has a procedural twin" contract
  is still verified by a test.

### Known cost

The packaged texture folder grew from 15 MB to 113 MB on disk; resident after load — about 99 MB
versus ~15 MB before (compressed BC formats with a mip chain). Git LFS was deliberately not used: the package
installs via a git URL through UPM, and a consumer without LFS installed would receive
pointer files instead of textures, i.e. materials would break silently.

`RbxTextureMaterialProvider` creates one shared material per catalog entry on the first created
part, and the catalog holds direct texture references, so these ~99 MB are paid regardless of how many
materials a scene actually uses. Storing paths instead of direct references and loading a texture
on first use of a material would make the cost proportional to the scene — recorded as TODO in
`dev-docs/MATERIAL_DEFECT_AUDIT_2026-09-04.md` and worth doing before serious WebGL work.

## [7.8.0] - 2026-09-04

### Fixed

- **Rbx parts received no direct light at all.** The project renders Forward+ (`Assets/Settings/PC_Renderer.asset`,
  `m_RenderingMode: 2`), and URP 17 in this mode serves the main
  light through the clustered light loop — the pass must declare
  `#pragma multi_compile _ _CLUSTER_LIGHT_LOOP`, as the URP package's own `Lit.shader` does.
  `RbxTexturedSurface`, `RbxProceduralSurface` and `RbxProceduralTransparent` lacked this line,
  so the non-clustered variant compiled and `UniversalFragmentPBR` never saw the sun. Everything
  was lit by ambient only — no sun and no cast shadows, in the editor and in the player. The bug
  looked like a "flat picture", not a failure, which is why it went unnoticed for so long.
  Slab measurement before and after: Sand `77,67,55` → `227,177,120`, Grass `44,53,41` → `125,135,69`.
  The regression is closed by `RbxShaderClusterLightLoopEditModeTests`, which parses every shader
  into `Pass` blocks and requires the keyword in each pass calling the URP lighting entry point.
- **`AdoptWorldObject` returned a wrong `Size` under a scaled ancestor.** It read
  `transform.localScale`, which ignores the ancestor scale, so an adopted part inside
  a part scaled via `Size` reported a size the user does not see.
  Now `lossyScale` is used; covered by `AdoptWorldObjectScaleEditModeTests`.
- **`Grass` shipped as a defective texture.** `Grass005` is a flat green felt: albedo spread
  8.5 with a normal map too weak to draw blades. Replaced with `Grass004`, tiling
  lowered from 7 to 4.5 studs (at 7 the blades shrank below a screen pixel).

### Changed

- **The CC0 material catalog was rebuilt: sixteen of thirty-six sets replaced.** Each
  `Enum.Material` was photographed in a separate frame on three shapes (slab, cylinder, sphere) and inspected; the
  verdict
  rested both on source measurement (albedo spread and normal-map deviation) and on the render itself.
  Worst cases: `Leather037` with an albedo spread of 0.37 out of 255 — effectively a flat fill;
  `Fabric081C` at 0.77; `Snow015` — white mossy stone instead of snow; `RoofingTiles013A` — a grid of
  squares instead of roof tiles. Tile widths and normal strengths were retuned together with the replacements: fine
  grain at 13–16-stud tiling drops below a screen pixel, and that was half the reason for
  the "flat" look. Details — `dev-docs/MATERIAL_DEFECT_AUDIT_2026-09-04.md`.
- **A single "material → CC0 set" table.** The mapping lived in two places — the
  ambientCG loader and the local-catalog importer — and silently diverged when the defective sets were replaced
  in only one of them. Both sides now read `RbxCc0TextureSets.Sets`; the divergence is closed
  by `RbxCc0TextureSetsEditModeTests`.
- **World Lua bindings moved to studs.** `coreai_world_pos` and `coreai_world_raycast` gave and
  took raw Unity meters, while the whole Rbx API works in studs — a 1/0.28 ≈ 3.57x
  discrepancy when mixed with `Part.Position`. Covered by `WorldBindingsStudUnitsEditModeTests`.

- **The request allowlist that cut off all skill entries no longer stays silent.** The skill catalog lives in a
  cacheable system prefix and keeps telling the model to go through `call_skill_tool`. If
  a specific request's allowlist names neither the meta-tools nor the skill's own tools,
  the model obeyed the prefix, got "Unknown tool" and wasted the turn — while a human only saw
  that nothing happened. The request still stays exactly as the host built it, but
  the contradiction now lands in the log immediately instead of surfacing on a live run.

### Added

- **The `CoreAI/Materials/Apply import policy to packaged textures` command.** The packaged texture metas
  live in the repository and were correct only because someone once set them by hand; a new map
  arrived with Unity defaults — roughness as sRGB, normal map as a color texture.
  The command runs the packaged folder through the same import policy as the local catalog.
- **Packaged-texture import settings brought under one policy.** All sixteen maps in
  `Resources/CoreAIRbxTextures` were run through the same policy as the local catalog: anisotropy 8,
  an explicit 4096 ceiling and a WebGL override at 1024. Previously there was no platform block at all, so
  the WebGL build shipped full size.

## [7.7.0] - 2026-09-04

Version aligned with `com.neoxider.coreaiunity` 7.7.0 (feed snap-back after a human action
in the feed itself — a Unity-layer change). No core changes of its own in this release.

## [7.6.0] - 2026-09-03

Version aligned with `com.neoxider.coreaiunity` 7.6.0 (request-cancellation policy on panel disable —
a Unity-layer change). No core changes of its own in this release.

## [7.5.0] - 2026-09-03

> Numbers 7.3.0 and 7.4.0 are taken by chat-feed-mode releases on `main`; this
> branch's work, previously tagged 7.3.0 and 7.3.1, was never published outward and is included
> in 7.5.0 in full.

### Added

- **Material surface profiles `RbxMaterialSurfaceProfiles`** — per-`Enum.Material` tile width in
  studs, normal strength, roughness multiplier and `Part.Color` influence. The catalog importers
  (`RbxMegascansCatalogImporter`, `RbxAmbientCgCatalogDownloader`) stamp them
  automatically. The `CoreAI/Materials/Retune surface profiles (tiling + relief)` menu command
  reapplies the table to already built catalogs (packaged and project override).

### Changed

- **Tiling and relief are no longer identical across materials.** The importer used to leave every entry
  at the default 8 studs per tile and normal strength 1, so courtyard cobblestone, a brick wall and grass
  repeated at the same frequency and the whole scene read as flat. Now stone and soil get
  a large tile (Rock 18, Ground 16, Cobblestone 14), masonry a medium one (Brick and Slate 10, Limestone and
  Granite 12), metal and fabric a small one (Metal 3.5, Foil 3, Leather 3.5, Fabric 4); relief is boosted where
  it exists (Cobblestone 1.5, DiamondPlate 1.5, CrackedLava 1.5, Rock 1.4) and muted on smooth surfaces (Marble 0.55,
  Plaster 0.8, Metal 0.85). `Part.Color` influence also became a material property:
  metal and basalt tint weakly (0.45–0.55) so color does not eat the texture, fabric, carpet and plastic
  — almost fully (0.85–0.95), `Neon` and `ForceField` entirely. The manual tuning of the packaged
  CC0 catalog (Wood 10, WoodPlanks 8, Brick 10, Cobblestone 14, Metal 3.5, Grass 7 tiles; their
  roughness 0.68–0.82 and color influence 0.45–0.7) is kept as the table's anchors and pinned by
  `RbxMaterialSurfaceProfilesEditModeTests` — only normal strength changed in the packaged catalog.

### Included in 7.5.0: work called 7.3.1 on the branch (2026-09-02)

### Fixed

- **A model turn with a native tool-call no longer hangs forever in the WebGL player after
  `execute_lua` / `manage_mods`.** Reproduced in the browser on the 7.3.0 player via a scripted
  G11 proxy response (`POST /control/script`): the tool executed (`SUM_PROBE x=4` in the console),
  but the trace broke off at `[ToolPolicy] execute_lua: step=invoke-started async` — no result,
  no second model request, "Processing…" until manual cancel. Same cause as in 7.0.5, only one
  floor down: on the `LuaTool` → `LuaCsGameToolExecutor` → `ConfirmedWorldMutationGate` path the body
  genuinely suspends (the pre-mutation autosave goes through `UniTask.Yield`), and the continuations
  after it were written with `ConfigureAwait(false)` and left for a nonexistent thread pool.
  All seven `ConfigureAwait(false)` in `LuaTool`, `LuaCsGameToolExecutor` and `DelegateLlmTool` were removed.
  That alone is not enough: the first continuation after the tool body belongs to MEAI (`AIFunctionFactory` awaits the
  delegate task with `ConfigureAwait(false)` inside the binary). The new
  `MeaiToolTaskBridge.Publish(task)` completes the task handed to MEAI with the
  `SynchronizationContext` cleared, and the MEAI continuation runs inline on the same call stack;
  `execute_lua` and `manage_mods` publish their result through the bridge. Host async delegates in
  `DelegateLlmTool` must do the same (`Docs/MEAI_TOOL_CALLING.md` §3.2).
  Tests: `MeaiToolTaskBridgeEditModeTests` (inline continuation under a derived context,
  a control test "without the bridge the continuation leaves the thread", exceptions, cancellation) and
  `LuaToolWebGlPublishEditModeTests` (an MEAI call of `execute_lua` completes on the body-completion stack —
  failed before the fix). The rebuilt player was verified in the browser with the same scripted
  tool-call: result delivered, second request sent, turn finished.
- **`HttpService` in a one-off `execute_lua` returns the host's configured refusal, not a
  wait-bridge error.** Policy / security / limit refusals resolve synchronously in
  `_prepareHttpRequest` and are raised by the Lua bridge in any execution context, including chunks without
  a scheduler (mods' threads are the only ones with `task._signalWaitBridge`). A one-off chunk used to
  get "Wait bridge is unavailable" instead of "HttpService policy refused actor …".
  Test: `HttpServiceOneOffRefusalEditModeTests` (failed before the fix).

### Added

- Step-by-step tool-call trace under `LogMeaiToolCallingSteps`: `[ToolPolicy] <tool>:
  step=invoke-started sync|async` / `raced invoke|timeout` / `result-awaited` /
  `streamed-sequential-done`; `LuaTool` under `LogToolCalls` writes `executor returned success=…`.
  This exact trace localized the hang above.
- `tools/G11Proxy`: scripted responses (`POST /control/script` — a `text` / `tool_call` queue,
  served as SSE) and request capture (`GET /control/requests`), so native
  tool-calling can be verified in the browser deterministically, without a model (28 unittests).

### Included in 7.5.0: work called 7.3.0 on the branch (2026-09-02)

MVP3 persistence (in-project — MVP2.5): the world packet, autosaves before every AI mutation,
safe session replacement, all 45 `Enum.Material` with independent `Part.Color`, honest WebGL
persistence. Verified on stamp 7.3.0: batchmode EditMode 3272 / 3263 passed / 0 failed /
9 skipped per plan (`artifacts/testresults/g12.xml`); PlayMode on `ling-3.0-tiny` 114 / 110 / 0 / 4
skipped per plan; Node jslib tests 6/6 and SSE 12/12; browser acceptance G11 — PASS on the built
WebGL player (`dev-docs/G11_RUN_RECORD_2026-09-02.md`), including 45 materials via the public API,
IDBFS persistence and retry/terminal-error/chat-recovery; independent final QA —
`dev-docs/FINAL_QA_2026-09-02.md` (left open: chat throughput G10, heap budget and the
host-recovery envelope).

### Added

- **The `.world` world packet** — a versioned ZIP (`manifest.json`, `world.json`, `Mods/NNNN/`):
  an engine-free codec, stable server-authority ids, hostile-input quotas, projection of
  world-owned state only, `FileRbxWorldPackageStore` with create-once manual slots and an autosave
  ring with two-phase durability, `ConfirmedWorldMutationGate` before `execute_lua` and every
  mutating `manage_mods`, `RbxWorldRuntimeSessionController` with zero-await session replacement and
  rollback. Tools `save_world` / `load_world` (loading only via host confirmation or the
  Hub page → World Loads). Document: `Docs/CoreAIMods/WORLD_PACKAGE.md`.
- **All 45 `Enum.Material` have a runtime mapping**: six hybrid entries on ambientCG CC0 textures (Brick, Wood,
  WoodPlanks, Grass, Cobblestone, Metal) with seamless object box-projection,
  the rest procedural; an invalid id yields a visible magenta fallback, not Unity's pink
  shader. `Part.Color` tints the material via `MaterialPropertyBlock`, as in Roblox; Neon without
  its own palette — its glow equals `Part.Color`. The `ProceduralMaterialsShowcase` judging rig
  counts each material once (46 slots = 45 + fallback).
- A recipient-less `RemoteFunction` completes after 30 scheduler seconds with a refusal-style error
  — a documented difference from Roblox (there the call may hang forever).
- `BasePart.Material` / `Part.Color`, "Saving and loading a world" and `Archivable`-based rejection sections
  in `Assets/CoreAI/Docs/RBX_API.md`; the `RbxApi.txt` skill synced with the code.
- `tools/G11Proxy` — an LM Studio proxy with 503 injection / blocking / delay for browser
  acceptance G11 (21 unittests).
- **The `RbxMaterialTextureCatalog` texture-material catalog** — `RbxTextureMaterialProvider`
  no longer holds a hardcoded table: any of the 45 `Enum.Material` renders with textures if the
  catalog has an entry (albedo, normal with OpenGL/DirectX flag, roughness or smoothness, metalness
  and AO as desired, tile width in studs, own color, `Part.Color` influence, normal strength).
  The packaged catalog from `Resources/CoreAIRbxTextures` is supplemented by a local
  `Assets/CoreAIRbxTexturesLocal/Resources/CoreAIRbxTextureCatalogOverride.asset` (in `.gitignore`),
  an override entry wins per material. The `RbxTexturedSurface` shader gained AO and a
  DirectX-normal flip; box projection and the 0.10 blend band unchanged.
- The `CoreAI/Materials/Import Bridge-Megascans folder...` menu (Quixel Bridge / Fab export folder;
  DirectX normals recognized via json) and `CoreAI/Materials/Download CC0 texture sets (ambientCG)...`
  (36 verified ids, 1K/2K/4K, import settings: sRGB for albedo only, normal type, max 4096, 1024 for
  WebGL, `LICENSE.md` with provenance). Megascans are used only locally in the owner's project:
  Fab Standard License §6(b)(iii) forbids redistribution inside the package.
  Document: `Assets/CoreAIMods/Runtime/RbxApi/Unity/TEXTURE_MATERIALS.md`.
- The Hub → World Loads page shows the autosave ring (name, trigger, local time, size),
  refreshes on open and every second, and the `Load...` action goes through the same confirmation
  pool as manual slots — no direct apply and no confirmation bypass; the request
  receives the current trusted Programmer actor from the binder.
- The `list_autosaves` and `load_autosave` tools: the AI and the host see the autosave ring (name,
  trigger, time, size) and request loading a named autosave through the same
  confirmable pool as manual slots — no confirmation bypass.
- Before a confirmed world load, a safety `load_world-pre` autosave of the current world is written
  with the same confirmed-durability rule; if it fails, the load is declined and the live world is
  untouched.
- `tools/ScaleHarness` — a reproducible 20/50/100/200-actor ladder through the combat composition (orchestrator,
  `ModScheduler`, one Lua mod per actor, loopback remotes, ACL/quotas) with a frozen
  load and a `dev-docs/SCALE_CHARACTERIZATION.md` report: on the host, 100 actors fit into a
  4 ms frame and 200 into 16 ms, but the chat gate starts refusing at 100 actors, and ~4.5 KB/actor/frame
  of allocations fail the heap budget already at 20 — both defects in progress, no "200 players" claim.

### Fixed

- A bare `Instance.new('Part')` writes the default Part state to the sink on creation; previously
  the very first such Part via `execute_lua` permanently blocked all gated AI tools and
  `save_world`, because capture refused on a Part with no recorded state.
- A headless session restores camera and Part state and can load its own save;
  a camera-less scene stages a `PublishableCameraRig`.
- Autosave rotation on a backwards system-clock step no longer deletes the just-confirmed
  backup nor returns `Success` with a deleted file's path.
- Textured-material tiling is recomputed when `MetersPerStud` changes from the world packet;
  previously the scale was "baked" on first touch and textures grew 1.79x denser.
- The Hub → World page reports `Has saved state` only from the `FS.syncfs` callback, not at request
  issue time; the WebGL `LlmUnity` guard no longer scans every `MonoBehaviour` each frame.
- In the WebGL composition the container builds without `ILlmAgentProvider`, hot-swap resolves the provider
  optionally, and the in-browser local model returns a documented limitation.
- The WebGL branch of `FileRbxWorldPackageStore` (chunked-write budget) did not compile in the player
  build: registry types were used without using-directives the editor and EditMode never required.
  Added `tools/webgl_define_check.py` — compiling assemblies with WebGL defines without a full player
  build, so such errors are caught before the batch build.
- **The dead LLM-client retry in the browser (found in G11 acceptance).** After a single 503 on stream open,
  `MeaiOpenAiChatClient` wrote "retrying after 2000ms" and never sent a request again:
  the retry pause, polling and outer read timeout went through `Task.Delay`, which has no timer in single-threaded
  WebGL — chat hung on the typing indicator with no terminal error. Now all client delays
  go through `ILlmAsyncMarshaler.DelayAsync` (constructor injection or the host
  `MeaiOpenAiChatClient.DefaultAsyncMarshaler` set by the Unity installer); `Task.Delay`
  remains only as a portable fallback. The `CoreAI.Core` assembly was outside the CAIU001 analyzer scope, so
  the defect held; pinned by `MeaiOpenAiChatClientWebGlDelayEditModeTests` and a refined allowlist
  of the unsafe-primitives guard.
- `ConfigureAwait(false)` removed from WebGL-reachable paths (mod HTTP, client registry);
  LLM retries and timeouts go through `ILlmAsyncMarshaler.DelayAsync` (PlayerLoop).
- World-packet capture no longer refuses on a world-owned `Model` whose `PrimaryPart` points at a
  mod-owned part: the reference is reset in the snapshot only, as in Roblox on save, and the manifest
  gains a versioned `diagnostics` array; previously one such Model permanently blocked
  gated `execute_lua`, and the AI could not fix it. Old packets read unchanged.
- Slot and autosave names reject reserved Windows device names (`CON`, `PRN`,
  `AUX`, `NUL`, `COM1-9`, `LPT1-9`, with or without extension, case-insensitive).
- The ambientCG loader table: 20 ids pointed at the wrong surface (`Sandstone=Rock035` — black
  cave rock, `DiamondPlate=MetalPlates006` — decorative panels, etc.); replaced with
  API-verified ids, `Foil` added. After a visual pass over all 46 rig slots (front and grazing angle, 2K): `Slate` →
  `Rock022` (layered slate instead of mossy stone),
  `Rock` → `Rock028` added, `Salt` returned to procedural (ambientCG has no salt; concrete did not
  read as salt). Total: 36 texture sets, 9 procedural, no seams and no pink shaders.
- The ambientCG provenance `LICENSE.md` is no longer overwritten by a partial top-up: earlier sets'
  lines are kept and merged per material.

### Security

- **Online-readiness rung zero (per the architecture audit `dev-docs/ARCH_AUDIT_ONLINE_2026-09-02.md`).**
  ACL moved into an engine-free registry: `WorldAclAuthorizer` in `CoreAI.RbxApi.Instances` denies
  `SetAccessControl`, reparenting, property writes and `Destroy` by actor identity — Lua bindings
  are no longer the only protection. Every combat world-mutation path runs under a server envelope (plain and MCP
  `execute_lua`, the mod's main chunk, scheduler resumptions, deferred signals and
  remote handlers, cross-mod calls under the callee's actor); the AI passes no `operation_id`,
  `target_instance_id`, `expected_revision`; an operation duplicate applies once; a registry call
  without an envelope in an ACL world is denied. An inbound `SenderActorId` does not create identity: a message from
  a non-admitted bridge sender is rejected before decoding and allocations. `RemoteEvent`/`RemoteFunction`
  payloads are capped at 65,536 UTF-8 bytes and rejected with `PAYLOAD_TOO_LARGE`
  before string materialization. A single combat actor-teardown seam: `PlayerRemoving` exactly once,
  chat freed, scheduler threads killed, limit windows and client signals removed; 200
  connect/disconnect cycles leave no state. The partial-edit regression (a mod's main chunk
  denied without an envelope — ScaleHarness failed on mod load) is closed by the red test
  `RungZeroEnvelopeProductionPathsEditModeTests`. The flat `ILuaExecutor.ExecuteAsync(code, token)` seam used by demos
  and host self-tests
  receives the trusted local actor's server envelope (`LuaCsModStackOptions.LocalActorResolver`),
  not a denial. Open: an envelope for host writes during world-packet restore (see `TODO.md`).
- Lint forbids `pow()` with an unclamped base in all catalog shaders (the source of NaN blotches).
- The unsafe-async-primitives guard for WebGL covers `Assets/CoreAIMods/Runtime`.

## [7.4.0] - 2026-09-03

Version aligned with `com.neoxider.coreaiunity` 7.4.0 (`FollowIfAtBottom` feed mode — a Unity-layer
change). No core changes of its own in this release.

## [7.3.0] - 2026-09-03

Version aligned with `com.neoxider.coreaiunity` 7.3.0 ("do not touch scrolling" feed mode — a Unity-layer
change). No core changes of its own in this release.

## [7.2.0] - 2026-09-02

Version aligned with `com.neoxider.coreaiunity` 7.2.0 (chat scroll anchor — a Unity-layer change).
No core changes of its own in this release: everything below in 7.1.2 ships with it under one tag.

## [7.1.2] - 2026-08-31

### Added

- **A tool can set its own call-body limit — `ILlmTool.ToolTimeoutMsOverride`.**
  `DefaultToolTimeoutMs` is sized for a hung HTTP: no answer in 30 seconds — cut it off. But some
  tools WAIT FOR A HUMAN (a quiz card, drag-and-drop, a confirmation request) — their body
  idles exactly as long as the human thinks, and the shared limit cut them off mid-question,
  feeding the model a "Tool timed out" while the student was still reading. The only way out was
  raising the SHARED limit, i.e. removing protection from every other tool at once — which is how
  a consumer ended up with 150 seconds on any tool. Now the lever is per-tool: `null` (default) — previous
  behavior, a positive value — its own budget, `0` or less — no limit (the same
  semantics as `0` in the shared setting). The member is declared with a default implementation, so no
  existing tool needs editing. `LlmToolBase` and `DelegateLlmTool` gained it too —
  as a `virtual` property and a setter respectively.
- The override also applies at the **second** place where the same limit is enforced — the bounded
  drain of unfinished calls when a streamed turn closes (`CompleteStreamedTurnAsync`). There the deadline
  is one for all parallel calls, so the LONGEST budget among the scheduled ones is taken: otherwise
  a turn where a waiting card ran next to a plain short tool would drop the card on
  somebody else's budget, and the slot would fold into a "call did not finish" refusal while the student answered.

### Security

- A lifted tool limit does not make the turn infinite, and the code says so explicitly: the body is invoked with
  the request token, so `LlmRequestTimeoutSeconds` still tears it down (`TimeoutLlmClientDecorator`,
  and on Unity also `CoreAiChatService` via a PlayerLoop `CancelAfterSlim` — timers are unreliable in WebGL).
  There are exactly two exceptions, both recorded in the member's documentation: `LlmRequestTimeoutSeconds <= 0`
  and the streamed-turn emergency-drain path, which deliberately passes `CancellationToken.None` —
  there is nothing left above. So a waiting tool is recommended a large FINITE budget, not
  a disabled limit.

## [7.1.1] - 2026-08-31

### Fixed

- **`call_skill_tool` no longer refuses top-level tool calls.** A skill's instructions
  teach the model to reach tools through the wrapper, and the model generalizes the trick to the agent's own tools.
  The refusal arrived as a plain RESULT (`Tool 'X' not found.`), not an error: the model
  apologized in text and moved on, the action never ran and never surfaced anywhere. In the host game this
  looked like "the teacher rarely calls the quiz" — in reality it called it every time, and we refused.
  Now, on a skill-catalog miss, the name is looked up among the same role's top-level tools and
  invoked. The list arrives via callback (`CallSkillToolLlmTool.Create(skills, directToolsProvider)`),
  because at meta-tool creation time the role's tools are still being registered.
- **A rejected tool call is now visible in the log.** Name misses and calls without `tool_name`
  are logged as warnings with the available names listed. Previously they were invisible entirely, and the
  "why doesn't the model call tools" cause could only be guessed at.

### Security

- The widened call intake does not bypass turn limits: a name outside the session allowlist is still
  declined, and the meta-tools are excluded from the search — otherwise `call_skill_tool("call_skill_tool")`
  would recurse.

## [7.1.0] - 2026-08-30

MVP1 tails are closed; the MVP2 scheduler core is laid down. Mods gained rotations through familiar
Roblox properties, both game samples stopped teaching the wrong trick, and the documents again describe
what actually lies on disk.

### Added

- **`BasePart.Orientation` and `BasePart.Rotation` are wired up** — they were loud stubs. `Orientation`
  reads and writes in degrees in YXZ order (like `CFrame.fromOrientation`), `Rotation` — in XYZ
  order (like `CFrame.Angles`); both go through the existing `RbxCFrame.ToOrientation` /
  `ToEulerAnglesXYZ` decomposition, and the setter preserves `Position`. The axis order is pinned by tests that
  compare the resulting CFrame against `CFrame.fromOrientation(...)` and `CFrame.Angles(...)` and require a
  multi-axis rotation to make `Rotation` and `Orientation` DIVERGE — otherwise both bindings to one
  decomposition would pass verification unnoticed.
  The order for `Rotation` is a conclusion, not a verified parity: the offline Roblox mirror only says
  "degrees about three axes", the order is documented nowhere. Recorded as decision **D10** in the roadmap,
  so it can be re-verified rather than taken on trust.
- **The MVP2 scheduler core (`ModScheduler`)** — engine-free Domain code in
  `RbxApi/Instances/Scheduling/`. The canonical R4.2 frame order is set by a single ordered stage
  table (PreAnimation → PreSimulation → PostSimulation → waking deferred threads → Heartbeat
  → PreRender). Per R4.8, `task.defer` runs at the end of the **current** resume point, so
  the deferred queue drains after each of the six phases, not three times per frame. Zero-length
  timer readiness is counted **per stage**, not per frame: a `delay(0)` scheduled before the deferred-thread
  slot fires in the same frame ("on the very nearest Heartbeat" per R4.8), while one scheduled from the slot
  itself, from Heartbeat or from PreRender fires in the next — which preserves the
  minimum of one Heartbeat for `task.wait`. Binary min-heaps for wait/delay keyed by
  `(deadline, earliestFrame, sequence)`, a `ScheduleWaitUntil` primitive over a non-blocking completion
  token, an owning mod on every thread and `KillOwnedBy`, so a budget kill removes
  only the guilty mod while the rest finish the same frame. 19 deterministic tests on
  injectable clocks. Design and all deviations from §5.2.2 — in `dev-docs/MVP2_SCHEDULER_PLAN.md`.
- **`task.*` are connected to the scheduler and work at runtime.** `task.wait/spawn/defer/delay/cancel`
  stopped being stubs: the new `LuaCsRbxSchedulerAdapter` implements the scheduler ports on top of
  the existing `IScriptCoroutine` seam, every thread carries its owner-mod id, and the tick driver calls
  `ModScheduler.Advance` once per frame with a scaled delta. The frame order follows R4.2: scheduler
  phases → waking deferred `task.wait`/`task.delay` → the existing input pump and
  `RunService` on the Heartbeat boundary → `PreRender`. On mod unload, reload and quarantine
  `KillOwnedBy` is called — exactly where its connections are torn down, so a mod's threads never
  outlive the mod itself.
  Two defects caught only by a real in-editor run, not by compilation nor an isolated
  harness: the coroutine seam ignored resume arguments, dropping the varargs of
  `spawn/defer/delay`; and the `true` flag from a protected resume leaked into the yield continuation, so `task.wait`
  returned `true` instead of the actually elapsed time (R4.8 requires exactly the time). **Boundaries, named honestly.**
  `task.wait` works at a mod chunk's top level (the chunk runs
  as a scheduler thread, synchronously to the first yield — the same semantics R4.8 gives `task.spawn`),
  but does **not** work inside plain signal handlers: callbacks are invoked directly and are not
  scheduler threads, so `task.wait` there fails loudly and names the rung. Compatibility with the
  `coroutine` library per **R4.10 is not supported**: `task.*` accept a function or their own
  descriptor, but not a `coroutine.create()` thread, and return a descriptor rather than a native thread —
  the `IScriptEngine`/`IScriptCoroutine` seam currently cannot wrap an existing thread nor hand out its
  native value. That is MVP0 seam work, filed in `TODO.md`.
- **A golden test for whole-scene handedness** (`RbxSpaceSceneHandednessGoldenEditModeTests`). The
  Rbx→Unity bridge was proven analytically, but tests only covered single and yaw poses. Now pinned:
  "which part is on the right" agreement in both spaces, the `mod z = -(Unity z)` rule
  both ways at every trace point, and the handedness flip itself (a right-handed triple in Rbx, a left-handed one in
  Unity) — under both `RobloxSpace` scales.

### Fixed

- **An unimplemented surface now fails LOUDLY instead of pretending not to exist.** Per the
  "loud stubs" principle, an unimplemented member must report its phase and workaround. Part of the surface was neither
  bound nor stubbed and fell through into the generic "no such member" error — for an LLM that is direct
  disinformation: told the member does NOT EXIST, it invents a workaround instead of
  the implemented alternative. `ClassCatalog` gained a data-driven, inheritance-aware catalog
  of known Roblox members; it will later become the source of the generated API manifest.
  There are three statuses and they do not mix: **planned** carries a rung ("planned for MVP8"), **backlog** —
  acknowledged but not yet scheduled work, **unsupported** — a deliberate "never" (like `Terrain`).
  Only planned entries carry the phase; every entry carries a workaround hint. Closed: `Model.PrimaryPart`/`WorldPivot`,
  `Workspace.Gravity`, `Raycast`, `GetServerTimeNow`, `SignalBehavior`, `BasePart` physics and surface properties,
  `Lighting` gaps and `RunService` methods. The reverse side is kept and pinned by a test: **a typo
  still yields "no such member"**, otherwise any name error would read as "coming soon".
- **`game:BindToClose(fn)` validates its argument.** The binding used to pass `null` and never read
  argument 1 at all. Now a non-function yields `BAD_ARGUMENT` naming the received type, and a function reaches
  the previous loud MVP5 stub. The callback itself is still unimplemented — that is MVP5.
- **`BasePart.Material` is no longer unaccounted work.** The property stays a loud stub but names the
  real `MVP2 (materials catalog)` phase, backed by item 12 in roadmap §5.2.1 and the
  `dev-docs/MATERIALS_RESEARCH.md` study.
- **Samples stopped teaching world-axis binding.** `sample_lane_racer` and `sample_tetris3d`
  derive the horizontal and longitudinal axes from `CurrentCamera.CFrame.RightVector`/`LookVector`
  projected onto the ground, instead of assuming "world +X is screen-right". In Tetris
  the grid logic stayed integer and camera-independent: only positions are translated into the world.
  Both games' geometry is numerically unchanged.
- **Lane Racer no longer lets a block pass through the car at large `dt`.** Collisions were checked at the
  block's end point, so a frame after alt-tab or a debugger pause could step over the whole
  contact lane. Now it checks whether the movement SEGMENT crossed the lane this frame.
- **Tetris: gravity stopped losing the remainder and "firing" on speed switches.**
  The accumulator is decreased by the interval instead of zeroed, so the remainder is not lost; all
  accumulated intervals are processed per frame, but no more than eight, and after a long hang the excess
  is cut modulo the interval (the phase inside the interval itself is kept). The worst
  case is closed separately: one accumulator was compared against 0.6 s, then 0.05 s, so pressing S after half a
  second of normal falling released all the stored time at once and dropped the piece eight rows. Now on
  an interval change the stored fraction is rescaled (`accum / oldInterval * newInterval`), so
  switching into soft-drop and back produces no jump. Rotating the piece's cells no longer creates five tables
  per frame. The guarantee here is remainder preservation and jerk-free motion, not full framerate
  independence: the eight-step cap deliberately discards very-long-frame time.

### Docs

- **The Lua-visible surface table was reconciled line-by-line with the bindings and split into THREE
  categories** instead of two: implemented / loud stub / missing and unstubbed. This exposed that some
  members are neither bound nor stubbed — `Model.PrimaryPart`, `Workspace.Gravity`,
  `Raycast`, `GetServerTimeNow`, `Terrain`, `BasePart.Velocity`, `AssemblyLinearVelocity`,
  `Massless`, constraints and surface properties fall into the generic "no such member" error. For
  a model that is a lie: told the member does NOT EXIST, it invents a workaround instead of
  taking the implemented alternative. The table is now honest, and the runtime hole itself is filed
  as a separate item in `TODO.md`. Fixed along the way: `Model.PivotTo`/`GetPivot` were listed as
  implemented while being stubs, and their `the Model pivot follow-up` phase was not a rung at all —
  now it is `MVP2 (Model pivot)` with item 13 in §5.2.1, like `MVP2 (materials catalog)`.
- `Docs/ROADMAP.md` and `Docs/CoreAIMods/ROBLOX_API_ROADMAP.md` rebuilt from the facts: current
  package versions, MVP1 marked complete in 6.3.0 (not "Lua wiring in progress"), the `WaitForChild`
  rungs unambiguously separated (an existing child — MVP1, yield and a 5 s warning —
  MVP2), the stale `GetService` claim fixed, the Lua log service recorded as connected
  end-to-end, decision **D10** added, and the test tree in §6.6 aligned with the actually existing
  directories.

## [7.0.7] - 2026-08-27

### Fixed

- **OpenAI-compatible `reasoning_content` no longer becomes the answer text.** In a consumer's combat base,
  the model's internal train of thought was saved as the student's finished note, while the real answer
  was cut off once the budget ran out. `MeaiOpenAiChatClient.ParseResponse` now creates visible
  `TextContent` only from `message.content`; `reasoning_content`, `reasoning` and `reasoningContent`
  stay a separate `TextReasoningContent`. With empty `content`, reasoning is not used as a
  fallback answer: the consumer gets an honest empty-response, not the model's internal doubts.
- **SSE reasoning stays a diagnostics-only stream.** Reasoning deltas still count as
  real deltas and travel separately, but completing a reasoning-only stream no longer appends
  the accumulated reasoning as the final visible `TextContent`. This behaves identically under
  `ProviderDefault`, enabled and disabled reasoning mode: the mode changes the request body, not the response
  parsing rules.
- **The result's public contract now explicitly pins the storage boundary.** Only
  `LlmCompletionResult.Content` / `LlmStreamChunk.Text` are the answer for UI, commands, notes and
  history. `ReasoningContent` / `ReasoningText` are short-lived diagnostics; auto-carrying them into
  MemoryTool, ChatHistory, `ApplyAiGameCommand`, the assistant trace and other long-lived
  records is forbidden.

## [7.0.6] - 2026-08-26

### Fixed

- **`AgentBuilder` no longer raises a false `MissingSystemPrompt` when the system prompt deliberately
  arrives in every `AiTaskRequest.SystemPrompt`.** An explicit fluent contract was added:
  `WithPerRequestSystemPrompt()`: it stores and substitutes no text; it only tells the builder's
  validator that the calling code is responsible for a non-empty per-request prompt. This matters for server-side
  method layers and the cacheable request head: previously, with a correct 12+ KB prompt, the build still
  complained about an empty role, teaching the operator to distrust every warning. Indirect
  signs, including `WithOverrideUniversalPrefix()`, deliberately suppress nothing; a custom role without
  `WithSystemPrompt(...)`, without the new declaration and without a built-in fallback still gets a genuine
  `MissingSystemPrompt`. A regression was added to `AgentBuilderEditModeTests`.

## [7.0.5] - 2026-08-20

### Fixed

- **`ToolExecutionPolicy` no longer loses the continuation after a WAITING tool in WebGL.**
  7.0.4 fixed timers on this path (`CancelAfter` → `ILlmAsyncMarshaler.DelayAsync`) and one
  `RunContinuationsAsynchronously`, but the defect survived and reproduced in build b241: the teacher showed
  a quiz card, the student answered, and the teacher's turn never finished — an eternal typing
  indicator, blocked input, no second model request on the wire.
  The cause is not the timer but `ConfigureAwait(false)`: the Unity WebGL player has no thread pool, while
  `SynchronizationContext.Current` exists (`UnitySynchronizationContext`), so the continuation of
  `await x.ConfigureAwait(false)` is deemed non-inlineable and queued to the pool — i.e. it NEVER
  runs. While every tool completed synchronously there was no suspension and the defect never
  showed; the first tool that genuinely waits (the student's card answer) hung the turn
  dead. The failure is silent — not an exception but eternal waiting. It never reproduces in the editor
  at all: a thread pool exists there.
  All 18 `ConfigureAwait(false)` were removed from `ToolExecutionPolicy` — on the streamed path
  (`ExecuteStreamedAsync` → `CompleteStreamedTurnAsync`), on the batch path (`ExecuteBatchAsync`), and in
  `ExecuteSingleAsync`, including the `Task.WhenAny(invokeTask, timeoutDelay)` race: without this fix
  the 7.0.4 per-call tool timeout still would not fire in WebGL — the delay was scheduled
  correctly, but its continuation likewise left for the nonexistent pool. The same rule with the same
  wording is already recorded in `MeaiOpenAiChatClient`, `AiOrchestrator`, `QueuedAiOrchestrator`,
  `LoggingLlmClientDecorator` and `FetchSseOpenAiTransport`; `ToolExecutionPolicy` was the last file
  on the LLM path where the rule was not followed. For portable hosts without a `SynchronizationContext`
  behavior does not change: there is nothing to capture. **Important for consumers:** this fix alone is not enough if a
  waiting tool's body delivers its
  result via `UniTask.AsTask()`. The first continuation after the body belongs to MEAI (`AIFunction.InvokeAsync` awaits
  with `ConfigureAwait(false)`), and MEAI ships as a binary — so
  the host must publish the result with the `SynchronizationContext` cleared. A host does this in
  `ChatInteractiveAwaitChannel`.

## [7.0.4] - 2026-08-19

### Fixed

- **Draining deferred tool calls and the per-call tool timeout no longer hang the WebGL player
  dead.** `TaskCreationOptions.RunContinuationsAsynchronously` forbids inline resumption and
  hands the continuation to the thread pool, which does not exist in WebGL, while `CancellationTokenSource.CancelAfter`
  relies on `System.Threading.Timer`, which never ticks there: the continuation NEVER ran, and
  the deadline simply did not exist. The failure is silent — not an exception but eternal waiting:
  after an interactive tool (a quiz card, drag-and-drop, a confirmation) the student saw
  an endless typing indicator. The same defect class was already fixed in
  `FetchSseOpenAiTransport.StreamState`. Now `ToolExecutionPolicy` waits for completion without
  `RunContinuationsAsynchronously`, and both delays — the drain's outer grace deadline (`CompleteStreamedTurnAsync`) and
  the per-call tool timeout (`ExecuteSingleAsync`, the very
  `Error: Tool 'X' timed out after Nms`) — are scheduled by the host via the new `ILlmAsyncMarshaler.DelayAsync`
  (a `Task.Delay` default for portable hosts, Unity's
  `UniTask.Delay(DelayType.Realtime, PlayerLoopTiming.Update)`). The residual risk is named explicitly: a host that
  never
  set `ToolInvocationMarshaler` gets `PassThroughLlmAsyncMarshaler` → `Task.Delay` → still no deadline in WebGL.
- **Losing delays and abandoned drain tasks are observed without a scheduler.**
  `ContinueWith(..., TaskScheduler.Default)` was replaced with `await` in the shared helper: `ExecuteSynchronously`
  is a hint, not a guarantee, and TPL may put the continuation into the thread pool, which does not exist in WebGL,
  leaving the exception unobserved. A delay is now observed in every outcome, including the one where
  it won the race: `UniTask…AsTask()` translates cancellation into `OperationCanceledException`, i.e.
  a cancelled delay becomes Faulted rather than Canceled, and "cancellation is not a failure" is wrong here.
- **The defect class is closed in the tool drain and frozen elsewhere: the guard will not let new
  occurrences in clean files through.** `WebGlUnsafeAsyncPrimitivesEditModeTests` scans `Assets/CoreAI/Runtime` and
  `Assets/CoreAiUnity/Runtime` for `RunContinuationsAsynchronously`, `CancelAfter`, `Task.Delay` and
  `Task.Run`: it cuts out comments and string literals and discards only those preprocessor branches
  that are RELIABLY absent from a WebGL build (conditions are evaluated three-valued — an unknown define and its `#else`
  stay under inspection, otherwise the guard would grow blind spots). The inherited places — 12
  entries, each with a reason — still ship in the build and are handled as separate tasks; of them
  `QueuedAiOrchestrator` (3× `RunContinuationsAsynchronously`, 1× `Task.Delay`) and `LlmClientRegistry`
  (2×) are reachable in the WebGL player, i.e. the same defect still lives there. The scanner itself, the condition
  evaluator,
  the reachability markup and the exception list are covered by planted cases: without them a broken guard
  would look like "no violations found", i.e. green. A deliberate boundary: an allowlist entry is keyed by
  the "file + primitive" pair with no counter, i.e. it covers the file wholesale for that primitive —
  one more occurrence in an already listed file passes silently. A counter was deliberately rejected: it would go red
  on every edit of lines above in the file.
- **The mod log pipeline is wired end-to-end.** `LuaLogService` registers as a singleton
  `ILuaLogService` in `RegisterCoreAiMods` and threaded through `LuaCsModStackOptions.LogService` into
  `LuaCsModRuntime`: `print`/`report` are written at Print level, handler/event/load errors as
  RuntimeError, quarantine as Error. The `get_mod_logs` tool (`GetModLogsLlmTool`) is attached to the
  Programmer role next to `execute_lua`/`manage_mods`, and the MCP `get_mod_logs` tool now resolves the same
  singleton with no MCP-side changes. Previously the whole `ILuaLogService` layer was unwired, and both
  tools read emptiness.
- **Five duplicated `CoreAi_PersistFsSync` DllImports removed** (`FileLuaModStore`,
  `FileLuaModSourceStore`, `FileSkillStore`, `FileAgentMemoryStore`, `WorldStateManager`): all calls go
  through the shared `CoreAiWebGlPersistence.Sync()` (now returning `bool`), and flush errors are always logged —
  the silent swallow in the mod/skill/memory stores is gone.
- **The MCP HTTP server does not start in the WebGL player.** `CoreAiMcpServer.StartListening()` finishes with
  a log warning on `Application.platform == WebGLPlayer` instead of attempting a loopback socket,
  which is impossible on WebGL.
- **The modding documentation was brought to the Lua-CSharp stack.** FIRST_MOD, LUA_ACCESS_MODES, LUA_GAME_API,
  LUA_NATIVE_APIS, LUA_BEST_PRACTICES, LUA_SANDBOX_SECURITY, LLM_TOOLS and AGENT_BUILDER no longer reference
  removed MoonSharp-era APIs (`LuaModRuntime`, `SecureLuaEnvironment`, `log_info`,
  `GameLuaBindingsExtensibility`, `-- name:` headers); tier descriptions and budgets fixed (10 s / 50M
  steps, quarantine instead of unload), language level — Lua 5.2 + Luau downleveler, and examples with withheld
  `coreai_world_*` build APIs marked opt-in-only.

## [7.0.3] - 2026-08-12

### Added

- **Log formatting can opt out of the library and feature prefixes independently.**
  `GameLogSettingsOptions`, `RuntimeGameLogSettings`, and `GameLogFilter` expose
  `IncludeCoreAiPrefix` and `IncludeFeaturePrefix`, both defaulting to `true`.
  The optional `IGameLogFormattingSettings` contract leaves `IGameLogSettings` unchanged, so existing
  third-party settings implementations retain source compatibility and the legacy format.

## [7.0.1] - 2026-08-12

### Changed

- **A patch release synced in the package lockstep graph.** The portable core version and internal dependencies
  were updated to 7.0.1 together with the Unity 6.6 UI Toolkit fix in `com.neoxider.coreaiunity`;
  the portable core public API did not change.
- **The release gate `tools/check_positive_module_opt_in.py` was moved to 7.0.1.** The expected lockstep version
  and ROADMAP / DEVELOPER_GUIDE lines are now built from the `LOCKSTEP_VERSION` / `LOCKSTEP_DATE` constants,
  so the `Package graph (lockstep + deps)` CI job does not fail after every version bump.

## [7.0.0] - 2026-08-01

### Breaking

- **LLM and Lua moved from negative opt-out symbols to independent positive opt-ins.**
  Migrating from 6.x: remove `COREAI_NO_LLM` and `COREAI_NO_LUA` from all Scripting Define Symbols;
  add `COREAI_LLM` to targets needing provider-backed HTTP/MEAI/LLMUnity implementations, and `COREAI_LUA`
  to targets needing the Lua runtime. Without symbols remain portable orchestration/chat,
  scripted/stub clients, public tool contracts and the mandatory MEAI assemblies; both symbols yield full provider + Lua
  runtime.
  The old negative symbols no longer affect
  active code and are not supported as aliases.
- **The CI matrix is now `core` / `llm` / `lua` / `full`.** Each positive define is added to all
  platform targets and verified on Standalone/WebGL. The sandbox suite must run in `lua`/`full`,
  the LLM suite in `llm`/`full`; the FastNoLlm PlayMode uses `COREAI_LLM` because the suite name means
  no live backend, not a compile-out of the LLM layer.

### Fixed

- **All persistent role-keyed student data uses one opaque scope boundary.** The shared
  `AgentMemoryScopeKey` keeps exact legacy bare-role keys only for `AgentMemoryScope.Empty`, while any non-empty
  scope becomes `scope-v1-<full SHA-256>` with no PII in file names or logs; legacy-key to scoped
  identity migration is explicit only. The same key serves memory/chat,
  structured transcript and compacted conversation summary decorators. `ScopedAgentMemoryStoreDecorator`
  proxies `IAtomicAgentMemoryStore` onto the already computed scoped key and declares no foreign optional capabilities.
  This rules out carrying local memory and compacted context between successive students of one role.
- **The queue cancellation scope gained the same identity boundary.** `QueuedAiOrchestrator` combines the logical
  `CancellationScope` with the role's `AgentMemoryScope`; identical Teacher turns of different students no longer cancel
  each other.
  The single-argument `CancelTasks(scope)` and the compatible `CoreAi.StopAgent(scope)` now find the current identity
  via the role stored on each admitted item, so they work even when the domain scope differs from the role id.
  `IScopedAiTaskCancellation.CancelTasks(scope, roleId)` remains the explicit per-role variant.
- **The queue remembers the student identity at enqueue time.** A sync/stream work item stores an immutable
  `AgentMemoryScope`; the inner orchestrator launch, cancellation and `RecordUnstartedTurn` use this snapshot even if
  the
  host managed to switch the mutable scope provider to another student before actual execution.
- **A failed AI turn no longer vanishes from conversation memory — including before the inner
  orchestrator starts.** After HTTP 402, a timeout, an authority refusal, a cancellation during request assembly,
  a stream break, an empty answer or exhausted retries on context overflow, the model's next
  reply sees the student's original question. The production queue applies the same teardown to
  pre-cancel, pending/claimed-before-inner cancel, cancellation-scope replacement, `CancelTasks`, queue-full
  and `Dispose`; sync and streaming paths are supported.
- **One orchestration invocation or one admitted queue item makes at most one attempt to write the
  user turn.** Internal tool-roundtrips and post-overflow retries do not
  duplicate the current question nor slip it into their own retry request; an interrupted stream
  does not save a half-baked assistant answer. This is not a dedup promise for a separate external
  retry of the same logical turn: that needs `IAgentMemoryStore` to gain a stable idempotency key.
- **A history-write error does not replace the failed turn's original error.** On a successful turn the
  assistant answer is not saved separately if the matching user replica failed to write;
  on queue teardown the original cancel, queue-full and dispose outcomes are preserved.
- **The shared provider-cache prefix is separated from the personal tail.** `SystemPrompt` keeps the stable
  role/persona instructions and the role's full canonical tool contract. Per-request system
  instructions, the student's canonical/delta memory, filtered-tool availability and world
  state go after history as ordered system-tail messages, so switching student or slide
  does not rewrite the shared prefix.
- **Dynamic custom headers keep one identity snapshot for the whole outer retry loop.** One logical
  `CompleteAsync` uses identical lesson/cohort headers after a retryable result and
  `LlmClientException`; the streaming pre-commit retry likewise does not re-snapshot the mutable provider. A new
  invocation
  gets a fresh snapshot even when reusing the same `LlmCompletionRequest`.

### Added

- **`InMemoryAgentMemoryStore` for process-only host policies.** The portable backing implements a memory document,
  bounded flat chat, structured transcript, load diagnostics and atomic mutation without filesystem APIs; values
  are cloned at the store boundary, so calling code cannot mutate stored state by reference.
- **A public safe provider-specific-body API for OpenAI-compatible HTTP.**
  `OpenAiHttpOptions.SetProviderBodyParameter(string, JToken)` and `RemoveProviderBodyParameter` accept
  nested `JObject`/`JArray` without reflection/dynamic, deterministically sort object keys, preserve array
  order and work on AOT/WebGL. C# `null` removes the field, `JValue.CreateNull()` sends JSON `null`.
  `model`, `messages`, `temperature`, `max_tokens`, `stream`, `stream_options`, `tools`, `tool_choice`,
  `enable_thinking`, `thinking_budget`, `chat_template_kwargs` are protected as
  CoreAI-owned; invalid/non-object/duplicate/reserved input is rejected atomically with no JSON values/body leaking into
  exceptions. Raw `ExtraBodyJson` stays as an advanced backwards-compatible escape hatch and can still
  override reserved fields. Migration: new application code should use the safe setters; keep raw JSON
  only where the old unsafe override semantics are deliberately needed.

## [6.14.0] - 2026-07-31

### Fixed

- **HTTP 402 (the provider ran out of credits) is no longer retried: the error returns on the first
  attempt.** In a live game, one doomed request cost the student 5.4 seconds of waiting
  (`wallMs=5373 chunks=0 | HTTP error 402`). The cause was two classification losses in a row.
  First, `MeaiOpenAiChatClient.MapHttpStatus` did not know 402 and folded it into
  `LlmErrorCode.ProviderError` — the generic "unknown provider error" the whole chain treats as
  TEMPORARY. Second — and this is the main one — `RetryingStreamingLlmClientDecorator` caught the
  transport exception and hardcoded `ErrorCode = ProviderError`, discarding both
  `LlmClientException.ErrorCode` and `HttpStatus`: even correctly classified 401s (`AuthExpired`) and 400s
  (`InvalidRequest`) reached the retry predicate as "temporary" and
  were repeated. Now the decorator carries the typed code, HTTP status and `Retry-After` from the
  exception into the terminal chunk, and a permanent refusal goes up immediately without scheduling a single
  backoff pause.
- **408 Request Timeout is classified as `Timeout`,** not as a nameless provider error —
  the only 4xx a retry can genuinely cure (and one the transport already retried
  by status).

### Added

- **`LlmErrorCode.PaymentRequired` (402) and `LlmErrorCode.PermanentProviderError`** — a separate class
  of "repeating the same request yields the same answer". Other unclassified 4xx (404 "no such
  model", 405, 410, 451 …) now land in `PermanentProviderError` instead of `ProviderError`.
  The retry and fallback predicates are whitelists, so the new codes are not in them and are not
  repeated, while `ProviderError`'s meaning for existing consumers does not change: it stays
  temporary. A 402 with a quota body is still classified as `QuotaExceeded` (the same
  permanent-error class) so already pinned behavior does not change.
- Human phrases for the new codes in `LlmErrorPresentation.ForErrorCode`. The gateway-written message
  priority (`error.message` from the response body) is kept: the phrase the student sees
  arrives from the backend and is not replaced by the library's.

## [6.13.1] - 2026-07-31

### Fixed

- **A mod that calls `coroutine.resume` no longer deadlocks a WebGL player.** The bundled Lua VM is
  now stock **Lua-CSharp v0.5.6** (was a locally patched 0.5.5 build). Upstream v0.5.6 stops the
  coroutine machinery from marshalling its continuations through `SynchronizationContext`
  (nuskey8/Lua-CSharp#329, for the deadlock we reported as issue #327): Unity's main thread has a
  `SynchronizationContext`, so a suspended `coroutine.yield` posted its continuation to a thread
  that was already blocked in `GetAwaiter().GetResult()` — on desktop another thread eventually
  picked it up, on single-threaded WASM nothing ever did and the player froze. Both sync-over-async
  drives CoreAI relies on are affected: `LuaCsSecureEnvironment`'s guarded `coroutine.resume`
  wrapper and `LuaCsCoroutineHandle.Resume`. Verified against all three builds outside Unity: the
  old bundled VM leaves the resume task incomplete with one posted continuation, v0.5.6 completes
  it synchronously with none.
- **The local VM patch is retired.** The `NotifyTop` fix we carried on our own Lua.dll since 2026-07-10 (`#t` returning
  nil under the sandbox's instruction hook) landed upstream as
  nuskey8/Lua-CSharp#331 and ships in v0.5.6, so the bundled binary is an unmodified upstream build
  again — no local patch to re-apply on the next VM bump. The regression is re-verified: `#t` under
  a count hook is 3 on the new build, nil on stock 0.5.5.

### Changed

- **Lua execution is ~25% faster across the board on the new VM.** Upstream applied a lightweight async
  method builder to the VM internals (nuskey8/Lua-CSharp#330); measured on a tight numeric loop
  outside Unity, raw execution went 30 ms → 22 ms and the same loop under the sandbox's guard hook
  165 ms → 127 ms. The guard's *shape* is unchanged — an empty hook body still triples a tight loop,
  so the cost remains the hook invocation rather than the work inside it (see
  `dev-docs/LUA_PERF_AUDIT_v6.6_2026-07.md` §7).
- `IScriptEngine.EngineVersion` for the Lua-CSharp engine now reports `0.5.6`.

## [6.13.0] - 2026-07-31

### Changed

- **The hidden `gpt-4o-mini` fallback is gone: an unset model is now either an explicit error or an
  explicit decision of the backend.** `OpenAiHttpOptions.Model` no longer defaults to `gpt-4o-mini`,
  and `MeaiOpenAiChatClient` no longer copies whatever the settings hand it straight into the request
  body. It resolves the model once: a non-empty name is sent as before; an empty name under
  `LlmExecutionMode.ServerManagedApi` OMITS the `model` key entirely (the backend owns the choice
  there, and an empty string is not a model id any provider accepts); an empty name in any other mode
  throws `LlmClientException(LlmErrorCode.InvalidRequest)` naming the setting to fix. The old silent
  default was worse than a missing setting: traffic went to a model nobody selected, the invented name
  then appeared in logs, usage history and cost telemetry as if it were real, and it steered the
  client-side token estimator onto the `o200k` encoding of a model that never answered. Callers that
  relied on the implicit default must now name a model — which is the point.
  `IOpenAiHttpSettings` gained `ExecutionMode` (default-implemented as `ClientOwnedApi`) so the client
  can tell the two empty-model cases apart; existing implementations compile unchanged.

### Fixed

- **The completion result named the model the CLIENT asked for, not the one that answered.** With a
  router, a proxy, or `ServerManagedApi` (where the client asks for nothing at all) those are routinely
  different models, so every usage record and cost report attributed tokens to a guess.
  `ParseResponse` now carries the provider's `model` field into `ChatResponse.ModelId`, every SSE delta
  stamps `ChatResponseUpdate.ModelId` from the same field, and both synthetic streaming paths (the
  smooth re-emit of oversized deltas, and `FullResponseToSimulatedStreamingUpdates` used by WebGL
  without native SSE and by the stream→non-stream fallback) propagate it instead of dropping it.

## [6.12.0] - 2026-07-30

### Fixed

- **"All my parts vanished and then Lua threw an error about Workspace."** When the `RbxWorldHost`
  that owns a world is destroyed — a scene load, a domain reload during play, or leaving play
  mode — its teardown destroys the whole DataModel, and with it every part in the world. The mod
  stack does not go away: `LuaCsRbxApiBindings` captures the `InstanceRegistry` once at install
  time, so scripts keep running against a registry whose scene is gone. The next `Instance.new`
  then failed at the *parent assignment* with `PARENT_LOCKED` or `INSTANCE_DESTROYED` naming
  Workspace, which reads as a bug in the mod's own code and says nothing about the world having
  been torn down. The host now marks the registry detached on teardown and scripted creation
  fails immediately with a new `WORLD_DETACHED` code that names the lost host and tells the
  reader to reload the mods. Host-level creation (snapshot restore, service bootstrap) is
  unaffected, so a world can still be rebuilt.
- **The MCP server told every client the wrong version.** `serverInfo.version` in the `initialize`
  handshake is a hand-maintained C# constant that the release tooling never touched, so it answered
  `6.9.0` while the packages shipped `6.11.1` — the number that lands in bug reports and in a
  client's server list. `tools/bump_version.py` now rewrites `McpServerInfo.Version` alongside every
  `package.json`, and `--check` fails when the two disagree, so the drift cannot come back the way it
  came (the test that caught it had been failing, correctly, for three minor versions).
- **A refused MCP request could reach the client as a dropped connection instead of its status code.**
  The server wrote `413`/`415`/`401` and closed immediately, without reading the request body the
  client was still sending; the OS answered the unread body with a reset that discarded the response
  already in flight, so the caller saw a transport error rather than "payload too large". Refusals now
  drain the pending body first, up to 64 KB. A body bigger than that is still dropped mid-flight —
  reading it is exactly the cost the size cap exists to refuse.

### Changed

- **`// WHY:` comments pruned across every package (1065 → 958), and ~55 rambling ones tightened.**
  The convention is that a WHY records something a competent reader would still ask about; it had
  drifted into a comment on nearly every edit, which buries the few that carry a real constraint.
  Removed were the ones restating the next line, the field name, the neighbouring `/// <summary>`,
  or a standard .NET fact. Platform constraints (WebGL has no threads or timers, IL2CPP stripping),
  ordering and main-thread invariants, sandbox and admission-control invariants, and third-party
  workarounds were kept. Comments only — no code changed, verified line by line over the diff.
- **Restored 24 XML doc blocks in `MeaiOpenAiChatClient` that a previous pass had corrupted** into
  `// WHY: / <summary>` comments, and repaired 13 double-encoded em-dashes (`\u0432\u0402"` read as Windows-1251) in
  three files.
- **Two mods EditMode fixtures no longer assert diagnostics through the Unity console.** Whether a CoreAI
  `ILog` line reaches `LogAssert` depends on the process-wide `Log.Instance` and the live
  `GameLogFilter`, both of which any earlier test in the run may change, so those expectations passed
  or failed by test order. They now register a `RecordingLog` in the container under test and assert
  against it directly.

## [6.11.1] - 2026-07-30

Documentation-only release; no portable-core code changed.

### Added

- **`Docs/RBX_API.md`** — reference for the Roblox-style API a mod builds with (`Instance.new`, the
  supported classes, datatype and service globals, `Part` properties, a working mod, the bundled
  sample mods). It did not exist before, while the docs still taught the retired
  `coreai_world_*` build API in its place.

### Fixed

- **`LUA_GAME_API.md` / `FIRST_MOD.md`** no longer present the classic `coreai_world_*` build
  functions as the `WorldEdit` surface. The default composition withholds them
  (`RegisterWorldEditBuildBindings = false`) and answers a call with `LuaApiWithheldException`;
  both docs now lead with the Rbx API and scope the classic surface to opt-in hosts. The
  read-only world queries are unaffected and are marked as such.

## [6.11.0] - 2026-07-29

Unity-layer release; see `CoreAiUnity/CHANGELOG.md` for the notes (`CoreAiChatPanel.TurnStreamingBubbles`).

## [6.10.0] - 2026-07-29

Acts on fresh audits of all five packages. The headline is an MCP security hole; the rest is a long
tail of failures that were silent by construction.

### Security

- **The in-game MCP server accepted cross-origin requests.** Binding to `127.0.0.1` stops network
  access but not the user's own browser: with `Content-Type: text/plain` a POST is a "simple" CORS
  request and skips preflight, so any open web page could call `tools/call execute_lua` — and DNS
  rebinding makes the request same-origin, exposing replies including `screenshot`. Requests are now
  screened before routing (`IsLocal`, `Host`, `Origin`, JSON `Content-Type`) and authenticated with a
  bearer token, generated per run or pinned via `COREAI_MCP_TOKEN`. The server remains off by default.

### Fixed

- **Six published demo scenes ran mods headless**, so `Instance.new` produced nothing in them —
  `CoreAiHubDemo`, `LiveMechanicsDemo`, `LiveMechanicsModsChatDemo`, `WaveAutoBattlerModsDemo`,
  `MiniRpgModsDemo`, `ModdableUnitsDemo` now each carry a wired `RbxWorldHost`.
- **Editing a mod in the Hub froze the game**, and **`LLMManager.LoadFromDisk()` wiped the LLMUnity
  model registry in the Editor** — a rescan that erased the user's registered models.
- **A ChainReset past the first line no longer verifies an audit log as intact.** Truncating the tail
  and appending a forged restart used to report `Ok`.
- **A library timeout surfaced as "cancelled"**, so it read as if the user pressed Stop, and the
  timeout branch never ran; an **empty streaming response** was recorded as success while vanishing
  from history and traces; **`MutateAsync` destroyed a role's memory** when the load failed rather
  than being absent; **`game_config update` reported success** when the store rejected the write.
- WebGL: `Task.Delay` in the endpoint drain loop never resumed, wedging activation forever; seven
  unguarded `SwitchToThreadPool` calls hung tool turns; an unclamped transcript entry could crash the
  player.

### Added

- **`GameLogFilter`, `RuntimeGameLogSettings`, `GameLogDefaults`.** Portable runtime log filtering:
  `GameLogFilter` is the entry point for retuning logs while the game runs (minimum level, category
  mask, single-category toggle, snapshot, reset to the authored values). `RuntimeGameLogSettings`
  holds the live values with lock-free reads (`Volatile` / `Interlocked`), so background threads (LLM streaming) can log
  while another thread changes the filter.

### Fixed

- **`GameLogFeature.All` did not include `Metrics`.** `AllBuiltIn` was `Core|Composition|MessagePipe|
  ExampleRoguelite|Llm` (31) and `All` was 799, so "enable every category" silently muted orchestration
  metrics. `AllBuiltIn` is now 63 (adds `Metrics`) and `All` is 831. `GameLogSettingsOptions` defaults
  to `All`.

## [6.9.0] - 2026-07-29

One failure, two audiences: a sentence for the player, everything for the log.

### Added

- **`LlmErrorPresentation`** (portable core, no Unity types). Turns a failed LLM call into the two
  strings it always needed:
    - `ToUserMessage(exception)` — one readable sentence for a chat bubble. A message the BACKEND
      authored for the player wins (parsed from `error.message` in `LlmClientException.ProviderErrorBody`),
      because a gateway that already says "the teacher is unavailable, try again in a minute" knows the
      product better than this library. Otherwise a phrase per `LlmErrorCode` is used — with the
      provider's retry window folded into the `RateLimited` text.
    - `ToDiagnosticText(exception)` — typed code, HTTP status, retry hint and the raw provider body,
      for the log line next to the exception itself.
    - `ExtractProviderMessage` / `StripHttpErrorPrefix` are public: hosts that render errors themselves
      reuse the same parsing instead of string-matching `"HTTP error "`.
- Guardrails, all covered by `LlmErrorPresentationEditModeTests`:
    - JSON dumps, stack traces and bodies longer than `MaxUserMessageLength` (400) are diagnostics, not
      UI text — they fall back to the typed phrase, so a player never reads `{"error":{...}}`.
    - **A 401 body reaches neither the player nor the log.** Providers echo the submitted key back in
      invalid-credentials responses, so the redaction the HTTP adapters already apply to log lines now
      applies here too (`body=[redacted auth error body]`; the bubble shows the "sign in again" phrase).

## [6.8.3] - 2026-07-29

The real fix for "mods spawn nothing in a build", and a correction: 6.8.2 blamed the wrong cause.

### Fixed

- **Parts spawned by mods were invisible in every player build.** The parts were always there —
  active, correctly sized, collidable — they just drew nothing. URP declares
  `UniversalRenderPipelineAsset.defaultMaterial` under `#if UNITY_EDITOR`, so in a player it is null
  and `GameObject.CreatePrimitive` substitutes the **built-in** `Default-Material` (shader
  `Standard`). That material is not null — so a null check never caught it — and URP cannot render a
  built-in shader. `InstanceGameObjectBinder` now builds its default material from the active
  pipeline's own shader whenever a Scriptable Render Pipeline is present, instead of trusting the
  primitive's material; cylinders get it assigned explicitly, `Universal Render Pipeline/Lit` is in
  Always Included Shaders, and an unresolvable shader is now a loud error.
- **Correction to 6.8.2.** That release attributed this to IL2CPP managed stripping and added
  `link.xml` entries. Measured on the live editor, Standalone builds with **Mono2x and managed
  stripping Disabled**, where no managed stripping happens at all — so stripping could not have been
  the cause, and the symptom reproduced identically on Mono and IL2CPP. The `link.xml` entries are
  kept (they are correct and necessary for WebGL, which does strip at Medium), but they fixed
  nothing here.

### Added

- **The failure is no longer silent.** A part that is created but never drawn was indistinguishable
  from one that was never created, and a player has no inspector to tell them apart — the reason this
  bug survived a full debugging session. The binder now reports the first materialized part with its
  renderer and resolved shader (once, not per part), and `InstanceRegistry` gained an engine-free
  `Diagnostics` hook that reports an instance entering a tree the registry does not own — previously
  an early `return` with no log, no exception, and no object.

## [6.8.0] - 2026-07-25

Acts on the 6.7.0 audits: concurrency and cancellation fixes across the core, fail-closed build
guards, Hub state-machine repairs, and two performance changes reverted for trading a guarantee away.

### Security

- **A provider key inside a `Resources/` settings asset now FAILS the build** instead of logging
  "Building anyway". Anything under `Resources/` is packed into the player and recoverable from the
  shipped build, so this is an exposed secret. `CoreAIResourcesApiKeyBuildGuard` reports every
  offending asset. **Migration:** clear `apiKey`/`secondaryApiKey` on committed `Resources` assets
  and supply the key at runtime; the repo's own placeholder was cleared.
- **WebGL key leaks fail the build too.** `CoreAIProductionSettingsValidator` now throws for
  `ClientOwnedApi`/`ClientLimited`/`ServerManagedApi` with a non-empty key, and inspects every
  settings asset in the project rather than an arbitrary one. The streaming-config finding stays a
  warning — no secret is involved.

### Fixed

- **Queue-pump deadlock in `QueuedAiOrchestrator`.** Work was started synchronously while `_lock` was
  held, and its first statement disposed a cancellation registration, which blocks until a running
  `CancelPending` callback returns — a callback waiting for that same lock. `Pump()` now claims slots
  under the lock and starts the work after releasing it, so nothing blocking runs under `_lock`.
- **`OperationCanceledException` was retried as a provider fault** in `AiOrchestrator` (two sites) and
  `RetryingStreamingLlmClientDecorator`; caller cancellation now propagates immediately.
- **`SetTools` silently did nothing** on a chain fronted by `ClientLimitedLlmClientDecorator` or
  `LoggingLlmClientDecorator`, which never declared it and fell through to the no-op default
  interface body. `CircuitBreakerLlmClientDecorator` likewise dropped two capability queries. A
  reflection sweep test now requires every decorator to declare every virtual interface member.
- **Half-open probe slot leaked** in `CircuitBreakerLlmClientDecorator` when the inner client threw
  synchronously, wedging the breaker open.
- **Unbounded static lock tables** in `ISkillStore`/`IAgentMemoryStore` keyed by model-controlled ids
  leaked for the process lifetime and serialized unrelated store instances against each other; both
  are now per-store via `ConditionalWeakTable`.
- **Hub sub-tab lifecycle** did not fire when returning to an already-built tab, **the remove-confirm
  state machine** lost its armed row on list rebuild, and **applying settings silently downgraded**
  `ClientLimited`/`ServerManagedApi` to another mode when the user never touched the dropdown.
- **`Packages/manifest.json` corruption** in `CoreAIDependencyInstaller`: a key under `testables` read
  as installed, and inserting into an empty dependencies object emitted a trailing comma. The result
  is now validated as JSON before anything is written.
- **Endpoint registry saves are atomic** (`File.Replace`), and an `IOException` no longer escapes past
  `Changed?.Invoke()` and desyncs the UI from the in-memory state.
- **WebGL had no thread pool** yet `CoreAiChatService` and `CameraLlmTool` awaited
  `SwitchToThreadPool`, hanging the turn until timeout.
- **Editor capture leak** in `AgentCameraService`/`CameraLlmTool`, and a **main-thread marshaler hang**
  when the sync context stops pumping (now a bounded wait with a clear `TimeoutException`).
- **Editor-load side effect removed:** `CoreAIBuildMenu` no longer auto-creates default assets on
  domain load. Use `CoreAI/Setup/Create Default Assets` or `CoreAI/Settings`.
- **PlayMode suite could not finish.** A `[UnityTest]` guard called
  `Application.CanStreamedLevelBeLoaded`, which reports `false` in the Editor even for a scene that is
  registered and enabled; the resulting `Assert.Ignore` on the first `MoveNext()` wedged the test
  runner and blocked all 139 remaining tests. The guard reads Build Settings directly and yields once
  before skipping; `CoreAiChatDemo` is now registered so the test gives real coverage.

### Changed

- **Breaking (small API surface):** `ICoreAiComponentCommandExecutor.LastListedComponents` is removed in
  favour of `TryExecute(cmd, out List<string> listedComponents)`. Tool calls run in parallel, so a
  `list_components` result carried on shared executor state could be overwritten by a concurrent call
  before its own consumer read it. Implementers of this interface must move the listing to the
  out-parameter.
- **The coroutine resume guard** fired its hook on every instruction (4× the main guard's rate) and
  used a per-resume `Stopwatch`; it now matches the main guard's batch and timestamp accounting, with
  the same step ceiling.
- Allocation removed from hot paths: static `Connect`/`Once`/`Wait`/`Disconnect` functions, no
  per-write string concatenation on spatial property writes, and `Array.Empty<T>()` in the script
  execution guard.

### Reverted

- **Clock sampling in the Lua execution guard (shipped in 6.7.0) is reverted.** It was documented as
  "free and risk-free"; it was not. The count hook does not fire during a host call, so a handler of a
  few hundred instructions that are mostly bindings can blow a per-frame budget while never reaching
  the sampling threshold — defeating the timeout in the case that matters most. The measured cost of
  reverting is ~6%. `dev-docs/LUA_PERF_AUDIT_v6.6_2026-07.md` records how to recover it safely by
  checking the deadline at the host-call boundary.
- **`RbxScriptSignal.Fire1`/`Fire2` were reverted before shipping.** The reusable argument buffer is
  incompatible with the MVP2 scheduler's deferred dispatch, where the argument array outlives the
  `Fire` call, and it saved one array out of N+1. Argument pooling belongs in the scheduler, which
  owns the lifetime.

## [6.7.0] - 2026-07-24

Prompt-delivery fix, a measured Lua guard optimization, and a full read-only audit of the Hub, core
and Unity packages.

### Fixed

- **Built-in agent prompts never reached a Unity host.** `AgentPromptsInstaller` chains the
  `Resources/AgentPrompts/System` provider *ahead* of the built-in one, so a prompt shipped there
  permanently shadows its C# const — and the package shipped copies of seven built-in prompts. The
  shipped `Programmer.txt` had already drifted: it was missing the "answer plain questions directly —
  do NOT call `read_skill` or any tool for those" rule, the `report()/logic_*` globals list, and the
  `Forbidden: io, os, require, load, loadfile, dofile, debug` line. Every Unity host was therefore
  running an older Programmer prompt than the code said. The eight shadowing/dead assets are deleted (`PlayerChat.txt`
  was dead outright — the role id became `PlainChat`), leaving
  `DeveloperSampleAgent.txt`, which has no const. `Resources/AgentPrompts/System` is now purely the
  consumer's override slot, as its own doc comment says. A new test,
  `NoBuiltInRolePromptIsShadowedByAShippedResourceCopy`, fails if such a copy is reintroduced —
  replacing two sibling tests that checked the const and the `.txt` separately and never that they
  agree, which is why the drift went unnoticed.

### Changed

- **Lua execution guard: the wall clock is now sampled every 64th hook fire instead of every fire.**
  Measured on this Editor's Mono, `Stopwatch.GetTimestamp()` costs ~44 ns against ~14 ns for the heap
  read, i.e. it was ~76% of the work done inside a hook that fires every 4 VM instructions. The step
  budget is still charged on every fire, so a runaway is cut exactly as before; the timeout is now
  enforced to within one sampling window (~256 instructions) against budgets measured in seconds.
  Guarded-execution overhead: 3.67× → 3.21× versus an unguarded VM.

### Docs

- `dev-docs/LUA_PERF_AUDIT_v6.6_2026-07.md` — measured Lua performance audit. Two findings worth
  reading: the published Luau comparison was measured **without** the execution guard and therefore
  understates the real gap by ~3.7×; and the guard's cost is dominated by the *number* of hook fires (~600 ns per fire,
  the VM's async hook dispatch), not by the work inside the hook. Raising
  `HookInstructionBatch` to 64 was measured at **1.21×** overhead (a 2.65× speedup) but deliberately **not** shipped —
  the small batch is load-bearing for the allocation-bomb backstop. The document
  specifies the adaptive-batch design that would capture the win safely, and the tests it needs.
- `dev-docs/CODE_AUDIT_v6.6_2026-07.md` — read-only audit of `CoreAIHub`, `CoreAI` and `CoreAiUnity`:
  correctness leads (a lock-ordering deadlock in `QueuedAiOrchestrator`, `OperationCanceledException`
  retried as a provider fault, build guards that fail open, a non-atomic endpoint-registry save),
  architecture-rule violations, and the highest-value missing tests. Backlog, not fixed.

## [6.6.0] - 2026-07-24

`Roblox`→`Rbx` identifier cleanup across the C# codebase, plus two test/doc fixes carried over from 6.5.0.

### Changed

- **"Roblox" removed from C# identifiers (naming convention: `Rbx`, not `Roblox`).** Renamed every C#
  type, interface, member, test class and test namespace that carried `Roblox` in its name to the `Rbx`
  form — `RobloxSpace`→`RbxSpace`, `RobloxWorldHost`→`RbxWorldHost`, `RobloxCameraFollower`→`RbxCameraFollower`,
  `IRobloxCameraRig`→`IRbxCameraRig`, `RobloxApiStubException`→`RbxApiStubException`, `LuaCsRoblox*`→`LuaCsRbx*`,
  the `RobloxApi` member/namespace leaf→`RbxApi`, and all `Roblox*EditModeTests`/`RobloxApi4BLiveCheck*`
  → `Rbx*`. 25 source files renamed (`.cs`+`.meta`, GUIDs preserved); the three affected demo scenes
  updated. The word "Roblox" is intentionally kept where it names the actual platform — comments, XML
  docs, the agent skill text, loud-stub/log messages, and test-method descriptions that assert Roblox
  parity — so the Roblox-compatibility story stays legible. Pure rename: no behaviour change.

### Fixed

- **Two tests reconciled with 6.5.0 behaviour changes.** The `LuaCs_ModsCall_*_CannotDisarmHandlerGuard`
  guard tests now pin a tight per-handler step/time budget instead of relying on the (now Roblox-parity)
  default, so they still prove the outer guard survives a nested `mods_call`. The bundled-seeder test and
  the `BundledModSeeder` class doc were updated to match the shipped "a strictly-newer bundled version is
  canonical and ships, superseding a local edit (prior source kept in the store's revision history)"
  policy. Full EditMode suite green (2395/2395).

## [6.5.0] - 2026-07-24

3D click-picking, a playable block-clicker sample, Roblox-parity execution budgets, and reliable
mod versioning/delivery.

### Added

- **`ClickDetector` — Roblox-1:1 3D click-picking.** `Instance.new("ClickDetector")` parented to a Part
  makes that part clickable: `cd.MouseClick:Connect(function() ... end)` fires only when the actual part
  under the cursor is clicked (nearest raycast hit within `MaxActivationDistance`, default 32 studs) —
  empty space and other blocks fire nothing. Engine-free `RbxClickDetector` + an `IClickPickSource` seam
  (`UnityClickPickSource` raycast adapter, `InMemoryClickPickSource` headless default), pumped on the
  MouseButton1 rising edge; the idle per-frame path is allocation-free.
- **`sample_clicker` — a playable 3D block clicker (pure Roblox API).** Click the gold block to mine;
  click the upgrade blocks to buy (green pop on purchase, red flash when you can't afford, so a gray
  block still gives feedback). Coins and each upgrade's price are physical tier blocks; the passive
  upgrade block grows with its level and pulses green each time it earns. Ships disabled.

### Changed

- **Execution budgets raised to Roblox parity (~10 s).** A Luau script is only terminated after ~10 s of
  continuous execution, so a CoreAI mod is no longer cut sooner: one-shot and mod-handler wall-clock
  timeouts are now 10 s (were 2 s / 500 ms) with a high step ceiling as a secondary net. Mods run under
  the same headroom a Roblox script gets. (`IExecutionBudget`, `LuaCsExecutionGuard`,
  `LuaCsSecureEnvironment`, `LuaCsModRuntime`)
- **Lane Racer → 2.1.0, Tetris 3D → 3.0.0** — smooth per-frame lerped motion (no teleport), visible
  spawn drop-in, and the line-clear/crash scatter.

### Fixed

- **Mod card shows the authored header version, not a revision count.** A mod persisted via load/reload
  used to show its version as the number of stored revisions ("v3"); the manifest now takes `Version`
  (and `Name`/`Description`/`Category`) from the mod's `--[[@coreai ... version: ]]` header, falling back
  to the revision count only when the header omits a version. The seed lineage (Origin/Seeded*) is carried
  over so a runtime load never blanks it. (`LuaCsModRuntime.BuildManifest`)
- **A strictly-newer bundled version always ships.** A sample that had been opened/edited used to stick on
  its old version (the update downgraded to an "UpdateAvailable" flag); a newer bundled version now updates
  in place, with the prior source kept as a recoverable revision. (`BundledModSeeder`)
- **The Hub no longer collapses when you press Space.** The collapse ("–") button was focusable, so the
  game's Space (jump/action) triggered its NavigationSubmit and closed the Hub; it is now pointer-only.
  (`CoreAiHubWindow`)
- **Click-pick Y-flip is consistent under non-fullscreen cameras** — the pick ray now flips against
  `Screen.height` (matching the input source) instead of `Camera.pixelHeight`. (`UnityClickPickSource`)

### Docs

- Added the CoreAI-vs-Luau VM micro-benchmark results (`dev-docs/LUA_VM_BENCHMARK_PLAN.md`): Luau's
  interpreter is ~5–43× faster than the Lua-CSharp interpreter and ~7–127× with `--!native`; the gap is
  architectural (native register VM + JIT vs a managed C# interpreter), which is why mods stay thin.
- Sharpened the comment rule: `WHY:` is the rare exception, not a per-edit default. (`ARCHITECTURE_RULES.md`)

## [6.4.1] - 2026-07-24

### Docs

- The Rbx API skill examples now use `print(...)` instead of the CoreAI-only `report(...)` — the last
  non-Roblox call a model could copy out of the skill. Caught by the post-6.4.0 Roblox-conformance
  re-audit; the shipped samples and runtime were already clean. (`RbxApi.txt`, `BuiltInRbxApiSkillText`)

## [6.4.0] - 2026-07-24

Roblox-idiomatic game loop and pure-Roblox sample mods. The bundled samples were rewritten to use
only the Roblox API (so their Lua imports/exports 1:1 with Roblox), which required implementing the
per-frame hook Roblox games are built on.

### Added

- **`RunService.Heartbeat` — the Roblox per-frame loop.** `game:GetService("RunService")` now resolves (RunService left
  the MVP2 stub list) and exposes `Heartbeat`, `Stepped`, `RenderStepped` dispatching
  signals, pumped once per frame with the frame delta: `RunService.Heartbeat:Connect(function(dt) ... end)`.
  `dt` arrives as a real Lua number, so motion scales by seconds and is smooth/frame-rate independent. (`RbxRunService`,
  wired through the tick driver's per-frame pump.)

### Changed

- **Bundled samples rewritten in pure Roblox API** — `RunService.Heartbeat` instead of `hooks_every`,
  `print` instead of `report`, plain locals instead of `store_*`. So a sample's Lua is portable to/from
  Roblox. Lane Racer and Tetris 3D now move by `dt` (smooth), have correct camera framing (world +X =
  screen right, so A/D aren't mirrored), Anchored gameplay parts (no physics jitter), scatter the wreck
  on loss, and restart on R/Space. The buggy Full-tier `sample_camera_pulse` was removed.
- **`hooks_every` no longer rejects a sub-frame interval.** A timer fires at most once per frame anyway (never catches
  up), so a small/zero interval is a safe per-frame loop, not spam — it is clamped to 0 ("every frame") instead of
  throwing. `hooks_every`/`report`/`store_*` remain a pre-MVP stopgap; new
  mods should use the Roblox idioms above. (`LuaCsModRuntime`)

### Fixed

- **Mod-owned signal connections are disconnected on unload/reload/quarantine.** A connection a mod made
  (`RunService.Heartbeat:Connect`, `UserInputService.InputBegan:Connect`, …) used to keep firing against
  the torn-down mod after unload (an `INSTANCE_DESTROYED` log). A `ModConnectionRegistry` now tracks
  connections by owning mod and `ModTearingDown` disconnects them *before* the instance sweep, so unload
  is clean. (covered by `RobloxSignalConnectionTeardownEditModeTests`)

### Docs

- The Rbx API skill (both `Resources/AgentSkills/RbxApi.txt` and `BuiltInRbxApiSkillText`) now teaches
  `RunService.Heartbeat` as the game loop, lists RunService as a service, and carries a camera-framing +
  controls recipe so AI-authored mods don't mirror left/right.

## [6.3.5] - 2026-07-24

Bundled sample mods overhaul — two fixes and two new playable samples, all authored against the
standard Roblox-style tier (no unity_* / Full) and verified live in Play Mode (load, run, input,
camera, and disable/unload cleanup).

### Fixed

- **`sample_welcome`** now logs a clear start line and ticks a counter exactly five times (once every
  two seconds) before pausing, resetting on each (re)load — a cleaner first lesson than the previous
  forever-every-30s tick.
- **`sample_camera_pulse` → Colour Pulse** no longer errors into quarantine. It called `unity_find_all`
  (Full tier); that withheld-capability error unwinds past `pcall`, so the intended graceful-degrade
  never fired and every tick logged a failure. Rewritten to spawn a Part and pulse its `Color3` via the
  standard API (`Instance.new` + `Color3.fromHSV`) — works under the default grant, no Full needed.

### Added

- **`sample_lane_racer` (Lane Racer)** — a 3-lane dodging mini-game: steer with A/D (or Left/Right,
  rising-edge so one press = one lane), weave past oncoming blocks, score as they pass, camera follows
  the car via `CameraSubject`. Ships disabled; opt in from the Mods tab.
- **`sample_tetris3d` (Tetris 3D)** — a compact falling-block puzzle in 3D cubes: A/D move, W rotate,
  S soft-drop, full rows clear, with a visible well frame (floor + walls) and a fixed angled camera set
  via `CameraType = Scriptable` + `CFrame.lookAt` (demonstrates full Roblox camera control — position *and* angle).
  Ships disabled; opt in from the Mods tab.

All four samples parent their spawned parts under a mod-owned Folder, so disabling or deleting a sample
removes everything it created (the runtime's instance-ownership sweep). Bundled-mod delivery is
version-aware: bumping a sample's header version reseeds it into an existing install's store.

## [6.3.4] - 2026-07-24

Optimization loop, iteration 2 (perf re-audit → fix → test). Continues past the 6.3.3 guard
pooling one stack frame higher.

### Performance

- **No per-call closure/delegate on the guarded hot path.** `LuaCsExecutionGuard`'s two call
  shapes used to wrap the VM call in a `Func<CancellationToken, LuaValue[]>` lambda that captured
  `state`/`closure`/`function`/`args`, so a display-class + delegate were heap-allocated on **every**
  guarded call — the same churn 6.3.3's pooled `GuardHook` removed one frame lower, left in place at
  the boundary. The scaffolding is now split into `BeginGuard`/`EndGuard` and each `Execute` overload
  inlines its own VM call, so a steady-state timer/event/`mods_call` allocates nothing here. Behavior
  is identical (re-entrancy, step/time/allocation trips unchanged; covered by the existing
  sandbox/re-entrancy suite). Deferred to a later iteration (need a Play Mode GC capture first):
  result-array/boxing on the discard path, per-event `handlers.ToArray()`, and the `System.Object`
  scripting-seam boxing.

## [6.3.3] - 2026-07-24

Optimization + correctness pass driven by an adversarial self-audit loop (audit → fix → test → verify),
with a Roblox-idiomatic mod-ownership cleanup and vision default change.

### Fixed

- **Mod-owned instances are destroyed when the mod unloads (no leaks).** Objects a mod spawns via the Rbx
  API (`Instance.new(...)` → `workspace`) are tagged with the mod's id in the registry; unloading the mod (Disable *or*
  Delete — both route through `RuntimeUnload` → `ModTearingDown`(Unload)) now sweeps
  `InstanceRegistry.GetOwnedBy(modId)` and `Destroy()`s each, releasing the backing GameObjects. Reload and
  quarantine intentionally do **not** sweep. (`CoreAiModsInstaller`; covered by
  `UnloadMod_DestroysInstancesTheModOwned`)
- **Streamed tool-call replay can no longer double-execute side-effecting tools.** In `MeaiLlmClient`, the
  text-extracted tool path did not add its executed calls to `streamedExecutedCallCount`, so a
  later-roundtrip transport failure threw bare and let the fallback client replay the same turn — running
  `world_command`/`execute_lua` twice. It now finalizes-and-reports like the native path.

### Changed

- **Vision support defaults to On under `Auto`.** `Auto` now assumes a model is vision-capable unless its
  name matches a known text-only utility marker (embeddings, rerankers, whisper/tts, moderation, guard),
  so local vision models (e.g. `qwen3.5-4b-mtp`) get camera frames without a manual toggle. (`VisionCapability`; test
  `IsEnabled_AutoDefaultsOn_ExceptUtilityModels`)

### Performance

- **Guard hot path is now zero-allocation and sampled.** `LuaCsExecutionGuard.ExecuteGuarded` no longer
  allocates a `LuaFunction` + capture closure + `Stopwatch` on every guarded call (hundreds/sec at 20 Hz
  across mods on the single-threaded WebGL Boehm GC); it rents a poolable `GuardHook` (built once, re-armed
  per call) from a `[ThreadStatic]` pool and times out via `Stopwatch.GetTimestamp()` against a precomputed
  ticks budget. The instruction hook now fires once per 4 instructions (was every instruction), cutting the
  per-instruction GC/timestamp reads 4× while keeping the same step ceiling and an allocation-bomb peak
  within ~one doubling of the budget. Re-entrant (`mods_call`) nesting rents a distinct hook so counters
  never clobber. (tests: step/timeout/normal-handler under the sampled hook)

## [6.3.2] - 2026-07-24

Hardening of the 6.3.1 chat/demo fixes after a multi-agent audit, plus the Builder build tool and
AI-Settings UX fixes — all verified live in Play Mode against a local LM Studio model.

### Fixed

- **Timeout idle-budget is now enforced end-to-end.** `TimeoutLlmClientDecorator` — the outermost
  per-request timeout — wrapped the whole streamed tool-calling turn in one fixed budget, silently
  negating 6.3.1's idle timeout for long multi-tool turns. Its streaming path now re-arms on each chunk
  too, so a steadily-progressing turn is never truncated; only a real stall times out. `OnToolCallFailed`
  also re-arms the chat idle deadline, and the role match tolerates an absent event role.
- **Role-switch history no longer leaks or drops answers.** Two bugs in the 6.3.1 per-role transcript
  cache: persisted-store restore and the welcome message were recorded back into the cache (unbounded
  growth on repeated switches), and streamed assistant replies were never cached (switching away and back
  restored the user's turns with no answers). Store restore + welcome are now render-only, and the
  streamed reply is recorded on completion. (`CoreAiChatPanel`)
- **The Builder role can build too.** `world_command` is now attached to both Creator and Builder (Builder's system
  prompt tells the model to use it); registration is idempotent (no duplicate tool
  name on a rebuilt/shared policy). (`WorldCommandsInstaller`)
- **Hub AI Settings:** the fetched-model list now writes the picked model into the HTTP model field (a
  neutral first entry makes the first pick fire), the "Advanced" foldout got a visible header style, and
  the backend Mode dropdown is not resynced while focused (so an in-progress pick is not clobbered). (`HubSettingsPage`,
  `CoreAiHubUss.uss`)

### Docs

- New `Docs/CoreAI/AGENT_ROLES_AND_TOOLS.md` (verified role → purpose → tools → capabilities reference);
  `AGENT_BUILDER.md` (missing `RoleId.Builder`) and `LLM_TOOLS.md` (world_command auto-attached to
  Creator/Builder; execute_lua/manage_mods/camera rows) corrected.
- Internal design/research notes moved out of user docs into a dedicated `dev-docs/` folder (multi-chat,
  mod-instance-ownership, materials research) — user documentation and dev documents are kept separate.

## [6.3.1] - 2026-07-24

Bug-fix pass on the FullAccess demo and chat, from live-testing the Roblox/Lua mod flow on device.

### Fixed

- **Chat turn timeout no longer accumulates over consecutive tool calls.** The chat request timeout
  (`LlmRequestTimeoutSeconds`) was a single deadline over the whole multi-step turn (LLM → tool calls → LLM → …), so a
  turn that made several quick tool calls in a row was cancelled even
  though every individual request was fast. It is now an **idle / no-progress** deadline: each streamed
  chunk (streaming path) and each `OnToolCallStarted`/`OnToolCallCompleted` for the turn's role (non-streaming path)
  re-arms it, so only a genuine stall times out. Per-request transport/decorator
  timeouts are unchanged. (`CoreAiChatService`)
- **Switching the chat agent/role no longer wipes the conversation.** Switching Programmer → Creator →
  back cleared the transcript because the panel reloaded only from the per-role persisted store, which the
  live session may not populate. The panel now keeps an in-memory per-role transcript and restores it on
  switch (store still wins when it has data; Clear purges the role's cache too). (`CoreAiChatPanel`)
- **The Creator and Builder roles can now build the world.** `world_command` (`WorldLlmTool`) was never
  attached to any role, though both roles' system prompts tell the model to place objects with it — so
  "create a castle" fell back to saving a blueprint to memory. It is now wired to both the Creator and
  Builder roles. The Programmer keeps building through the Lua/Rbx surface. (`WorldCommandsInstaller`)
- **The agent's screenshot capability is discoverable.** The vision capture tool was only named
  `camera_capture`, so a model searching for a "screenshot" tool missed it and fell back to blind
  read-only world queries. Added a `screenshot` alias (same capture) and made both descriptions lead with
  "Take a screenshot … to SEE the current scene". (`CameraLlmTool`)
- **FullAccess demo starts with an empty world** — the demo no longer auto-spawns a `TargetCube` in the
  center on startup; a target is used only if one is assigned in the inspector (the info page tolerates
  none). (`FullAccessHubDemoController`)
- **Hub Mods tab: Lua code is no longer clipped on the left.** The syntax-highlight overlay was positioned
  against the input's padding box with zero inset, cropping the first character of every line; it now
  carries the same padding as the input so text lines up. (`HubModEditorPage`)

## [6.3.0] - 2026-07-23

MVP1 "Roblox API" completion — a mod can now build, query, clone and destroy an instance tree,
read keyboard/mouse input, drive the camera, and pick a Part shape, all through the Roblox-1:1 Lua
surface. Plus the reasoning/think-block streaming fix and a per-frame allocation pass.

### Added

- **UserInputService (Roblox 1:1)** — `game:GetService("UserInputService")` (and a `UserInputService`
  global aliasing the same instance): `InputBegan`/`InputEnded`/`InputChanged` firing
  `(InputObject, gameProcessedEvent)` with a real `RBXScriptConnection` (`.Connected`/`:Disconnect()`,
  `:Once`), the poll surface (`IsKeyDown`, `GetKeysPressed`, `GetMouseLocation`, `MouseBehavior`), and
  `Enum.KeyCode`/`UserInputType`/`UserInputState`/`MouseBehavior` with exact Roblox names+values. Input
  reads open at the Read tier. Backed by a swappable `IInputSource` seam (Unity New Input System backend,
  headless in-memory backend for tests); pumped once per frame by the tick driver before mod dispatch.
- **`workspace.CurrentCamera`** — a real Camera instance with `CFrame`/`CameraType` (`Enum.CameraType`)/
  `CameraSubject`, over a swappable camera-rig seam; plus `camera_set_cframe`/`camera_follow` convenience
  globals. Reads ungated, writes WorldEdit-gated. (Pulled forward for mini-game controls.)
- **`Part.Shape`** (`Enum.PartType`) — `Ball` (unit sphere), `Cylinder` (axis-corrected mesh child),
  `Wedge` (custom normalized 1-unit=1-stud ramp mesh + convex collider); `CornerWedge` is accepted but
  draws as a Block until its mesh lands.
- **Rbx skill** (`read_skill("Rbx API")`) now documents input, camera and Shape, with a keyboard-driven
  mini-game example; the `Resources/AgentSkills/RbxApi` override stays byte-identical (pinned test).

### Fixed

- **Reasoning / think-block streaming**: `MeaiOpenAiChatClient` now surfaces `reasoning_content` /
  `reasoning` deltas as reasoning content (and promotes reasoning to visible content when a model emits
  no plain content), so reasoning-only models (e.g. qwen3.5-4b) no longer return empty responses. The
  raw C# SSE parser change also flows to the WebGL fetch transport.
- **Token budget**: `RoutingLlmClient` estimates usage when the server returns none, so the Token Budget
  Hub page and statistics populate instead of reading zero.
- **Long sessions**: history budget no longer collapses to an unlimited branch (`AiOrchestrator`/
  `AgentSessionInspector`), so summarization/budgeting stays in effect.
- **`Instance:Clone()`** now deep-copies BasePart part-sink state (Size/CFrame/Color/Anchored/Shape) onto
  the clone's fresh id, instead of resetting the copy to Part defaults.
- **FullAccessDemo invisible spawns**: `RobloxWorldHost` is wired into the mods lifetime scope.
- **Recursive `FindFirstChild`/`FindFirstChildWhichIsA`** now search depth-first (Roblox parity), not
  level-order.
- **`GetKeysPressed()`** returns keyboard keys only (gamepad buttons excluded); per-frame input events
  fire in device order.
- **Part appearance/collision** target the part's own visual — a Cylinder shape switch on a part that
  already has nested child parts no longer recolors/toggles the wrong object.
- **Shape visual identified by an owned reference**, not the child name "Shape" — a mod that names one
  of its own child instances "Shape" is no longer destroyed (and mistaken for the part's visual) on a
  shape switch.
- **Services and the canonical Camera are locked against a mod removing them** — `Destroy()` errors,
  `Clone()` returns nil, `.Parent = …` errors, and `game:ClearAllChildren()` skips them, so one mod can
  no longer brick `UserInputService`/Lighting/etc. for the whole shared world. Internal world teardown
  still tears them down directly.
- **Full-tier withheld stubs** also register when Full is granted but the Full surface is unwired, so a
  `unity_*` call raises the actionable error instead of a bare "attempt to call a nil value".
- **Reasoning promotion (streaming)** is whitespace-aware, matching the non-streaming path — a lone
  `"\n"` content delta from a reasoning-only model no longer suppresses promoting reasoning to the answer.
- **Hub AI Settings**: placeholder-over-text fix + Advanced foldout; temperature override defaults off.

### Performance

- **Binder**: each Part property setter re-applies only its own aspect (a per-frame `CFrame`/`Size` write
  skips the full re-materialization); Renderer/Collider/Rigidbody refs and the `MaterialPropertyBlock`
  are cached on the binding entry; the cube/sphere meshes and default material are cached once instead of
  a `CreatePrimitive`-plus-destroy GameObject per part.
- **`RbxScriptSignal.Fire`**: reuses the fire-snapshot buffer instead of a per-event `ToArray` copy;
  the input signals pass a cached boxed `false` for `gameProcessedEvent`, so no bool is boxed per event.
- **`RbxCFrame`**: multiply and equality read the struct's fields directly — no per-op `float[12]`.
- **Input event objects are gated on `HasConnections`** — a mouse-move frame with no `InputChanged`
  listener (the common case) allocates no `InputObject`; same gate on key/button edges.
- **Token estimation counts reasoning output** — when the server omits `usage`, reasoning chars now
  feed the completion-token estimate so reasoning-heavy models aren't undercounted on the budget page.

## [6.2.1] - 2026-07-23

### Fixed

- Package **lockstep** restored: the 6.0→6.2 version bumps advanced each package's `version` but left the
  internal `com.neoxider.*` dependency pins at `6.0.0`, so the CI "Package graph (lockstep + deps)" gate
  failed with 11 mismatches. All six packages now pin the shared version. (supersedes the `v6.2.0` tag,
  whose published `package.json` files still carried the stale `6.0.0` pins)

### Added

- `tools/bump_version.py` — one command bumps every `Assets/*/package.json` `version` **and** every
  internal `com.neoxider.*` dependency pin to a target version in lockstep, then self-verifies with the
  same rule the CI gate enforces (`python tools/bump_version.py 6.2.1`, or `--check` to verify only).

### Docs

- Root **README** audit: corrected the package count (six, including the new **CoreAI MCP Server**
  package), fixed a wrong tool class name (`WorldCommandTool` → `WorldLlmTool` / `world_command`), and
  reflected the 6.2.0 features (mod runtime self-heal, vision **Detect** self-probe, Hub sub-tabs).

## [6.2.0] - 2026-07-23

### Added

- Hub **AI Settings → Fetch models** (HTTP backend and endpoint editor): queries an OpenAI-compatible
  `GET {baseUrl}/models` and lists the advertised model ids in a dropdown, so an exact name can be
  copied into the model field instead of typed from memory. (`CoreAiBackend.ListModelsAsync`)
- Hub **AI Settings → Vision** override (Auto / On / Off): forces the vision/camera gate on a multimodal
  model whose name the auto-heuristic does not recognise (e.g. a local `qwen3.5` vision build), so the
  camera tool and image sends become usable without renaming the model. (`CoreAISettingsAsset.SetVisionSupport`)
- Hub **AI Settings → Vision → Detect**: a self-probe sends the model a synthetic image and reads back
  the answer to decide whether it can actually see, then sets the Vision gate accordingly — so Auto
  works even for a vision model the name heuristic misses. (`VisionSelfProbe`)
- Hub **sub-tabs**: a reusable `HubSubTabView` / `HubSubTabPage` groups several pages under one top tab. **Settings /
  Token Budget / Statistics** are now sub-tabs of a single **AI Settings** tab, keeping the
  top tab bar short; new sub-tab groupings are one registration.
- Hub **Lua mod editor** now renders **Lua syntax highlighting** in the inline editor (keywords,
  strings, numbers, comments) while keeping the field editable, including the `goto` keyword. (`LuaSyntaxHighlighter`,
  `LuaTokenizer`)
- Full Access demo now **self-heals a failing mod on its first runtime error**: a `CoreAiLuaModAutoRepair`
  component is wired into the demo Hub with the repair threshold lowered to one consecutive error, so a
  broken mod is handed back to the Programmer to fix without waiting for a streak.
- Programmer skill **`read_skill('Full Lua')`**: the full `unity_*` reflection surface moved behind an
  on-demand skill, so it stays available as a rarely-needed backup without bloating the base prompt.

### Changed

- **The Programmer builds the world Roblox-style only.** The low-level `coreai_world_*` build APIs (`spawn` / `change` /
  `set_color` / `destroy` / `spawn_batch`) are no longer bound for persistent mods
  or the one-off `execute_lua` executor; world building goes through the Rbx surface (`Instance.new('Part')`, `game` /
  `workspace`, `Vector3` / `CFrame` / `Color3`). The read-only queries
  `coreai_world_find` / `coreai_world_pos` / `coreai_world_exists` remain, and the `WorldEdit` capability
  still gates the Rbx surface. Prompts, tool descriptions, the Lua Modding skill and the gallery example
  Lua were updated to match. (`RegisterWorldEditBuildBindings`)
- Hub **Mods** and **Mod Logs** are now grouped under one **Mods** top tab with `[Mods, Logs]` sub-tabs
  instead of two separate top tabs, keeping the tab bar compact. (`HubModsPages`)

- Hub **API-profiles endpoint editor** redesigned: field visibility is applied on first render (HTTP
  endpoints no longer show LLMUnity-only fields), an **Advanced** foldout hides secondary fields (Endpoint ID, context
  window, ports, slots, secret reference, LLMUnity options), text fields carry
  placeholder hints, LLMUnity endpoints pick their model from a **GGUF dropdown**, an empty context
  window now means **no limit**, and endpoints are managed through a **list with a per-row Remove**
  instead of a picker plus one ambiguous Remove button.
- `execute_lua` result envelope is trimmed for the model: a null `Error` and an empty/`nil` `Output`
  are dropped, so a side-effect success serialises to `{"Success":true}` rather than
  `{"Success":true,"Output":"nil","Error":null}`.
- `execute_lua` **table return values now serialise to JSON**: `return coreai_world_list_prefabs()` /
  `coreai_world_find(...)` hand the model `["cube","sphere",...]` instead of an opaque `table: 0x…`
  address, so discovery tools are actually legible.
- Programmer system prompt: "CoreAI MoonSharp sandbox" → "CoreAI Lua sandbox" (the persistent mod
  runtime migrated to Lua-CSharp; MoonSharp is no longer instantiated in production).

## [6.1.3] - 2026-07-23

### Changed

- `CoreAIResourcesApiKeyBuildGuard` now **warns instead of failing the build** when a Resources
  `CoreAISettings` asset carries a non-empty `apiKey`/`secondaryApiKey`. WHY: a harmless local
  placeholder (e.g. an LM Studio key the server ignores) should not hard-block a build; the console
  warning still flags a real secret so it is not shipped by accident. The committed asset keeps its
  `lm-studio` placeholder and now builds an APK/EXE directly.

## [6.1.2] - 2026-07-23

### Fixed

- Android players of the mods-enabled demo failed to compile (`CS0234: the namespace 'Hub' does not
  exist in 'CoreAI.Ai'`): the `COREAI_HAS_HUB` scripting define was set for Standalone but missing on
  Android, so the `CoreAI.Mods.Hub` assembly (namespace `CoreAI.Ai.Hub`) was stripped from Android
  builds while a demo still referenced it. Added `COREAI_HAS_HUB` to the Android PlayerSettings defines,
  so the Full Access demo now builds an APK.

### Changed

- Mods tab rows now show an explicit bold **On / Off** label next to the enable checkbox. WHY: a bare
  checkbox did not read as on/off at a glance — the state only showed on hover or in the meta line — so
  it was unclear how to disable a mod. Editing is unchanged: the per-row **Edit** button opens the inline
  Lua editor.

## [6.1.1] - 2026-07-23

### Removed

- The **Full-Mode Mod** demo tab (`FullModeModHubPage`) is gone from the Full Access demo Hub. It was a
  ported IMGUI panel demonstrating the Full-tier `unity_*` reflection API by moving `TargetCube`, but it
  overlapped the live **Mods** tab and only half-worked unless Full Lua access was toggled on the scope —
  so it read as a broken/redundant tab. Its registration and the now-unused `fullModeModSourceOverride`
  field / helper were removed from `FullAccessHubDemoController`.

### Changed

- Collapsed Hub is now a legible launcher chip: it shows a **"CoreAI"** brand label next to the restore
  button instead of a blank dark bar with a lone floating "+". New `coreai-hub-title` element (shown only
  while collapsed; the tab bar is the header when expanded).

## [6.1.0] - 2026-07-23

### Added

- New built-in chat example **Clicker game** (`CoreAiChatExamples`): a ready-to-run Lua idle/clicker
  mod (left-click the golden cube to earn points, every 10 stacks a gold coin, passive income keeps it
  growing unattended, `r` resets) alongside the existing Tetris one. Both are "create a mod named X
  with this code and load it" prompts, so the Programmer agent only has to wrap the given code in a
  `manage_mods` call — the deterministic path that actually renders a playable game from chat. A
  parse-gate EditMode test (`ClickerExample_LuaParses`) validates the Lua on the real VM.

### Changed

- The Tetris chat-example mod now frames the scene itself: on load it drops the `Main Camera` straight
  in front of its board (`coreai_world_change('Main Camera', ...)`). WHY: the mod rendered correctly
  but the host scene's camera was left pointing elsewhere, so the board fell outside the view and the
  game looked like it "did nothing". A mod that builds a game should own the shot that shows it.

## [6.0.0] - 2026-07-22

### Removed

- `CoreAiBackendPanel` (the uGUI Canvas backend-switch panel, its Editor `CoreAiBackendPanelBuilder`
  and prefab) is gone — the Hub's **AI Settings** tab (`HubSettingsPage`) is the UITK replacement and
  edits the same Base URL / API key / model / execution mode through the unchanged `CoreAiBackend`
  facade. Panel-specific EditMode tests were dropped; the `CoreAiBackend` facade tests remain.

### Fixed

- Lua mod stores can now be namespaced per composition: `CoreAiModsLifetimeScope` gained an optional
  serialized `storeId` (plumbed through `RegisterCoreAiMods` into `FileLuaModStore` /
  `FileLuaModSourceStore`), and every mods-enabled demo scene sets a distinct id, so mods persisted by
  one demo no longer rehydrate in every other demo (and fail under a lower Lua tier). Empty `storeId`
  keeps the shared default path — the main game's store location is unchanged. A mod that still fails
  to rehydrate is now quietly skipped with a single warning (no error-level stack trace) while the
  remaining mods keep loading.

### Changed

- FullAccess demo is now a single UI Toolkit Hub window instead of five floating IMGUI/uGUI panels.
  Its Lua-platform (F6), info (F7), prompt-buttons (F8), mod-manager (F9) and token-budget (F10)
  overlays plus the uGUI backend panel became Hub tabs: Full Access, Full-Mode Mod, Prompts, Lua
  Platform, Token Budget alongside the built-in AI Settings / Statistics / Mods / World / Logs. New
  shared `DemoHubWidgets` UITK toolkit keeps demo pages visually consistent with the built-in Hub
  pages; `LuaPlatformExampleController` and `ChatPromptButtonsController` are now GUI-less drivers.

- Output-token policy: never cap LLM output tightly — every default/live-call `max_tokens` budget is
  now 128000 (effectively uncapped; the HTTP timeout is the real bound) or omitted entirely.
  `CoreAISettingsOptions.MaxTokens` / `OpenAiHttpOptions.MaxTokens` defaults went 2048 → 128000.
  WHY: reasoning models spend their budget in `reasoning_content` before answering, so a tight cap
  silently truncates the answer and masquerades as a model failure. Unit tests that assert budget
  arithmetic with small fake values are unaffected; the Opus preset keeps the provider's own limit.

### Added

- Luau syntax is now accepted everywhere Lua compiles: `LuauSourceGate` runs the engine-free
  downleveler before the Lua 5.2 VM at all three raw-source compile sites (mod load/reload incl.
  auto-repair, one-off `execute_lua`, AI envelope), so `+=`-family compound assignment, `continue`,
  backtick string interpolation, if-then-else expressions, and type annotations/casts just work.
  Fail-loud: malformed Luau surfaces as `LuauDownlevelSyntaxException` with line-tagged diagnostics
  instead of an opaque VM parse error; plain Lua 5.2 passes through byte-identically. Both skill-text
  pairs (RbxApi, LuaModding) now advertise Luau support.

- IMGUI ban ratchet fitness test (`ImguiBanRatchetEditModeTests`): runtime + demo trees are scanned
  for IMGUI tokens and any file off the shrink-only whitelist (seeded with today's 18 offenders)
  fails the suite; stale whitelist entries fail too, so every UITK migration must delete its line.
  Editor folders are soft-reported only. Companion `DEMO_INVENTORY.md` catalogs all demo scenes with
  UI tech and P1-P4 redesign priorities.

- Env-gated live check for the Rbx API against a real local model (`RobloxApi4BLiveCheck*`,
  LM Studio / `COREAI_TEST_BASE_URL`): three scenarios through the production factory + bindings +
  `execute_lua` executor; self-skips when no endpoint is served.

- Roblox API MVP1 wiring: `CoreAiModsInstaller` now installs `RobloxApi` on the production mod stack (headless in-memory
  by default, or bound to the `RobloxWorldHost` scene host when present), so the Roblox globals (`Vector3`/`CFrame`/
  `Color3`/`Enum`/`Instance.new`/`game`/`workspace`) are available and the persistent runtime + one-off `execute_lua`
  executor share one `InstanceRegistry` world.

- Roblox API MVP1 (materialization slice): `CoreAI.RobloxApi.Binding` Unity-adapter assembly
  (`Assets/CoreAIMods/Runtime/RobloxApi/Binding/`) with `InstanceGameObjectBinder` implementing
  the `IInstanceBackingBinder` seam over real GameObjects per D5 — Parts materialize as unit-cube
  primitives scaled `Size × RobloxSpace.MetersPerStud` (asset rule: geometry never rescaled, only
  numbers convert), Folder/Model/containers as empty transforms; the transform hierarchy mirrors
  the registry hierarchy; detach deactivates (not destroys), Destroy releases the GameObject.
  One-way MVP1 Part property push via the engine-free `IPartPropertySink` surface
  (CFrame/Position/Size/Color/Anchored/Transparency/CanCollide + `PartProperties` bundle with
  Roblox Part defaults): pose/size through `RobloxSpace` (D2 single boundary), color+alpha via
  `MaterialPropertyBlock` (`_Color`+`_BaseColor`, `Transparency == 1` hides the renderer),
  `Anchored` toggles a `useGravity: false` Rigidbody (DEV-6 per-body gravity lands MVP8),
  `CanCollide` toggles the collider; reverse physics→registry sync is out of scope until MVP8.
  `RobloxWorldHost` scene entry point (no statics, ARCHITECTURE_RULES §2) owns
  RobloxSpace-configure + binder + registry + `DataModelBootstrap` per scene. The
  `IInstanceBackingBinder` seam gained `OnReparented`/`OnNameChanged` hooks (registry fires them
  for materialized instances; in-memory fake logs `reparent:`/`rename:`). EditMode tests in
  `Tests/EditMode/RobloxApi/Binding/` cover hierarchy mirroring, park/reactivate, destroy
  cleanup, name sync, and the §5.1.8 item-11 goldens (stud cube 4×1×2 → 1.12×0.28×0.56 m at
  0.28 plus the 1:1 zero-asset-change check).

- Roblox API MVP1 (registry slice): engine-free `CoreAI.RobloxApi.Instances` Domain assembly
  (`Assets/CoreAIMods/Runtime/RobloxApi/Instances/`, `noEngineReferences: true`, zero references):
  `InstanceRegistry` as the single identity owner (roadmap §3.3 — `InstanceId` ↔ future Mirror
  `netId` ↔ CoreAI world name reconcile in one `InstanceRecord`, with the `OriginTag` ownership
  ledger `mod:`/`console:`/`ai:`), a monotonic id allocator partitioned by the top authority bit (server- vs
  locally-assigned; a wire-contract guard rejects locally-assigned ids), the Roblox
  `Instance` member core (`Name`/`Parent` with hierarchy validation, `FindFirstChild*` + ancestor
  trio, `GetChildren`/`GetDescendants`, `IsA` over a data-driven `ClassCatalog` for the MVP1 class
  set, `Clone` per R6.5, `Destroy` per R6.2 with `PARENT_LOCKED`/`INSTANCE_DESTROYED`,
  `GetFullName`, attributes per R6.7, tags per R6.8 on the CollectionService-substrate
  `InstanceTagStore`), `RbxDataModel` with ServiceProvider `GetService`/`FindService` semantics (exact Roblox
  `X is not a valid Service name` on unknown names; planned services raise
  phase-naming loud stubs), stable-id `InstanceTreeSnapshot` serialization for the MVP3 world
  file, the `IInstanceBackingBinder` seam (D5) with an in-memory fake (the Unity GameObject
  binder lands with the world-binding task), inert MVP2 signal hook points, and the §5.2.7
  structured `RbxError` surface. EditMode tests in `Tests/EditMode/RobloxApi/Instances/` cover
  the §5.1.8 registry items plus an architecture-fitness test mirroring the scripting
  seam-honesty tripwire.
- Roblox API MVP1 (datatypes slice): engine-free `CoreAI.RobloxApi.Datatypes` Domain assembly
  (`Assets/CoreAIMods/Runtime/RobloxApi/Datatypes/`, `noEngineReferences`, zero references) with
  pure-spec Roblox math datatypes — `RbxVector3`, `RbxVector2`, full `RbxCFrame` (all documented
  constructors incl. quaternion/matrix/lookAt/lookAlong/axis-angle/euler orders, axis vectors with
  right-handed `LookVector = -Z`, To/FromWorld/ObjectSpace, Lerp via slerp, Orthonormalize,
  component/euler/axis-angle decomposition, operator table), `RbxColor3` (new/fromRGB/fromHSV/
  fromHex/Lerp/ToHSV/ToHex), `RbxUDim`/`RbxUDim2`, Enum plumbing (`RbxEnumItem`/`RbxEnum`/
  `RbxEnumRegistry` seeded with Material/PartType/NormalId/Axis/RotationOrder; unknown-enum access
  raises the roadmap's loud stub), and deterministic seedable `RbxRandom` (xoshiro256**, floored
  seed, inclusive `NextInteger`, `NextUnitVector`, Fisher-Yates `Shuffle`, `Clone`). `tostring`
  formats match Roblox so corpus scripts can string-match.
- Roblox API MVP1 (Lua bindings slice): `LuaCsRobloxApiBindings`
  (`Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsRoblox*.cs`, adapter layer — the only folder
  allowed to touch the VM) installs the roadmap §5.1.3 Lua surface into mod environments through
  the `IScriptFunctionRegistry` seam: datatype constructor globals (`Vector3`/`Vector2`/`CFrame`/
  `Color3`/`UDim`/`UDim2`/`Random`) as tagged userdata with shared locked metatables (operators
  `+ - * / - == tostring` per Roblox, methods, Roblox `tostring` formats), the interned `Enum`
  registry global (unknown enum/item raise the contract errors), `Instance.new` over the registry's
  scripted-creation whitelist (exact Roblox error for non-creatable classes; deprecated
  `parent` second argument works and logs once per mod), full instance member dispatch on thin
  per-instance proxies (Name/Parent/Archivable, navigation incl. child-by-name sugar,
  Clone/Destroy/ClearAllChildren, attributes/tags, `GetFullName`, `WaitForChild` immediate path),
  the `game`/`workspace` globals over one shared `InstanceRegistry` world, and
  `game:GetService` with the exact `X is not a valid Service name` / phase-naming stub texts.
  Ownership threads the gameplay-bindings owner-mod-id convention: mod-created instances get
  `mod:<id>` origin (hot-reload sweep via `GetOwnedBy`), one-off console scripts get `console:*`
  world-owned origin. Capability-gated per the existing tiers: Read = datatypes + navigation,
  WorldEdit = `Instance.new` + every mutation. Roblox-layer errors cross into Lua preserving the
  §5.2.7 `CODE: message | fix: ...` line verbatim (pcall-able); DEV-7 is enforced strictly at the
  Lua boundary (INSTANCE_DESTROYED on destroyed-instance member access, PARENT_LOCKED on
  re-parent). Loud stubs per §5.1.6: BasePart spatial properties + `Model:PivotTo/GetPivot`
  (→ Unity binder slice, MVP1 task 7), `signal:Connect/Once/Wait`, `task.wait/spawn/defer/delay/
  cancel`, absent-child `WaitForChild` (→ MVP2), `Instance.fromExisting` (backlog);
  `task.synchronize/desynchronize` are DEV-5 no-ops with a once-per-mod note. Wiring: opt-in
  `LuaCsModStackOptions.RobloxApi` shared by the persistent runtime and the one-off executor;
  `LuaCsApiRegistry` gained the engine-specific `RegisterValue` escape hatch for non-function
  globals (fresh per state). EditMode suite `Tests/EditMode/RobloxApi/LuaBindings/` (25 tests)
  runs corpus-style snippets through the real `LuaCsModRuntimeFactory` stack.
- `RobloxSpace` (`CoreAI.RobloxApi.Unity` adapter assembly) — THE single Roblox-to-Unity
  conversion boundary per roadmap D2/D3: configurable session-constant scale (default 1 stud =
  0.28 m), Z-mirror handedness bridge (Roblox right-handed `LookVector = -Z` onto Unity +Z
  forward; quaternion conjugation `(-x, -y, z, w)`), position/rotation/CFrame/velocity/direction/
  size/acceleration conversions both ways, plus an internal test-only scale reset hook for
  dual-scale EditMode runs.
- EditMode test suite under `Tests/EditMode/RobloxApi/Datatypes/`: CFrame golden fixtures (chirality, lookAt fallback,
  nested composition), `RobloxSpace` round-trip property tests at
  0.28 and 1:1 plus scale-config and `z = -z` fixtures, deterministic-Random tests, and the
  architecture-fitness tests keeping the Datatypes Domain engine-free and `RobloxSpace` the only
  conversion point (D2 lint rule).
- Editor Lua/Luau syntax highlighting for mod scripts: a `.luau` `ScriptedImporter` (mirrors the
  existing `.lua` importer, both producing a plain `TextAsset`), a custom `TextAsset` inspector that
  renders highlighted read-only source for `.lua`/`.luau`/`.lua.txt` assets (falling back to a plain
  text view for every other `TextAsset`), and a standalone `CoreAI/Lua Script Viewer` window with a file
  picker, drag-and-drop, a font-size slider, and copy-path/reveal actions. The lexer (`CoreAI.LuaAssets.LuaTokenizer`)
  and rich-text formatter are pure C# with no engine/editor dependency (`Assets/CoreAIMods/Runtime/LuaAssets`) so a
  future in-game console can reuse them; they classify
  keywords, strings (short/long/backtick interpolation), `--`/`--[[ ]]` comments, numbers (hex,
  exponent, underscore separators), function calls, Roblox/Luau globals (`game`/`workspace`/`task`/...),
  and — best-effort — Luau type-annotation colons vs. method-call colons. Very large sources are capped
  before rendering (`LuaSourceCap`, 64 KiB default) to keep the inspector responsive.
- Runtime-first multi-endpoint LLM contracts: dynamic HTTP, LLMUnity, and Offline endpoint descriptors,
  named routing profiles, role assignments, lifecycle snapshots, and safe add/update/activate/remove APIs.
- `AgentBuilder.WithLlmProfile(...)` and per-request `AiTaskRequest.RoutingProfileId`; an explicit request
  profile takes precedence over agent, role, default, and legacy routing.
- `ILlmEndpointSecretProvider` keeps credential resolution behind a portable host boundary; persisted
  descriptors contain a `SecretReference`, never the session credential.
- Portable `ILlmEndpointReadinessProbe` request/result contracts, shared OpenAI status policy, and
  `HttpClientOpenAiReadinessProbe` let ordinary .NET hosts validate endpoints without referencing Unity.
- `LlmEndpointDescriptor` behavior fields for HTTP endpoints — `MaxTokens`, `ReasoningMode`,
  `ThinkingBudgetTokens`, `ExtraBodyJson` — with portable `Validate()` rules, so per-endpoint request
  shaping is part of the persisted descriptor instead of a UI-only concern.
- `LlmRoleRouteSnapshot` — one atomic route observation (client, effective profile id, context window,
  execution mode, `IsRouted`) exposed via `ILlmClientRegistry.ResolveRouteForRole`, so callers can no
  longer pair one endpoint's client with another endpoint's metadata during a concurrent switch.
- Profile-aware `ILlmClient` capability queries: `SupportsNativeToolCallingForRole(roleId, profileId)` and
  `ResolveContextWindowTokensForRole(roleId, profileId)`, forwarded through the timeout, logging, retrying,
  and client-limited decorators.
- `LlmEndpointDescriptor.DeriveEndpointSlug` / `EnsureUniqueEndpointId` — the endpoint-id derivation used by
  the Hub editor now lives in the portable contract and is unit-testable.
- `ILlmClientRegistry.ReportRouteFailure(profileId, generation, errorCode, error)` — routing clients
  report endpoint-level request failures (expired credentials, unreachable backend) so registries can
  surface degraded health instead of keeping a stale Ready state; reports are generation-stamped
  (`LlmRoleRouteSnapshot.Generation`) so a late completion from a replaced endpoint cannot mutate its
  successor's health; default no-op for legacy registries.
- `CoreAISettings.UnlimitedContextWindowTokens` — the effectively-unlimited context-window sentinel used
  when a host asset has no explicit window override, so client-side history budgeting never binds and the
  provider enforces its own real limit.
- `ICoreAiChatOptions.ChatRequiresVisibleCursor` (default `true`) — chat hotkeys (open + Escape) only
  react while the mouse cursor is visible and unlocked, so first-person / locked-cursor gameplay keeps
  WASD and other keys instead of the chat stealing keyboard focus. Set `false` to restore the old
  always-on behavior.
- `CoreAI.Hub.IHubEscapeHandler` — optional hook a Hub page implements to get first refusal on Escape
  while it is active (e.g. stop an in-flight AI request) before the Hub falls back to collapsing itself.
- `ILuaLogService`/`LuaLogService` (`Assets/CoreAIMods/Runtime/Logging/`) — standalone Lua mod log
  service, independent of the Unity console: per-mod + global bounded ring buffers, thread-safe
  append/query, `LuaLogQuery` filter (mod id, min severity, since-sequence, text contains, max count),
  `EntryAppended` event, optional error-only mirror to `IGameLogger`. `LuaLogFormatter.ToPromptText`
  renders a compact, character-budgeted, LLM-friendly view for AI self-repair; `GetModLogsLlmTool`
  (`get_mod_logs`, read-only) exposes it as a tool. Optional off-by-default `LuaLogFileSink` rolls logs
  to `persistentDataPath/CoreAI/Logs`, flushed via `CoreAiWebGlPersistence.Sync()` on WebGL. MVP1 item 8
  (`Docs/CoreAIMods/ROBLOX_API_ROADMAP.md`) — core only; not yet wired into the mod runtime's
  print/warn/error/runtime-error capture, DI composition, or the Programmer tool set (see `TODO.md`).

- Script-engine abstraction seam (Roblox roadmap MVP1 item 1): new engine-neutral contracts in
  `Assets/CoreAIMods/Runtime/Scripting` (`CoreAI.Scripting`) — `IScriptEngine`, `IScriptState`,
  `IValueMarshaller`, `IScriptFunctionRegistry` (+ `ScriptCallContext`/`ScriptCallResult` var-args
  shape), `IScriptTable`, `IScriptCoroutine`, `IExecutionBudget`/`ExecutionBudget`,
  `IScriptExecutionGuard`, `ScriptRuntimeException` + type-based
  `ScriptExecutionErrors.IsMemoryBudgetTrip`. The Lua-CSharp classes (`LuaCsApiRegistry`/`LuaCsSecureEnvironment`/
  `LuaCsExecutionGuard`/`LuaCsCoroutineHandle`/
  `LuaCsCoroutineRunner`, moved from `Runtime/Sandbox` with their GUIDs) plus new
  `LuaCsScriptEngine`/`LuaCsScriptState`/`LuaCsValueMarshaller`/`LuaCsScriptTable`/
  `LuaCsScriptExecutionGuard`/`LuaCsScriptCoroutine` adapters under `Runtime/Scripting/LuaCs`
  (`CoreAI.Scripting.LuaCs`) are now the single adapter layer, so a future VM swap reimplements
  `Scripting/` only. Scattered CLR-to-Lua conversions (registry `ToLuaValue`/`CoerceArgument`,
  runtime/logic-slots `HostToLua`/`ToClr`, cross-mod `ToPortable`/`FromPortable`) are consolidated
  behavior-compatibly into `LuaCsValueMarshaller`. EditMode coverage: marshaller round-trip truth
  table, typed + var-args registry dispatch, seam-level guard budget cut, coroutine resume, and a
  seam-honesty regression scan asserting no `using Lua` outside `Runtime/Scripting` (the tripwire the
  MoonSharp removal never had).
- Luau → Lua 5.2 downlevel preprocessor (`CoreAI.Infrastructure.Luau.LuauDownleveler.Process`,
  `Runtime/LuauDownlevel/`, standalone — not yet wired into mod loading): strips type
  annotations/declarations/casts and rewrites compound assignments (`+= -= *= /= //= %= ^= ..=`),
  `continue` (goto-free repeat-until-true form; repeat-loop conditions evaluated at the continue
  site per Luau scoping), backtick string interpolation (nested included) to `tostring` concats,
  `if-then-else` expressions to inline closures, floor division to `math.floor`, and Luau-only
  number literals (`0b...`, digit separators) — darklua's rule set as the reference spec.
  Hand-rolled lexer + recursive-descent rewriter over the full Luau grammar (no Loretta dependency
  closure; the API stays parser-agnostic so Loretta can be swapped in after an IL2CPP/WebGL smoke
  test). Plain Lua passes through untouched via a trigger scan; malformed input never throws —
  the original source returns with line/column Error diagnostics; deletions re-emit newlines so
  runtime error lines match the author's source. Side-effecting compound targets (`t[key()] += 1`) capture temps to
  evaluate exactly once. EditMode coverage: 93 tests —
  per-construct rewrites, strings/comments immunity, contextual keywords as identifiers,
  malformed-input passthrough, determinism, line preservation, six original Roblox-style corpus
  scripts parse-gated through the bundled Lua-CSharp VM, and semantic execution checks (associativity, floor rounding,
  continue flow in every loop kind, falsy if-expressions).

### Changed

- Mod error policy is now QUARANTINE, not unload: a mod hitting its consecutive-error threshold
  (`LuaCsModRuntime.MaxErrorsBeforeQuarantine`, default 8, configurable via
  `LuaCsModStackOptions.MaxErrorsBeforeQuarantine`; formerly the `MaxErrorsBeforeUnload` const) stops
  dispatching (handlers, timers, queued events) and reverts its logic-slot overrides to vanilla, but
  STAYS loaded and addressable — `manage_mods list` shows `quarantined: true`, `get_source`/
  `diagnostics` keep working, and a successful `reload` clears the quarantine and the error streak.
  This unbreaks the async "AI repairs a broken mod live" loop: a repair that takes minutes no longer
  races an auto-unload into a `not loaded` failure. New `ModQuarantined(modId, errorCount)` and
  `ModTearingDown(modId, LuaModTeardownReason)` runtime events (per-subscriber isolated), plus
  `LuaModInfo.Quarantined`; the auto-repair prompt and `manage_mods` guidance teach the quarantine
  workflow instead of reload-vs-load workarounds. Documented in `Docs/CoreAIMods/mod-system.md` §5a.
- `LuaCsModRuntime`'s gameplay-bindings seam gained the owning mod id
  (`Action<IScriptFunctionRegistry, LuaCapabilities, string>`); `LuaCsGameplayBindings.Register` and
  `LuaCsLogicSlots.RegisterApis` accept the owner so every `logic_define` override records which mod
  defined it.
- VM-neutral mod stack now depends on the scripting seam instead of Lua-CSharp types:
  `LuaCsModRuntime` (states, handlers, exports, guarded calls), `LuaCsLogicSlots`,
  `LuaCsGameToolExecutor`, `LuaCsAiEnvelopeProcessor` and every gameplay binder register through
  `IScriptFunctionRegistry` (`RegisterGameplayApis(IScriptFunctionRegistry)`);
  `LuaCsWorldRuntimeBindings` reads props via the neutral `IScriptTable` view;
  `LuaCsFullUnityRuntimeBindings` splits into a neutral reflection partial plus a
  `Scripting/LuaCs` marshalling partial. `LuaCsModRuntime`'s gameplay-bindings callback is now
  `Action<IScriptFunctionRegistry, LuaCapabilities>` (+ optional `IScriptEngine` parameter), and
  `LuaCsModRuntimeFactory` wires the single `LuaCsScriptEngine` as composition root. Mod-facing Lua
  behavior is unchanged; `ILuaCsGameRuntimeBindings` keeps its concrete-registry signature as the
  compatibility shape for existing demo/scene bindings.
- Lua/world-command composition is now owned by an optional child module instead of being presented as
  root CoreAI settings; legacy serialized scenes remain compatible during migration.
- Endpoint configuration now explicitly supports zero, one, or many providers, independent `Active` and
  `KeepWarm` policy, and tri-state session-key updates (`null` preserves, empty clears, non-empty replaces).

### Fixed

- `LuaLogFormatter.ToPromptText` truncation (hot-reload audit #11): when the character budget is
  exceeded it now keeps the NEWEST entries (the AI cares about recent events) instead of the oldest,
  emits the `...(+N more)` marker at the top (previously the end-appended marker could silently not
  fit, yielding truncated output with no marker), and coalesces identical consecutive messages into
  one `×N` line before budget accounting so log spam no longer eats the prompt budget.
- Stale-snapshot race in `LuaCsModRuntime.Tick`: the end-of-tick error-threshold check now re-resolves
  the live registry entry and verifies object identity before quarantining, so a repair's `ReloadMod`
  landing mid-tick (e.g. from a `ModHandlerErrored` subscriber) can no longer get the freshly repaired
  instance suspended (previously: unloaded) on the old instance's error streak.
- `logic_define` overrides no longer survive their mod: unload, reload (before the swap, keeping the
  replacement chunk's own fresh defines), and quarantine entry all clear the mod's logic-slot overrides
  via the new `LuaCsLogicSlots.ClearOwnedBy(modId)` teardown, so the game can never keep invoking a
  dead or broken mod version's formula while the AI sees "reload OK".
- Logic-slot override failures are no longer a silent revert-to-vanilla: `LuaCsLogicSlots` raises
  `OverrideFailed(ownerModId, slot, error)` and the runtime records it into the same handler-error
  channel as hook/timer failures (charging the owning mod's streak), so `manage_mods diagnostics` and
  auto-repair see which mod's formula broke.
- `HttpClientOpenAiTransport` now bypasses the system proxy only for loopback URLs; external OpenAI-compatible
  APIs retain the host platform's proxy policy for both non-streaming and SSE requests.
- Full-Lua composition tests now forget their persisted probe mod before disposing the container, so running
  EditMode tests cannot poison a later Hub/Chat startup with a test-only rehydration error.
- The `"fallback"` routing sentinel echoed back by retry decorators as an explicit request profile no longer
  fails resolution as "routing unavailable"; the registry re-resolves it as "no explicit profile" unless a
  real profile or endpoint literally named `fallback` exists.
- The orchestrator's tool strategy (native vs text tool-calling) now follows the endpoint the request is
  actually routed to — an agent pinned via `WithLlmProfile` or re-routed at runtime no longer keeps the old
  endpoint's tool contract.
- Context budgeting follows the routed endpoint: the orchestrator asks the routing client for the effective
  endpoint's context window and takes the minimum with the role's configured budget, instead of always using
  the global settings window.
- `COREAI_NO_LLM` builds compile again: `DelegateLlmTool` no longer references the stripped
  `ToolExecutionPolicy` when the LLM module is compiled out.
- `LlmEndpointRemovalMode.CancelInFlight` semantics documented and enforced: registries that cannot prove
  cancellation throw `NotSupportedException` instead of reporting a false success or an ambiguous `false`.

## 5.8.10 - Live model-behavior verification; fix a false-failing memory-clear test (2026-07-13)

### Fixed

- **`AllToolCalls_MemoryTool_WriteAppendClear` no longer fails when the model clears memory correctly.** The
  test asserted the `clear` tool REMOVED the store entry (`!store.TryLoad(...)`), but the memory tool's
  `clear` action EMPTIES the document (`MemoryMutationPlan.Change("")`) and keeps the record by design ("clear empties
  memory"). So the run failed even though `HasCompletedMemoryAction("clear")` already proved
  the model emitted and completed the real `memory(action=clear)` call and the document was empty. It now
  asserts "no entry OR empty content", matching the documented clear semantics; the misleading "model
  responded with text instead" warning is corrected (the model DID call the tool).

### Verified (live model behavior — LM Studio, reference model `qwen3.5-4b-mtp`)

- Ran a representative subset of the LlmVerification PlayMode suite against a live OpenAI-compatible endpoint:
  tool-calling, custom agents (ToolsOnly / ToolsAndChat / ChatOnly / WithAction), skill self-service (read-then-use),
  skill-tool proxy, skill tool discovery, memory write/append/clear, and the `execute_lua`
  Lua-authoring pipeline (the model writes correct sandbox-scoped Lua) — all pass. The tool-call/skill design
  is sound: a 4B model handles the full surface correctly, and the tool contract explicitly guards against
  narration-instead-of-action. (Z.AI had no balance and no spark/opencode OpenAI endpoint was available, so
  the documented local benchmark reference model was used.)

## 5.8.9 - Demo/benchmark review wave: per-scene gameplay-binding seam + honest fixes (2026-07-13)

### Added

- **`LuaCsModStackOptions.AdditionalGameplayBindings`** — an optional per-scene/host
  `Action<LuaCsApiRegistry, LuaCapabilities>` fed, alongside the built-in world/data/prefab surface, into BOTH
  the persistent runtime and the one-off `execute_lua` executor. Lets a scene inject its own Lua APIs (e.g. a
  demo's `forge_define`/`forge_spawn`) through the existing runtime seam without replacing the core surface;
  it runs AFTER the built-ins so it can add to or override them. Covered by
  `LuaCs_AdditionalGameplayBindings_ReachLoadedMods` (an injected API is callable from a loaded mod's handler).

### Fixed

- **Skills demo no longer throws an NRE when the LLM module is uninitialized.** `SkillsDemoController.Start`
  now guards `CoreAIAgent.Policy == null` before `ApplyToPolicy` and disables gracefully (mirroring the
  DirectorAi demo), instead of an uncaught `NullReferenceException` in `Start`.
- **LiveMechanicsModsChat: a mod activated from the panel button keeps its Full tier.** `ActivateSavedMod`
  hardcoded `LuaCapabilities.All`, so a Full-tier mod (using `unity_*`) silently lost those calls when
  activated from the panel, while the same mod worked when autoloaded at scene start. It now computes the same
  Full-aware capability as the autoload path (`All | Full` when the scope has Full Lua access enabled).
- **Benchmark G6 `clean_tools` no longer passes vacuously for a do-nothing run.** The "no failed tool calls /
  invalid commands" checkpoint trivially held for a run that issued zero tool calls; it now also requires
  `ToolCalls >= 1`, so "clean" means "acted cleanly" rather than "did nothing".

### Docs

- ModdableUnits demo relabelled honestly as aspirational: the `forge_*` scene bindings are authored but not
  yet threaded through the demo's composition layer to running mods (the runtime seam now exists — see Added).
  Tracked as `TODO(moddableunits-binding-seam)` with the exact remaining wiring.

## 5.8.8 - Eighth re-audit: close a coroutine.wrap host-hang; correct the allocation-guard model (2026-07-13)

### Fixed

- **`coroutine.wrap` was an unguarded host-hang / allocation-bomb vector — now removed (CRITICAL).** 5.8.7
  left `coroutine.wrap` native while only wrapping `coroutine.resume`. `wrap`'s returned resumer drives a
  hidden CHILD `LuaState` through the library's OWN internal resume, bypassing the guarded `coroutine.resume`,
  so a wrap body ran with NO step/time/alloc hook: `coroutine.wrap(function() while true do end end)()` hung
  the game thread forever, no cut, no unload. It cannot be safely re-armed on this Lua-CSharp build (a C#
  reimplementation's returned function did not round-trip as callable; a Lua redefinition needs a
  sync-over-async `Load` in `Create()` that deadlocks during domain reload — the 5.8.7 deadlock). It is now
  stripped (`coroutine.wrap = nil`): mods use the guarded `create` + `resume` pair, and calling the absent
  `wrap` raises a clean nil-call error instead of hanging. No mod/demo in the repo used `wrap`.

### Changed

- **Corrected the allocation-guard model to match how it actually behaves, and simplified the charging path.**
  The 5.8.1–5.8.6 design tracked memory trips on a separate "capped streak" meant to unload a mod that
  allocation-bombs on every call. Runtime measurement showed that premise is false: `GC.GetTotalMemory`
  reports the COMMITTED-heap high-water mark, so a repeated fixed-size bomb trips only ONCE — the first call
  grows the heap and trips; every later call reuses that committed space and its per-call delta no longer
  crosses the budget (a mod bombing every tick under an 8 MB budget tripped ~once across 36 ticks, even with a
  forced `GC.Collect()` between ticks). The allocation guard is therefore a per-call FIRST-GROWTH backstop,
  not a cross-call cumulative limiter (Unity's Mono exposes no per-call/per-thread allocation counter to build
  one). A memory trip is now charged to the ordinary consecutive-error streak (reset on success) like any
  failure — the once-per-lifetime trip is forgiven by the next success, so a blameless mod is never unloaded
  by shared-heap noise, and a mod that keeps allocating within the committed envelope is bounded by the
  per-call step/time budgets. The unreachable separate memory-trip counter/streak and its unload branch are
  removed; `LuaMemoryBudgetException`/`IsMemoryBudgetTrip` remain (unforgeable, type-based) for the trip's log
  label. Guard/runtime comments rewritten to state this behaviour honestly.

### Tests

- Added `Coroutine_Wrap_IsRemoved_UnguardablePrimitiveCannotHang` (asserts `coroutine.wrap` is nil and that
  reaching for it raises promptly rather than hanging — a re-native regression would time the test out) and
  `LuaCs_SingleMemoryTrip_ChargedButForgivenByNextSuccess_DoesNotUnload`. Documented (with the empirical
  evidence) why an "every-call bomb is unloaded via a memory streak" test is intentionally absent.
- Verified via batchmode: mods EditMode 118 passed / 0 failed; full EditMode green.

## 5.8.7 - Seventh re-audit: runtime-validate the sandbox guards under batchmode; remove a domain-reload deadlock (2026-07-13)

### Fixed

- **Removed a domain-reload deadlock in the Lua sandbox.** 5.8.4's coroutine-wrap-via-Lua setup ran
  `state.ExecuteAsync(setup).GetAwaiter().GetResult()` inside `LuaCsSecureEnvironment.Create()`. On a thread
  carrying a `SynchronizationContext` (the editor main thread during a domain reload) that sync-over-async
  wait DEADLOCKED the whole editor. `coroutine.wrap` is now left native (guarded transitively via the resume
  path — see `TODO(coroutine-wrap)`), and only `coroutine.resume` is wrapped to arm the per-resume guard.
- **Allocation guard trips on the reliable cheap heap reading.** 5.8.1–5.8.3 gated the trip behind a
  debounced forced-GC confirmation (`GC.GetTotalMemory(true)`) against a garbage-inclusive baseline; on
  Unity's Mono that under-counted and let a doubling-concat bomb reach OutOfMemory before the trip fired.
  Both the main guard and the per-resume coroutine hook now trip on the monotonic cheap reading
  (`GC.GetTotalMemory(false) - baseline`), matching the original design — real bombs are stopped without
  OOM. A memory trip still CUTS the run but is no longer streaked toward auto-unload (transient process-heap
  noise must not unload a blameless mod); a genuine repeat offender is still unloaded by the step/time
  budgets, which ARE charged to `ErrorCount`.
- **Memory-budget trips keep the `LuaRuntimeException` outer type**, with the dedicated
  `LuaMemoryBudgetException` as the CLR cause detected by walking the `InnerException` chain — restoring the
  sandbox error contract while staying unforgeable and pcall-safe.

### Tests

- Made the Lua sandbox/mods EditMode fixtures batchmode-safe (the interactive Unity Test Runner freezes on
  these sync-over-async guard paths by design — batchmode is the reliable runner): allocation-bomb tests run
  under a bounded custom guard (≤64 MB) with a capped doubling count so a guard regression fails the assert
  instead of OOM-ing the process; runaway/coroutine tests use create+resume and assert the cut; dropped the
  redundant 8-cut runaway-unload variant (see `TODO(guard-tight-loop-latency)`).
- Verified via batchmode: **EditMode 1570 passed / 0 failed**; **PlayMode FastNoLlm 56 passed / 0 failed**.

## 5.8.6 - Sixth re-audit: coroutine guard arms only on a suspended coroutine (close re-entrant-ancestor disarm) (2026-07-13)

### Fixed

- **Coroutine guard no longer disarms a running ancestor coroutine (or the main thread).** 5.8.5's
  self-resume guard only excluded the IMMEDIATE caller, so a mod could have coroutine B resume a distinct
  ancestor A that was still executing higher in the call chain: the wrapper overwrote A's live guard hook,
  native resume rejected A (non-suspended) without running, and the `finally` nulled A's hook — leaving A
  unguarded when control unwound (an unbounded-loop/allocation DoS bypass). Arming is now gated on
  `LuaState.CanResume` (suspended-and-resumable): any resume of a state already executing in the call chain (self,
  ancestor, or the main thread) is non-suspended, so its existing guard hook is never touched.

## 5.8.5 - Fifth re-audit: complete the coroutine guard (allocation budget, self-resume, error fidelity) (2026-07-13)

### Fixed

- **Coroutine guard now enforces the ALLOCATION budget, not just step + time.** 5.8.4's per-resume hook
  omitted the allocation backstop, so a doubling-concat bomb inside `coroutine.wrap/resume`
  (`local s=string.rep('x',1e6); for i=1,30 do s=s..s end` — only ~30 VM steps, unbounded memory) still
  OOM-crashed the player. The coroutine hook now samples the process heap between instructions with the same
  debounced forced-GC confirmation and dedicated `LuaMemoryBudgetException` as the main guard.
- **Coroutine guard no longer disarms itself on a self-resume.** The hook is armed/cleared only when the
  resume target is a DISTINCT suspended coroutine state; resuming the caller's own running state (which
  native resume rejects anyway) no longer strips the hook the outer guarded call installed, closing a
  re-opened unbounded-loop DoS.
- **`coroutine.wrap` preserves the original Lua error value/type on re-raise.** The reimplemented wrapper
  re-raises the actual error `LuaValue` instead of stringifying it, so a mod that does `error({code=…})` and
  inspects it via `pcall` sees the original object, matching the native library.

## 5.8.4 - Guard mod-created raw Lua coroutines (fifth re-audit finding) (2026-07-13)

### Fixed

- **Mod-created raw Lua coroutines are now step/time-guarded.** `coroutine.resume` and `coroutine.wrap` are
  wrapped so every resume arms a per-resume step + wall-clock budget hook on the coroutine's own child
  `LuaState` (mirroring `LuaCsCoroutineHandle.Resume`) and clears it afterwards. This closes a DoS where an
  unbounded loop inside a coroutine (e.g. `coroutine.wrap(function() while true do end end)()`) escaped
  every sandbox budget because the native library runs the body on a child state that never inherited the
  `LuaCsExecutionGuard` hook. Fail-safe: if a Lua-CSharp build does not surface the coroutine state, the
  wrappers still delegate `coroutine` semantics unchanged (no behaviour break). **Runtime behaviour needs
  in-editor validation** — coroutine VM execution cannot be exercised by the `dotnet build` compile gate.

## 5.8.3 - Fourth adversarial re-audit: refine the allocation debounce and scope error redaction (2026-07-13)

### Fixed

- **Allocation-guard debounce no longer ratchets the ceiling.** The forced-GC confirmation watermark was set
  to the garbage-inclusive cheap heap reading, so a transient collectible spike inflated the next-confirm
  threshold and could let a mod retain live memory meaningfully above budget without re-confirmation (fail-open). The
  watermark is now capped at the budget, bounding overshoot to a single step.
- **HTTP-error redaction scoped to 401.** 403 (forbidden / permission / geo-block / model-access) responses
  are diagnostic, not credential echoes, so their provider message and log body are kept (truncated) rather
  than fully blanked and mislabeled; only 401 (invalid credentials, which can echo the key) is redacted.

## 5.8.2 - Third adversarial re-audit: close residual gaps in the 5.8.1 fixes (2026-07-13)

### Fixed

- **Memory-trip laundering closed for real.** The 5.8.1 fix used a sticky per-run flag, so a mod could
  trip the budget INSIDE `pcall` (which swallows the trip and arms the flag), then throw an unrelated
  `error()` that the catch laundered into a blameless "memory trip" — re-opening the auto-unload evasion.
  The trip is now matched by the EXACT exception instance (reference identity through any VM re-wrap), so a
  swallowed trip can no longer reclassify a later real error; that error is charged to the error streak.
- **Provider HTTP-error redaction completed for JSON bodies.** The 5.8.1 fix only redacted the non-JSON
  fallback; a JSON 401/403 body's parsed `error.message` (which can echo the submitted key) still reached
  `LlmClientException.Message` and the log. Now 401/403 messages use the redacted detail, and other statuses
  truncate the parsed provider message. The raw body remains available via `ProviderErrorBody`.
- **ImportMod capability-tier comment corrected:** re-importing an ALREADY-LOADED mod keeps its current
  tier (a reload cannot escalate a live mod from an untrusted header); changing the tier requires
  unload/forget then re-import under the desired grant.

## 5.8.1 - Adversarial re-audit of 5.8.0: fix regressions/incomplete-fixes the wave introduced (2026-07-13)

### Fixed

- **Memory-budget trips are classified by a dedicated `LuaMemoryBudgetException` TYPE, not a message
  substring.** A mod could previously put `EXCEEDED_MEMORY_BUDGET` into its own `error("…")` text so its
  real crashes were misclassified as blameless memory trips and never charged toward auto-unload. The
  guard now raises a dedicated type the caller detects by `is`, so a forged message cannot dodge the guard.
- **A genuine allocation-bomb mod is still unloaded.** Memory trips remain uncharged to the general error
  streak (a process-heap false positive can trip a blameless mod), but a separate capped
  consecutive-memory-trip streak (`MaxMemoryTripsBeforeUnload`, reset on any successful call) unloads a mod
  that trips on every call and never completes.
- **The confirming forced GC is debounced.** A process heap that legitimately sits above budget no longer
  induces a full blocking GC on every instruction; the confirmation re-runs only once the cheap reading
  climbs a further step (a doubling bomb still trips promptly).
- **Imported mods persist HOST-MASKED capabilities.** A Full-declaring bundle imported without host Full no
  longer records Full in the store, so a restart's `RehydrateFromStore` — even under a host-wide
  `allowFull=true` — cannot re-grant Full to a mod that was imported without it.
- **Provider HTTP error bodies are redacted at the source.** The raw body no longer leaks through the
  thrown exception's message (and thus downstream `result.Error` logs); the full body stays available
  programmatically (retry-window parsing) via `ProviderErrorBody`.
- **Audit-log docs corrected:** a clean trailing truncation is caught by `Seq` / `ChainReset` /
  `VerifyChainedSet`, not by single-file `AuditLogVerifier.Verify` — the threat model no longer implies it.

## 5.8.0 - Hardening wave: deep audit (runtime / architecture / tests / security), all findings fixed (2026-07-13)

### Fixed

- **CoreAiEvents dispatch hardened.** `Publish` now isolates each subscriber (per-handler try/catch) so
  one stale/throwing handler can no longer break dispatch to the rest; all subscribe/unsubscribe/publish/
  clear operations are guarded by a lock for off-main-thread raises. The Unity layer now clears the bus on
  play-mode entry (see host changelog), fixing a cross-session leak with Domain Reload disabled.
- **Nested `mods_call` can no longer corrupt a caller's open world transaction.** The shared Lua-CSharp
  world bindings used one `_txBuffer`/`_txActive`, so a nested call's `coreai_world_begin`/`commit` flushed
  or cleared the caller's still-open transaction. Transaction state is now a per-run frame stack
  (`ILuaTransactionScope.Push/PopTransactionScope`), pushed around every guarded handler/timer call, nested
  `mods_call`, and load chunk — begin/commit/rollback stay isolated with correct nesting.
- **Process-heap allocation-bomb trips no longer auto-unload blameless mods.** The backstop reads the
  whole-process managed heap, so unrelated allocations could trip a healthy mod and 8 trips unloaded it. A
  trip now confirms with a forced GC (only live memory counts — real bombs still trip) and is no longer
  charged toward the consecutive-error streak. Step and time guards stay real.
- **Hub Mods tab can no longer self-escalate an imported mod to Full.** `CoreAiModsHubBinder.allowFullTier`
  now defaults to false, and imported/shared/rehydrated mods never derive the Full (reflection) tier from
  their own header — Full requires an explicit host opt-in. Documented in `LUA_ACCESS_MODES.md`.
- **LLM prompt/response content is gated behind `LogLlmInput`/`LogLlmOutput` in the logging decorator**
  (was logged unconditionally, ignoring the flags the HTTP client already honored); non-sensitive metadata (traceId,
  role, char counts, tokens, budget) still logs. Provider HTTP error bodies are truncated in logs
  and 401/403 bodies are never logged (an auth body can echo the submitted key).
- **Audit hash chain no longer overstated as tamper-evident.** The default unkeyed SHA-256 chain is an
  integrity checksum (accidental corruption / truncation / reordering), not proof against the party that
  owns the local file; docs corrected. Added an opt-in HMAC-SHA256 keyed chain (`AuditHash.HmacChain`,
  `AuditLogVerifier.Verify(path, hmacKey)`) for genuine tamper-evidence when a host holds a key the file
  owner never sees. Additive; the default writer path is unchanged.

### Changed

- **CoreAI.Benchmarking is now a cross-platform runtime assembly** (removed the Editor-only platform lock);
  the engine-agnostic benchmark scoring/reporting types run in built players, fixing a RUNTIME-first
  layering gap where a PlayMode suite depended on an Editor-locked assembly.
- **`CoreAIFacade.cs` renamed to `CoreAIAgent.cs`** to match the `CoreAIAgent` type it defines.

## 5.7.0 - Hardening release: five adversarial audit waves (2026-07-12)

### Fixed (2026-07-12 audit wave 5 — adversarial review of wave 4, core)

- **`DelegateLlmTool` bodies can no longer be double-executed.** Host delegate exceptions are converted
  to `"Error: …"` results at the wrapper (matching first-party tools): any fault observed after the
  invocation went async is provably a body error (MEAI argument binding is synchronous — this covers
  non-async lambdas returning a `Task`), and synchronous faults are classified by delegate stack frame
  plus the conversion-shape heuristic. Residual: a *synchronous* body throw of a conversion-shaped
  exception with stripped frames (IL2CPP) may still escape as never-invoked. Cancellation propagates.
- **Decorator-level timeouts are reported as `Timeout`, not `Cancelled`.** When the timeout decorator's
  own linked token fires, an inner `Cancelled` result/terminal chunk is reclassified to `Timeout`
  (caller-token cancellation untouched) — the typed-timeout contract works on the non-streaming path
  again.
- **Fold marker hardening:** strict grammar (only `[fold:v1:` + 12-hex groups + `]` counts), `Strip`
  removes only the authentic final-line marker (marker-shaped user prose survives), LLM compaction
  output is stripped before stamping, the session inspector strips the marker from display and token
  estimates, and fold detection skips only *proven-folded* occurrences — a pruned watermark plus a
  later verbatim duplicate (or recurring empty messages) can no longer silently drop unsummarized
  history. Duplicate skipping compares content hashes, not `ChatMessage` struct equality (which
  includes the timestamp), so convergence holds with real timestamps — repeated short replies ("ok")
  no longer pin the fold point and re-summarize a growing region every turn.
- **Scoped lossy keys hash the trimmed id** (padded and unpadded ids map to the same key; affects only
  unreleased hash-suffixed keys).

### Fixed (2026-07-12 audit wave 4 — adversarial review of wave 3, core)

- **Argument-conversion rejections no longer block retries.** A tool call whose arguments MEAI could
  not coerce into the delegate's parameter types (conversion fails before the tool body runs) is
  traced as `arg-conversion` and treated as never-invoked by the retry/fallback replay guard.
- **Scoped memory keys: GUID-shaped ids keep their legacy keys.** Injectivity now comes from using
  the RAW id's length in the key prefix for lossy values (a literal hash-suffixed id has a different
  raw length by construction) instead of remapping lossless ids that merely look hash-suffixed —
  which would have orphaned every GUID-keyed scope's persisted memory on upgrade.
- **Rolling-summary fold state is an explicit marker, not bullet-text inference.** The persisted
  summary ends with a `[fold:v1:…]` line carrying content hashes of the last 8 folded messages; the
  fold point survives pruning/write-side trimming of individual messages, whitespace-only prefixes
  converge, verbatim duplicate messages cannot truncate the fold, and legacy wave-2/3 formats migrate
  with at most one re-summarize. The marker is stripped from every snapshot/LLM-facing string and is
  stamped after the token cap (the limiter can never trim it).
- **Terminal `PromptTokens` is cumulative again** (`Prompt + Completion == Total` restored for every
  usage/cost consumer); the prompt-size calibration reads a new dedicated
  `LastRoundtripPromptTokens` field instead, and zero-emitting providers cannot pollute it.
- **Removed the broad internal-cancellation→Timeout mapping** in the Unity MEAI client: both HTTP and
  WebGL transports already surface their timeouts as typed `Timeout` exceptions, so teardown/marshaler
  cancellations are no longer mislabeled retryable and replayed against the fallback provider.
- **`AgentMemoryPolicy` trims role ids on every public entry point** (`AddToolForRole` etc. — a padded
  id used to populate a different bucket than `SetToolsForRole` cleared).

### Fixed (2026-07-12 audit wave 3 — adversarial review of wave 2, core)

- **Rejected tool calls no longer block retries.** The replay-safety guard now distinguishes traces of
  tools that actually ran from rejected ones (duplicate-suppressed, parse errors, unknown tool names) —
  a hallucinated tool name followed by a 429 is retried and can fall back to the secondary provider
  again; anything that truly executed still suppresses replay.
- **Transport-internal timeouts surface as `Timeout`, not `Cancelled`.** A backend that never sends
  response headers used to be classified as user cancellation — non-retryable and never falling back.
  Non-caller cancellation now throws a typed timeout (both streaming and non-streaming), and
  `TimeoutException` maps to `LlmErrorCode.Timeout`.
- **Terminal `PromptTokens` reports the last roundtrip, not the whole-turn sum.** The cumulative usage
  fix in wave 2 inflated the prompt-size EMA by ~N× on N-roundtrip tool turns, causing premature
  compaction; completion/total stay cumulative for cost metrics.
- **Rolling-summary watermark matching is exact.** The fold-start probe requires a whole-final-line
  match (empty messages never match, a short message no longer matches inside a longer stored bullet,
  duplicated messages no longer fold to the wrong spot), and whitespace-only messages are never stamped
  as the watermark.
- **Summarization-off no longer disables overflow recovery or pruning.** With
  `EnableConversationHistorySummarization=false`, context-overflow retries shrink the history budget (was:
  byte-identical oversized retries) and `EnableContextPruning`/`MaxRetainedToolResultMessages`
  still apply.
- **`ConversationRolledSummaryMaxTokens = 0` means unlimited again** (the documented contract); the
  2048 cap remains only as the interface's default value for fresh installs.
- **Scoped memory keys are injective.** A raw scope id that itself ends in `-<12 hex>` (the hashed-key
  shape) now gets its own hash suffix, so an attacker-chosen literal id can no longer collide with
  another user's hashed key and share their memory bucket; plain ids and the empty-segment `_` are
  unchanged (no key migration).
- **`Clear` really clears agent memory**: version history and the system-prompt snapshot are wiped and
  the snapshot version bumped (cleared memory can no longer be re-injected into system prompts), and a
  corrupt memory file is rewritten with a warning instead of silently keeping its content.
- **Write-side history trim is a backstop, not a window** — raised to 500 chat messages / 2000
  transcript entries so roles configured above 30 no longer lose persisted history at append time.
- **Audit verifier reports chain resets** (`ChainResetCount`, mid-file reset warning) so tail-truncation
  forgery via a self-hashed `ChainReset` line is operator-visible instead of silent.
- **`AgentMemoryPolicy.SetToolsForRole` trims the role id** (an untrimmed id silently skipped the skill
  meta-tool re-assert).

### Fixed (2026-07-12 audit wave 2 — core)

- **Retries can no longer double-execute tools.** A failed completion that carries executed-tool evidence
  is not replayed by the HTTP retry loop or the fallback chain (the failure propagates instead of
  re-mutating the world); error results now retain `ExecutedToolCalls`, and the streaming replay-safety
  guard is cumulative across tool roundtrips (a failure after a tool-only roundtrip no longer looks
  pre-commit to the streaming retry decorator).
- **Streaming usage is summed across the whole turn** (was: reset every roundtrip, underreporting
  multi-roundtrip turns ~N×; the roundtrip-cap fallback reported zero).
- **Rolling summary converges.** Already-folded prefixes are detected (watermark in the *stored* summary
  only — the visible summary stays the clean LLM output within `MaxSummaryChars`) and never re-folded, so
  the summary stops accumulating duplicate bullets; failed overflow retries no longer persist summary
  changes; retries respect `EnableConversationHistorySummarization=false`; the cap default is 2048 tokens (was 0 =
  unbounded) and trimming keeps the newest content, evicting the oldest.
- **`memory(action=clear)` wipes only the memory document** (versioned, revertible); chat history,
  transcripts, and prior versions survive — the model can no longer erase the user's conversation record.
- **Agent-memory scope keys are injective.** Distinct raw scope values that sanitize to the same text (`a.b` vs `a/b`)
  get a stable hash suffix — no more cross-user memory/history sharing; unset and
  clean values keep their legacy on-disk keys (no data migration for the default case).
- **Role files stop growing without bound**: chat history and transcripts are trimmed on write to
  configurable caps (were only trimmed on read).
- **Replacing a role's tool list no longer disconnects skills**: `read_skill`/`call_skill_tool` are
  re-asserted when a live skill catalog exists.
- **Audit chain verifier**: accepts a legitimate mid-file `ChainReset` as a new chain start, and rotation
  stages its anchor before the atomic swap — a crash between the two no longer bricks verification of all
  subsequent files.

### Fixed (2026-07-11 audit wave)

- **SSE connect phase honors `TransportTimeoutSeconds`.** `HttpClientOpenAiTransport` now bounds the
  headers-not-yet-received phase of `OpenSseResponseStreamAsync` with the configured transport timeout (the linked CTS
  is disposed once headers arrive, so the streaming body itself stays unbounded); a backend
  that accepts the socket but never answers fails fast instead of eating the whole turn budget.
- **Lua sandbox: nested guarded calls can no longer disarm the outer guard.** `LuaCsExecutionGuard` keeps a
  per-`LuaState` stack of installed hooks; leaving a nested `mods_call` restores the caller's hook instead of
  removing it, so step/time/alloc budgets stay armed across direct and indirect (`A→B→A`) cross-mod calls.
- **Lua mods: transaction scope is reset after every handler/timer/load.** `LuaCsModRuntime` now accepts the
  shared `ILuaTransactionScope` and resets it in `finally`, so a handler dying between `coreai_world_begin`
  and commit no longer leaks an open transaction that silently swallows later world commands.
- **Mod headers: tolerant capability parsing.** Unknown capability tokens are skipped (`Enum.TryParse`,
  fail-closed to `None` when nothing parses) and `ResourcesBundledModSource` isolates per-mod load failures,
  so one bad header no longer breaks seeding of all bundled mods.
- **Non-streaming responses survive one bad tool call.** `ParseResponse` degrades only the malformed call to
  the parse-error marker contract; the text and remaining calls are preserved (previously the whole message
  was silently replaced with an empty one).
- **Streaming: an index-less tool-call delta no longer poisons every pending call.** The fragment is
  attributed to the sole open call when unambiguous; only genuinely ambiguous open calls are failed, and
  completed calls are never touched.
- **Error classification: `rate` substring false positives removed.** Rate-limit detection now requires
  explicit signals (`rate limit`, `429` status, `too many requests`, `quota`) instead of matching
  "gene**rate**"/"mode**rate**".
- **Circuit breaker: half-open admits exactly one probe** (concurrent calls short-circuit) and an abandoned
  or cancelled stream releases the probe slot without being misclassified as a backend failure; a stream
  abandoned after a terminal error chunk still counts as a failure.
- **Tool result classification: top-level `isError: true` (MCP contract) counts as failure**; nested `error`
  fields in legitimate tool payloads never did and still don't (regression-pinned by test).
- **Text-extracted tool calls: quoted examples are no longer executed.** The extractor now requires exact
  call shape (top-level `name` string + `arguments` object), skips backtick/quote-cited spans and fenced
  code blocks, and preserves parentheses inside quoted arguments via balanced scanning (previously a lazy
  regex truncated them and dropped the call).
- **Reasoning no longer persists into conversation history.** Assistant messages are run through the
  think-block filter before `AppendChatMessage`, so multi-kilobyte reasoning blobs stop inflating every
  subsequent turn's context.
- **`InGameLlmChatService`: overlapping requests are serialized** (snapshot → LLM → append under one gate),
  so a second response always sees the first turn and history order cannot interleave.

## 5.6.1 - Build-time policy registration + code-style pass (2026-07-11)

- **`AgentBuilder.Build()` auto-applies to the global policy.** When `CoreAIAgent.Policy` exists, `Build()`
  now registers the config immediately (on top of the first-Ask auto-registration), so a role is routable
  the moment it is built. `BuildDetached()` still leaves the global policy untouched.
- **Code-style pass.** Solution-wide Rider reformat under the shared `.editorconfig` (attributes stay
  one-per-line, verified 0 re-collapsed); obvious comments stripped and genuine ones tagged
  `// WHY:` / `// TODO:` / `// HACK:` across the whole runtime (portable core, Unity host, Lua-CSharp mods).

## 5.6.0 - Simpler agent API, code-style rules, benchmark comparison (2026-07-11)

- **Code style: shared `.editorconfig` + comment convention.** Attributes now always sit on their own
  line (`resharper_place_attribute_on_same_line = never`; 208 existing one-line attributes split). Comments
  keep only XML docs plus explicitly-tagged `// WHY:` / `// TODO:` / `// HACK:`; obvious restate-the-code
  comments and section-divider banners were stripped across the core. See `CONTRIBUTING.md`.
- **Benchmark: native vertical model-comparison chart.** The frontier chart is now produced by the
  benchmark's own `Build Model Comparison Report` (vertical bars, 8 models ranked best-first) and rendered
  to PNG so GitHub shows it. A note marks the Claude rows as understated (a non-native, unstable API gave
  them a high tool-failure rate, so their scores are a lower bound).
- **`AgentBuilder`: `ApplyToPolicy` is now optional.** `AskAsync`/`AskWithCallback` auto-register the built
  `AgentConfig` with the global `CoreAIAgent.Policy` on first use, so the newcomer flow is just `Build()` →
  `Ask*()` — no manual `ApplyToPolicy(CoreAIAgent.Policy)` step. The explicit call is still available for
  custom policies or up-front registration; re-applying is idempotent. A null policy (uninitialized lifetime
  scope) now fails with a clearer message than the old "role not registered".
- **Benchmark: G7 no longer captures a scene screenshot.** The comprehensive-integration (Player/Gate/Key)
  scenario photographed as an unreadable composite of overlapping primitives and floating world-space labels
  that added nothing to the score. G6 (the free-build castle) is now the only hero image; G7 is graded purely
  on world state + Lua consistency, like the other logic groups.
- **Structured world spawning.** `world_command` `spawn`, `spawn_batch`, and `change` expose
  `worldPositionStays` (default `false`). Parented transforms are local by default; callers can pass `true`
  to preserve world space. The tool contract now recommends named `empty` roots and meaningful child
  hierarchies for compound objects. The visual benchmark executor now preserves those parent relationships
  in generated scene prefabs instead of flattening every spawned object under the benchmark root.

## 5.5.0 - R6 resilience, benchmark v2 tooling, CI/package gates (2026-07-11)

- **Benchmark: model-authored castles export as prefabs.** Every G6 free-build run now saves the built scene
  as a reusable Unity prefab under `Assets/Benchmark/<model>/` (per-model folder, colours baked into real
  material assets in a `Materials/` subfolder, plus a `BuiltBy_<model>__<score>of100` label child), not just a
  screenshot. Written outside the benchmark package and git-ignored.
- **Benchmark: G6 image-feedback prompt no longer coaches vision.** The vision variant's system prompt was
  telling the model to "use the camera and refine", which biased the A/B and made non-vision models score
  worse. It is now identical to the plain free-build prompt — the only difference is the camera tool being
  available — so the scenario measures whether a model discovers and uses vision on its own.
- **R6 resilience: streaming-path retry + portable-core request timeout.** Two new `CoreAI.Core`
  decorators: `RetryingStreamingLlmClientDecorator` retries a stream only BEFORE it commits content (so a
  transient pre-first-token failure recovers without duplicating output or re-firing tool side effects),
  closing the gap where only `CompleteAsync` retried; `TimeoutLlmClientDecorator` bounds both the streaming
  and non-streaming paths off `LlmRequestTimeoutSeconds` so headless/standalone hosts get a request timeout
  too (previously only the Unity `CoreAiChatService` enforced it). 12 EditMode tests.

## 5.4.0 - MoonSharp removed; Lua-CSharp is the only VM (2026-07-10)

- **MoonSharp fully removed — Lua-CSharp is now the single Lua runtime.** The legacy MoonSharp VM and its
  entire binding/sandbox/runtime layer are deleted; the managed, AOT-safe Lua-CSharp stack (already the
  DI-registered runtime for mods, world, hierarchy/components, input, time, logic slots, coroutines) is the
  only VM. The `org.moonsharp.moonsharp` package dependency is gone and the Lua VM (`Lua.dll` +
  `Lua.Annotations.dll`) now ships bundled inside the CoreAI Mods package — no external Lua package to
  install. The `COREAI_HAS_MOONSHARP` scripting define no longer exists; Lua is compiled in by default and
  `COREAI_NO_LUA` still compiles it out.
- Dead `#if COREAI_HAS_MOONSHARP` blocks removed from CoreAI.Source (`CorePortableInstaller`,
  `AiGameCommandRouter`, `CoreAILifetimeScope`, `CoreAiChatExternalDriver.RunLuaDiag`). The Programmer agent
  system prompt now names the Lua-CSharp sandbox instead of MoonSharp.
- **Benchmark G6 image-feedback mode.** The free-build visual can now run with a `off` / `image` / `both`
  vision mode (benchmark-window "Vision feedback" dropdown or `COREAI_BENCHMARK_VISION_MODE`). In `image`,
  the model additionally gets the `camera` tool so it can `camera_capture` a screenshot of its own
  work-in-progress, judge it, and refine — the "look at what you made and fix it" loop; `both` runs the
  text-only and image-feedback builds side by side. Grading is inherited unchanged so the two are directly
  comparable; the camera tool is null-safe and degrades to a text-only build for non-vision models.
- **Speed probe fixed for a fair comparison.** `DirectVsAgent_Speed` now warms each configuration
  immediately before measuring it, so the reported TTFT reflects pipeline prefill cost rather than call
  order (previously the last-run, biggest-prompt role looked fastest because the server kept warming).

## 5.3.0 - benchmark v2 and resilience primitives (2026-07-10)

- **Benchmark suite v2 — new G8 described-state selection group.** `BenchmarkInfo.Version` bumped `v1 → v2`.
  Adds a group that gives the model a DESCRIBED, already-populated scene and grades acting on the named
  existing objects (clear only junk, raise only undersized towers via conditional selection, encode an
  observed rule as Lua) — the "director-AI / beyond the chat box" axis. Prompts state the goal, not the
  tool syntax, so weaker local models visibly fail the conditional-selection step. Scores are only
  comparable within a suite version; v2 starts a new leaderboard section.
- **Benchmark v2 — less hand-holding, more intelligence.** Reworded prompts that previously dictated the
  exact solution so the test measures understanding, not transcription: G6 castle no longer prescribes
  "four corner towers + walls + 24 objects" (every model just built that) — it now asks for a
  believable, detailed castle with a lived-in courtyard and surroundings, and grading rewards richness,
  variety and detail while treating tower/wall/gate/keep as non-mandatory castle *signals* (a keep-and-
  courtyard or asymmetric fort scores fine). G1 arena/coin-collector no longer dictate which primitive
  shape each object must be, and the coin-collector describes the Lua rules in words instead of pasting
  the function bodies — the model must choose shapes and derive the formulas itself. G5 (instruction
  discipline) and G2 (code-transcription baseline) keep their intentional strictness.
- **Circuit breaker for LLM backends** (`CircuitBreakerLlmClientDecorator`). After N consecutive
  TRANSIENT failures (timeout, rate-limit, backend-unavailable, provider/routing error) the breaker
  trips **open** and short-circuits calls with `BackendUnavailable` *without invoking the backend* — so a
  dead primary no longer costs `timeout × (retries+1)` every turn. After a cooldown it half-opens and
  admits one probe: success closes it, failure re-opens it. Caller-caused failures (auth, invalid
  request, context-length, cancellation) never trip it. Covers both `CompleteAsync` and the streaming
  path. Deterministic (injected monotonic clock); 6 EditMode tests. This is an opt-in public decorator;
  production composition/settings wiring remains tracked in `TODO.md`.
- Final release verification: 1,613 EditMode tests discovered (1,609 passed, 4 optional third-party
  ignored, 0 failed); PlayMode `FastNoLlm` 67/67; the local `qwen3.5-4b-mtp` full G1-G8 run scored
  88.1/100 and passed G8 3/3.

## 5.2.0 - stability gate and extension APIs (2026-07-10)

- Added the public `IContentFilter` extension point, passthrough implementation, and baseline
  word-list filter. The filter is host-wired by design; CoreAI does not claim automatic moderation.
- Hardened `ToolExecutionPolicy`: every state-mutating built-in shares one serialization policy;
  streamed mutations are deferred until the complete turn is known; whole-turn echoes are rejected
  before side effects; partial failures retry only the failed slots.
- Added focused regression coverage for streamed mutation replay, partial-success retries, and
  duplicate/error accounting.

## 5.1.0 - audit remediation: safe mutation pipeline, bounded queues/stores (2026-07-10)

- **Tool execution policy (F-01):** per-call duplicate signatures registered only on success (failed
  calls stay retryable), a single serialized mutation chain covering `world_command`,
  `component_command`, `execute_lua`, `call_skill_tool`, and streamed mutating calls deferred to
  turn completion so mutations never overlap and cross-turn echoes become structured
  `{ok, duplicate}` no-ops before side effects.
- **Orchestrator backpressure (F-10):** `AiOrchestrationQueueOptions.MaxPending` admission cap (default 64) with
  `AiOrchestrationQueueFullException`, binary-search insertion instead of
  per-enqueue re-sort, and a Dispose contract that cancels in-flight work and completes all
  pending tasks/streams.
- **Version retention (F-11):** new `VersionRetentionPolicy` bounds Lua-script and data-overlay
  version stores (original + current + last N intermediates, byte budget); revision `Index` is now
  stable across eviction and revert is index-based in both mod runtimes.
- **Audit chain (F-07):** `AuditEntry`/`AuditLogVerifier` support rotation markers and anchored
  genesis (`VerifyChainedSet`) so rotated files verify standalone while staying chained.
- This wave was driven by the 2026-07-10 repository audits (findings F-01…F-25 / A-01…A-06); those audit
  reports have since been removed and any remaining open findings are tracked in `TODO.md`.

## 5.0.10 - version lockstep with coreaiunity 5.0.10 (2026-07-06)

- No changes; released to keep both packages on identical versions. (The self-spawning model-download
  indicator lives entirely in the Unity layer.)

## 5.0.9 - version lockstep with coreaiunity 5.0.9 (2026-07-06)

- No changes; released to keep both packages on identical versions. (The LLMUnity host-configuration
  start-guard fix lives entirely in the Unity layer.)

## 5.0.8 - version lockstep with coreaiunity 5.0.8 (2026-07-05)

- No changes; released to keep both packages on identical versions. (The LLMUnity-as-OpenAI-server
  native tool-calling work lives entirely in the Unity layer.)

## 5.0.7 - version lockstep with coreaiunity 5.0.7 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.6 - version lockstep with coreaiunity 5.0.6 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.5 - version lockstep with coreaiunity 5.0.5 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.4 - version lockstep with coreaiunity 5.0.4 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.3 - version lockstep with coreaiunity 5.0.3 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.2 - version lockstep with coreaiunity 5.0.2 (2026-07-05)

- No changes; released to keep both packages on identical versions.

## 5.0.1 - skill teaches editing existing mods (2026-07-05)

- **Lua Modding skill**: explicit "improve an existing mod" workflow - `get_source` first, then
  `reload` with the FULL updated source; every reload stores a revision (`versions` / `revert`);
  `forget` = delete (unload + remove the persisted copy). Verified live: a 9B model reads,
  rewrites and reloads an existing mod and deletes one via `forget` from chat alone.

## 5.0.0 - on-demand skills for built-in roles; "Lua Modding" skill (2026-07-04)

- **`AgentMemoryPolicy.AddSkillForRole(roleId, skill)`** - attaches an on-demand skill catalog to
  ANY role (built-in or custom), not only AgentBuilder-assembled agents. First skill registers the
  `read_skill` / `call_skill_tool` meta-tools once over a live `MutableSkillCatalog`; later skills (even mid-session)
  are immediately readable; a same-name skill replaces the previous one.
- **Built-in "Lua Modding" skill for the Programmer role.** The system prompt keeps the
  survival-minimum API list and points at `read_skill('Lua Modding')`; the skill returns the full
  ~9.5 KB reference: every sandbox API family with signatures, timers/input/persistence/cross-mod
  patterns, a complete worked mini-game mod, and a catalog of common errors with causes (incl. the
  JSON `
` double-escaping failure mode observed with small models).
- **`ReadSkillLlmTool` / `CallSkillToolLlmTool` are public** so hosts and installers can attach
  skill catalogs to roles assembled outside AgentBuilder.
- **Audit follow-up (MoonSharp idioms):** Lua `print()` routes to the project logger (and inside
  mods into the same report pipeline as `report()`, honoring the mute flag) instead of MoonSharp's
  invisible `Console.WriteLine`; `LuaExecutionGuard` documents its real guarantee (no CLR-call
  preemption); `LuaApiRegistry` builds `CallbackFunction`s eagerly from the owning script and
  caches `ParameterInfo[]` per registration.
- **Semver:** major (5.0), lockstep with **`com.neoxider.coreaiunity` 5.0.0** - the on-demand skills platform for
  built-in roles.

## 4.20.0 - hooks_on('tick') alias; {id=...} table coercion for numeric params (2026-07-04)

- **`hooks_on('tick'/'update'/'frame')` registers a real per-frame timer.** `hooks_on` receives only
  NAMED events, but LLM-written mods routinely register these spellings expecting a frame callback and
  got a handler that never fired (observed live: a day/night sun rotator that never rotated). The
  intuitive spellings now route to the timer machinery at the minimum interval (0.05 s / 20 Hz),
  counted against the mod's timer cap.
- **Lua tables with an `id` field coerce to numeric parameters.** `LuaApiRegistry` delegate dispatch:
  when a delegate parameter is numeric and the script passed a table (models constantly pass a whole
  `unity_find_all` entry instead of `entry.id`), the table's numeric `id` member is substituted
  instead of throwing "cannot convert a table to a clr type System.Int32".
- **Semver:** minor, lockstep with **`com.neoxider.coreaiunity` 4.20.0** (mod tick driver, Lua input
  API, mod source editor panel, Lua platform example demo - see that changelog).

## 4.19.0 - WebGL Full Lua fixed; real 429 retry windows; tool-error accounting (2026-07-04)

- **WebGL Full Lua fixed (the "RuntimeError: null function" player crash).** Root cause via a development-build stack
  trace: MoonSharp's `Script` static ctor loads resources through reflection
  (`UnityAssetsScriptLoader.LoadResourcesWithReflection` -> `Resources.LoadAll`), and IL2CPP stripped those
  reflection-only UnityEngine members, so the invoke jumped to a null method pointer and halted the whole wasm player.
  Fix: preserve `UnityEngine.Resources` + `UnityEngine.TextAsset` in `Assets/link.xml`. Verified live in a browser: the
  staged diagnostic (Script ctor -> sandbox -> host callback -> `unity_find` -> `unity_set_scale`) passes, and a real
  model turn found and scaled the demo cube via Full Lua.
- **429 retry now waits the provider's REAL window.** On WebGL, fetch cannot read `Retry-After` (CORS), so the single
  transient retry used a 2s formula and always landed inside a still-closed TPM window, wasting the whole rescue chain.
  `ResolveRateLimitBackoffMs` now parses the window from the error body ("Please try again in 14.017s" - Groq format,
  minutes+seconds, capped 20s, +250ms margin), and `BuildHttpException` surfaces it as `RetryAfterSeconds` on the typed
  error.
- **Tool-error accounting: partial success is progress.** The consecutive-error abort (3 strikes) now counts only
  ALL-failed batches/turns; a 4-of-5-successful spawn batch no longer pushes a run toward "max consecutive tool errors
  reached" (sequential, parallel and streamed paths).
- **Failed tool calls stay retryable verbatim.** Duplicate/echo signatures register only after a batch/turn that made
  progress; previously a transiently-failed call could never be retried with identical (correct) args - the
  pre-execution registration suppressed exactly the retry the error feedback asked for.
- **Tool loop parity upgrades (audit close-out).** History trimming now applies to the STREAMING tool loop too (shared
  `ToolCallHistoryTrimmer`; assistant/tool pairs never orphaned; default `maxToolCallHistoryMessages` is 20, 0 =
  unlimited). At the roundtrip cap or max-errors guard the model gets ONE final tools-disabled summarization turn
  instead of empty/canned text. Argument type-conversion failures feed the compact schema back to the model.
  Deterministic `tool_call_id` synthesis when a provider omits ids (same id on echo and reply); parse-error calls echo
  the model's raw argument string, not internal markers. Intra-batch/intra-turn identical calls all execute ("spawn tree
  x3" works; only the cross-turn echo guard remains). Non-streaming turns report whole-turn summed usage
  (`LlmUsageAccumulator`).
- **Tool-result wire hardening.** A `System.Text.Json.JsonElement` result can no longer reach the model as Newtonsoft's
  `{"ValueKind":N}` reflection garbage - the wire builder emits the element's actual JSON/string.

## 4.18.4 - transient-HTTP chain: request -> retry -> non-streaming fallback -> typed error (2026-07-04)

- **A transient HTTP failure (429/408/5xx) on the streamed path now walks the full rescue chain
  before any error reaches the player.** Previously 429 got its bounded retries and then threw;
  nothing fell back unless a SECOND backend was configured (FallbackLlmClientDecorator needs a
  secondary). Now: 1 request -> `RateLimitMaxRetries` (default 1) Retry-After-aware retries -> ONE
  plain non-streaming completion with a ZERO extra-retry budget -> only then the typed error
  (RateLimited/BackendUnavailable/...). 408 and 5xx joined 429 as retryable transients; the
  non-streaming path uses the same classification.
- EditMode: `RateLimited429Once_RetriesAndCompletes` (2 opens),
  `RateLimitedPersists_FallsBackToNonStreaming` (2 opens + exactly 1 completion),
  `RateLimited429Exhausted_ThrowsRateLimited` (fallback also 429 -> typed error, no hidden rounds).
  SSE fixture: 36/36.

## 4.18.3 — bounded HTTP 429 retries before the RateLimited error surfaces (2026-07-04)

- **An HTTP 429 no longer fails the turn on the first hit.** Previously 429 was never retried:
  the transient-retry classifier only matched local-model reload texts, so a burst-rate-limited
  provider (routine on OpenRouter `:free` tiers — verified live in a WebGL build) surfaced
  "Error: HTTP error 429" to the player immediately. Now both the non-streaming and the
  stream-open paths absorb up to `RateLimitMaxRetries` (default 2) extra attempts, honoring the
  `Retry-After` header when present (capped at 15s) and falling back to 2s/4s backoff, before the
  typed `LlmErrorCode.RateLimited` error surfaces.
- EditMode: `GetStreamingResponseAsync_RateLimited429Twice_RetriesAndCompletes` (two 429s absorbed,
  3 opens) and `GetStreamingResponseAsync_RateLimited429Exhausted_ThrowsRateLimited` (three 429s →
  typed RateLimited after exactly 1+2 attempts). SSE fixture: 35/35.

## 4.18.2 — starved-stream watchdog: abort keep-alive-only SSE attempts early (2026-07-04)

- **A starved SSE attempt no longer waits for the server to close the connection.** Confirmed in a
  WebGL production build: a proxy hiding an upstream failure behind HTTP 200 held each streaming
  attempt open for ~40s sending only `: keep-alive` comment lines, so the three empty-stream
  retries alone exceeded the host's 120s turn watchdog — the turn was cancelled before the 4.18.1
  non-streaming fallback could even start (`wallMs=120029 chunks=0 | cancelled`). Now, while an
  attempt has produced ZERO parsed deltas and nothing but SSE comment/blank lines has arrived, the
  attempt is aborted after `StarvedStreamFirstDeltaTimeoutSeconds` (default 15s) and the existing
  empty-stream retry/fallback path takes over immediately (starved-aborted retries also skip the
  extra backoff — the wait was already served). Worst case to fallback: ~45s instead of 2+ minutes.
  A genuinely slow model that streams real data lines (or nothing at all) is unaffected — the
  watchdog only fires on comment-only traffic before the first delta.
- EditMode: `GetStreamingResponseAsync_EndlessKeepAliveStream_AbortsEarlyAndFallsBack` (a stream
  that never closes and never sends a data line: 3 early-aborted attempts, exactly 1 non-streaming
  completion, fallback text surfaces through the stream).

## 4.18.1 — starved SSE stream falls back to a non-streaming completion (2026-07-03)

- **An SSE 200 with zero data deltas no longer eats the whole retry budget and no longer ends in
  silence.** A starved stream (typically an upstream rate limit hidden behind a proxy: HTTP 200,
  only keep-alive comments, no tokens — the "HTTP 200 but 0 parsed SSE deltas" warning) previously
  retried the stream up to 10 times with backoff (~a minute of a busy chat turn) and then threw
  `BackendUnavailable`, which surfaced to the player as no answer at all. Now the empty stream is
  retried only 3 times, after which the SAME turn falls back to ONE plain (non-streaming)
  completion — the same provider usually still answers it — and the answer is delivered through the
  streaming iterator as simulated updates (the existing no-SSE-transport path). Only if the plain
  completion also fails does the turn surface a typed error.
- EditMode: `GetStreamingResponseAsync_EmptyStreamRepeated_FallsBackToNonStreamingCompletion`
  (3 stream opens, exactly 1 non-streaming completion, fallback text surfaces through the stream).

### Runtime backend switching cross-reference (2026-07-03)

- **Docs:** `LLM_ROUTING.md` now cross-references the host-side runtime backend switching feature (`CoreAiBackend` in
  `com.neoxider.coreaiunity`) from the execution-modes section. The portable
  core is unchanged — switching is implemented entirely in the Unity host package on top of the
  existing `ILlmClientRegistry` legacy-fallback contract.

### Forced-tool-mode compat + local-transport hardening (2026-07-03)

- **`RequireSpecific` forced tool mode is now provider-portable.** Instead of MEAI's
  `ChatToolMode.RequireSpecific(name)` (whose wire form — a forced-specific `tool_choice` — some
  OpenAI-compatible local servers reject), `MeaiLlmClient.ApplyForcedToolMode` maps it to
  `RequireAny` while narrowing `options.Tools` to the single requested tool; post-call iterations
  restore the full tool list together with the usual switch back to `Auto`. An unknown
  `RequiredToolName` degrades to plain `RequireAny` with a warning instead of a guaranteed provider
  error.
- **`HttpClientOpenAiTransport` bypasses the system proxy for its shared clients** (`UseProxy =
  false`) so local LLM endpoints are never routed through a WinINET proxy/VPN driver. Deliberately
  does NOT also assign `Proxy = null`: on Unity Mono, `HttpClientHandler` defers property writes to
  an inner `MonoWebRequestHandler`, and that assignment throws `InvalidOperationException` lazily on
  the first request, poisoning every request through the shared client.
- **Stream-open failures now log the inner exception** (e.g. `WebException: ConnectFailure`) instead
  of only the generic "An error occurred while sending the request" wrapper, so a refused TCP
  connection is distinguishable from a mid-handshake reset in the log.

### Streaming-by-default task execution + transport-send retry (2026-07-03)

Two changes that make streaming the default execution path everywhere and keep it reliable against
local servers.

- **`AiOrchestrator.RunTaskAsync` now streams by default.** Each completion for a non-interactive
  agent task is obtained via `CompleteStreamingAsync` when `EnableStreaming` is on (new
  `CompleteForTaskAsync` helper collapses the stream into an `LlmCompletionResult`), so task execution
  runs through the same execute-as-you-stream tool path — including bounded-parallel tool calls — as
  chat, instead of the non-streaming `CompleteAsync`. It falls back to `CompleteAsync` only when
  streaming is disabled. All surrounding logic (context-overflow retry, structured-response
  validation, tool-only content synthesis, empty-response handling) is unchanged.
- **`MeaiOpenAiChatClient` retries a transport-level send failure on stream-open.** A pooled
  keep-alive connection the local server has already closed surfaces as
  `"An error occurred while sending the request"`; that no longer fails the whole request — a bounded
  couple of quick retries open a fresh connection, and a genuinely-down backend still surfaces
  promptly as `BackendUnavailable`.

### Parallel execute-as-you-stream tool calls (2026-07-03)

Until now only the batch path ran a turn's tool calls concurrently (`ExecuteBatchAsync`, bounded by
`MaxParallelToolCalls`); the execute-as-you-stream path executed strictly one-by-one, so a slow tool
stalled every call queued behind it even while the model kept streaming.

- **`ToolExecutionPolicy.ExecuteStreamedAsync` now schedules each drained call concurrently**, on a
  `SemaphoreSlim` bounded by the same `MaxParallelToolCalls` setting as the batch path. Its return type
  becomes `Task<ToolCallResult?>` (null when a call was scheduled for parallel execution; the result
  then surfaces at completion). Per-call duplicate suppression and the cross-turn echo guard are still
  decided synchronously at arrival (arrival order defines the turn signature); the per-call timeout is
  enforced inside `ExecuteSingleAsync` in each worker, exactly as on the batch path.
- **Serialized mutating built-ins are unchanged**: `IsSerializedTool` calls (`memory`, `manage_mods`,
  `manage_skills`) still chain on one ordered serial chain so two writes never overlap; independent
  tools run fully in parallel.
- **The turn closes through a new `CompleteStreamedTurnAsync`**: drains all in-flight calls (a
  cancelled/unfinished call becomes a failed slot — finalization never throws, and it also runs on
  mid-stream abort), collates results strictly in ARRIVAL order, then applies the existing turn-level
  semantics unchanged — whole-turn echo → one `RecordFailure`; otherwise one success/failure record;
  combined-signature registration. The drain is **bounded by the per-call tool timeout plus a small
  margin**, so a tool that ignores its cancellation token cannot hang finalization even on the abort
  path (which passes `CancellationToken.None`); only explicitly-disabled tool timeouts wait for natural
  completion.
- **`MaxParallelToolCalls <= 1` keeps the old strictly-sequential inline behavior byte-identical.**

### Streamed tool-call hardening from the independent audit (2026-07-03)

Four fixes to the execute-as-you-stream path, all found by a two-track code audit of the streaming
work below.

- **Multi-call echo turns now trip the consecutive-error guard.** `CompleteStreamedTurn` registers
  the turn's combined signature BEFORE recording the outcome and checks the `Add()` return value:
  a whole-turn echo (identical streamed turn already executed this request) records ONE failure —
  never a success — with a `duplicate` trace, mirroring the all-duplicate batch branch. Previously
  the re-executed calls succeeded and `RecordSuccess()` kept resetting the counter, so a model stuck
  echoing the same multi-call batch ran to the iteration cap instead of tripping max-consecutive-errors.
- **The SSE stall clock no longer counts consumer time.** `lastProgressUtc` re-arms AFTER the parsed
  updates for a line are yielded and consumed: the streaming iterator is pull-based and the consumer
  executes tool calls between `MoveNext`s, so re-arming on line arrival charged tool-execution time
  against the transport stall budget and aborted healthy streams with slow tools.
- **`DrainCompleted()` drains in strict provider index order across chunks.** Only the longest
  contiguous ready prefix of the `(index, sequence)` order is drained; a still-open earlier call
  blocks later closed ones, so dependent pairs (create → configure) can no longer execute out of
  order when a later call's JSON happens to close first.
- **Drained calls leave tombstones.** Fragments referring to an already-drained call (by id, or by
  index with no id) are ignored: OpenAI-compat servers that re-send cumulative argument strings or
  trailing empty deltas after a call drained can no longer create a fresh pending entry and execute
  the call a second time. A fresh id reusing a drained index is still treated as a genuinely new call.

### Wire protocol: one tool message per tool result (2026-07-03)

- **`MeaiOpenAiChatClient` now serializes a Tool-role message carrying several
  `FunctionResultContent` items into one OpenAI `tool` message PER result** (each with its own
  `tool_call_id`). Previously only the FIRST result reached the wire, so after a multi-call turn the
  model saw N `tool_calls` but a single answer and legitimately re-issued the "unanswered" calls on
  every round-trip — observed live in the game benchmark, where a 5-spawn turn ballooned into 15
  executed spawns (5+4+3+2+1 echo cascade) and tanked instruction-adherence scores across models.

### MaxOutputTokens: explicit 0 = unlimited (2026-07-02)

OpenAI-compatible `max_tokens` counts REASONING tokens too, so any finite cap silently starves a
long-thinking model: observed live with glm-5.2 on the benchmark's free-build scenario — the whole
4800-token per-turn cap went to thinking (`finish_reason=length`), zero tool calls, empty scene.

- **`0` now means "explicitly unlimited" at every level of the fallback chain** — per-call
  (`AiTaskRequest.MaxOutputTokens`), per-agent (`AgentBuilder.WithMaxOutputTokens(0)`,
  `AgentMemoryPolicy.SetMaxOutputTokens`), resolved by `AiOrchestrator` — and reaches the LLM client
  as `0`, which suppresses the global `ICoreAISettings.MaxTokens` fallback entirely: no `max_tokens`
  is sent, the provider uses its own default. `null`/negative still means "inherit the next level".
  This matches the existing `MaxToolCallRoundtrips` convention where `0` = unlimited.

### Text tool-call extractor: python-style keyword arguments (2026-07-02)

- **`LlmToolCallTextExtractor` now parses `name(key=value, ...)` calls into real typed arguments**
  (quoted strings unquoted, `true`/`false` → bool, numerics → numbers via invariant culture,
  `{...}`/`[...]` → parsed JSON). Previously a message like
  `world_command(action='spawn', targetName='Goal', x=0, y=0, z=2)` fell into the generic
  positional branch and collapsed into `{"input":"action='spawn'"}`, failing the tool's
  required-argument validation (observed live in the game benchmark). All-or-nothing gate: any
  non-`key=value` part falls back to the legacy positional handling.

### Execute-as-you-stream tool calls (2026-07-02)

Real-API streaming end to end: with a streaming provider, each native tool call now executes the
moment its argument JSON closes on the wire, instead of being buffered until the whole assistant
turn finishes.

- **`SseToolCallAccumulator.DrainCompleted()`** — while a streamed response is still arriving, any
  pending tool call whose accumulated argument JSON is already a complete object (string/escape-aware
  brace scan, trailing junk rejected) is emitted as a `FunctionCallContent` immediately and removed
  from the pending set. Calls with malformed/truncated JSON never drain early; they still finalize (with the parse-error
  marker) at end of stream.
- **`ToolExecutionPolicy.StreamedTurn`** (`BeginStreamedTurn` / `ExecuteStreamedAsync` /
  `CompleteStreamedTurn`) — executes calls one by one as they arrive while preserving the exact
  batch semantics of `ExecuteBatchAsync`: intra-turn duplicate suppression (same trace message),
  one success/failure record per turn for the consecutive-error guard, and end-of-turn echo
  signature registration so a later batch that repeats the streamed turn is still recognized.

### Benchmark: G7 comprehensive integration scenario (2026-07-01)

- `BenchmarkInfo.GroupDifficulty10` gained a `G7` entry (difficulty 9, hardest) for the new
  comprehensive-integration scenario group (world-building + Lua logic cross-consistency) added on the
  CoreAiUnity side — see `com.neoxider.coreaiunity`'s changelog for the scenario itself.
- `FailureAttribution` gained a `NotGraded` value: a scenario that ran fine but is deliberately excluded
  from the model's score (e.g. a fully custom-prompt free-build the built-in checkpoints weren't designed
  for). `BenchmarkReport.GradedResults`/`MeanBaseByScenario()` now both exclude it, consistent with the
  existing `Environment`/`Framework` exclusions.
- `RoleFitness`'s "Orchestrator / Director" role text now notes the current suite mostly measures
  task-level sequencing, not sustained multi-turn orchestration (weights/gates unchanged).

### Tool-calling hardening (2026-07-01 audit)

- **Reliable tool-result success detection.** `ToolExecutionPolicy.IsToolResultSuccess` no longer treats any
  text lacking the word "success" as success: it now recognizes a **truthy** JSON `error` / `ok:false` /
  `succeeded:false` / `success:false` (any casing) and plain-text failure prefixes, and classifies the
  result **before** it is truncated. A merely-present but null/empty/false `error` key (e.g. `MemoryResult`,
  which always serializes `Error`, null on success) is no longer misclassified as a failure.
- **Duplicate detection fixes.** Intra-batch duplicate calls of non-`AllowDuplicates` tools are now caught on
  the first turn (only the later identical calls are rejected, order preserved); duplicate signatures use the
  repaired **canonical** tool name so casing variants are detected; a repeated mixed batch still executes its
  `AllowDuplicates` calls; a batch where every call is a duplicate now correctly counts toward the
  consecutive-error guard instead of letting a repeating model loop past it silently.
- **Fail-closed tool-name repair.** Ambiguous case-insensitive name matches (two tools colliding under
  `OrdinalIgnoreCase`) are rejected as unknown instead of silently routing to the first match.
- **Atomic memory/skill mutations.** Added `IAtomicAgentMemoryStore.MutateAsync` + a keyed-lock fallback and
  `ISkillStore` atomic mutation so `memory` append/edit and `manage_skills` create/update are process-wide
  serialized read-modify-write — concurrent agent turns can no longer lose an append.
- **SSE tool-call parsing.** `SseToolCallAccumulator` keys pending calls by stable id (falling back to index);
  a differing id on an existing index starts a new call, and missing-index with multiple pending calls is
  flagged instead of merging fragments. Provider-native `reasoning_content` is no longer surfaced as visible
  assistant text (consistent with the streaming path).
- **Tool schema/contract truthfulness.** `DelegateLlmTool` derives `ParametersSchema` from its generated
  MEAI function schema; `CompatibilityLlmTool` description matches its `string[]` contract; `WaitLlmTool`
  states over-max seconds are clamped; `InventoryLlmTool` null-checks its provider.

- **Lua WorldEdit prompts/docs use the new world API.** Core Lua tool descriptions and built-in agent
  prompts now point agents at `coreai_world_spawn({...})`, `coreai_world_change(name, {...})`,
  `coreai_world_set_color`, and `coreai_world_destroy` instead of the legacy move/rotate/parent helper set.
  `LUA_GAME_API.md` was updated to match the current Unity world-command surface and to call out
  per-axis scale for meter-accurate objects.
- **Optional per-request system-prompt override** (`AiTaskRequest.SystemPrompt`). When set, the prompt
  composer uses it as the role's base prompt while still prepending the universal prefix; empty = unchanged (the
  registered role prompt). Lets a caller give a task-specific system prompt on a shared role.
- **Native tool schemas are self-describing.** On the native tool-calling path the JSON schema is generated
  from the C# delegate signature, so parameter descriptions reach the model ONLY via
  `[System.ComponentModel.Description]` attributes — the `ParametersSchema` string only feeds the text path.
  Added `[Description]` to the delegate params of the core tools (Memory, GameConfig, Compatibility,
  CallSkill, ManageSkills, ReadSkill, Wait, Lua, LuaMods). Without it the model saw bare unlabeled params.

## 4.17.0 - 2026-06-30

- **Tool-call history defaults to unlimited (`MaxToolCallHistoryMessages = 0`).** It was 20, which silently
  trimmed the oldest assistant+tool pairs during a long tool-calling turn — so a 30+ step build forgot its
  earliest steps and repeated them. `0` = keep the full history; conversation summarization + overflow
  retry still bound very long sessions. Changed across `ICoreAISettings`, the `CoreAISettings` const, and
  `CoreAISettingsOptions`.
- **Per-agent / per-task tool-call roundtrip cap.** `MaxToolCallRoundtrips` can now be overridden per
  agent (`AgentBuilder.WithMaxToolCallRoundtrips(int?)`) and per call (`AiTaskRequest.MaxToolCallRoundtrips`),
  in addition to the global `ICoreAISettings.MaxToolCallRoundtrips`. Priority: per-call &gt; per-agent &gt;
  global. A value of **`0` means UNLIMITED** (no safety valve), `null` inherits the next level, positive
  caps the loop. Wired end-to-end through `LlmCompletionRequest` → `SmartToolCallingChatClient`.
- **Default cap raised 10 → 20**, and the built-in **Programmer** and **Creator** roles now default to
  `0` (unlimited) since they routinely need many tool roundtrips per turn (code iterate / full build).
- **Clearer stop message.** When the cap is hit, the warning now names the role, the cap, its source (global vs
  per-agent/per-call), and exactly how to raise or disable it.
- **Honest throughput metric.** `GenerationTokensPerSecond` is documented and labeled as **provider-call**
  tok/s (prefill + decode), not decode-only — it reads lower than LM Studio, which excludes prefill. True
  decode-only timing needs TTFT (streaming-only); see the new test and `TOKENS_PER_SEC_FIX_PLAN.md`.
- **`BenchmarkInfo.GroupDifficulty10`** — one canonical 1–10 difficulty per group, the single source the
  editor RUN tab and the scenario/progress now both read.

## 4.16.0 - 2026-06-30

- **`AllowWorldPrimitives` setting** (`ICoreAISettings`, default `true`) gates the `world_command` spawn
  primitive fallback; `SetMaxToolCallRoundtrips` override added for benchmark/bootstrap.
- **`component_command` curated catalog** — `ComponentLlmTool` + `ICoreAiComponentCommandExecutor`: add /
  remove / set / list supported Unity components with no reflection. Mirrored by `coreai_component_*` Lua
  bindings.
- **`BenchmarkInfo`** suite identity (name + `v1`), `BenchmarkReportFormatter` / `ModelComparison` tweaks.
- **Decode tok/s fix** — report `max(provider, tokenizer-estimate)` including tool-call JSON so tool-only
  runs no longer undercount throughput to ~0.3 tok/s.

## 4.15.3 - 2026-06-30

- **Free, ambitious castles.** The G6 prompt swaps the rigid coordinate blueprint for full creative freedom
  within the -9..9 range, pushing the model to build the most impressive castle it can (towers, walls, gate,
  keep, flags + as many extras as it wants) — so each model's character shows.
- **G6 is off by default.** The castle hero is a non-scored bonus visual, so its toggle now defaults to off
  in the benchmark window; enable it explicitly (window toggle or `COREAI_BENCHMARK_GROUPS=…,G6`).

## 4.15.2 - 2026-06-30

- **Model name on every scene/castle screenshot.** The baked header now leads with the model id (long
  hyphenated ids wrap onto two lines and shrink to fit) above the scenario/score/verdict line, so each
  hero image is self-identifying.
- **Recognizable castles.** The G6 free-build prompt now hands the model an explicit coordinate blueprint (corner
  towers, perimeter walls with a gateway gap, central keep, flags) and invites extra decorations,
  and the output-token budget is raised, so even small local models produce a clean square castle instead
  of scattered cubes.

## 4.15.1 - 2026-06-30

- **Averaged repetitions.** When a scenario is run multiple times, the report now aggregates each
  scenario by the **mean (average)** of its repetitions instead of the median (suite score = mean of
  per-scenario means). The report section is retitled "Scenario means (average over repetitions)".
- **Opt-out of repetition.** Scenarios expose `Repeatable` (default true); a visual one-off such as the
  G6 castle hero sets it false so it runs exactly once even when the suite repeats every other scenario.

## 4.15.0 - 2026-06-30

- **feat(benchmarking): Game-Creation Benchmark reporting polish.** The portable reporting core now supports
  the G6 castle free-build hero scene, per-model model-card radar/role summaries, role-shaped scene result
  images with ghost markers for missing expected objects, decode-vs-effective tok/s reporting, and
  cross-model comparison data for the TerminalBench-style bar chart with ranked or pinned-first ordering.
- **Benchmark sweep and stability metadata.** Reports preserve repetition counts for median-stability
  comparisons, expose the fields used by LM Studio multi-model sweeps, and keep decode throughput
  comparable to LM Studio while also showing end-to-end effective throughput for the whole agentic session.
- **Audit fixes.** Benchmark rendering and serialization paths were tightened to avoid material/mesh leaks
  and to persist generation-time fields needed by Markdown, JSON, model-card, scene-image, and comparison
  reports.

## 4.14.0 - 2026-06-29

- **feat(benchmarking): portable Game-Creation Benchmark scoring core.** New unit-tested benchmark
  primitives live under `Assets/CoreAI/Runtime/Core/Features/Benchmarking`, with 0..100 scoring across
  Tool correctness, Intent & sequence, Task completion, Determinism, Reasoning, and Instruction adherence.
- **Subtractive instruction-following.** Constraint scenarios score from 100 down — each violation costs
  its compliance checkpoint plus a per-occurrence penalty, with a mandatory core task so "do nothing"
  can never score 100.
- **Game-fitness by role.** A new `RoleFitness` core type turns the dimension scores into a 0..10 fit
  rating per game-dev role (NPC, Mechanic/GameMaster, Scene/Tool Operator, Programmer, Orchestrator/Director,
  QA) with gates and an overall rating, so a tiny 2B/0.8B model reads clearly as 'Not suitable for agentic
  roles' instead of a misleading mid score. A role is only rated when the run actually measured every
  dimension it depends on — a partial (single-group) run marks the affected roles 'Not assessed' instead
  of over-claiming — and the headline overall reflects agentic roles only, so a chatty model cannot inflate
  it through the NPC score.
- **Efficiency scoring.** The benchmark adds a gated efficiency bonus for fewer tokens and less time (split token/time,
  base score must be >=90, capped at 20), reports honest generation tokens/sec from
  completion tokens only, uses per-scenario timeouts and per-scenario medians over repetitions, retries
  transient/crash failures, and excludes environment failures from the model score.
- **Self-explanatory scene screenshots.** World scenarios render a real Unity screenshot with a baked
  header (scenario, score and PASS/PARTIAL/FAIL verdict, tinted by outcome) and a "what it checks" caption.
  Objects are drawn by role (capsule/sphere/coin/post) with a ✓/✗ status, and expected objects the model
  never built appear as ghosts — so the picture alone shows how the model did. A per-model "model card"
  (dimension radar + role bars) makes two models comparable at a glance. `ScenarioResult` carries the PNG
  plus the description for the report.

## 4.13.0 - 2026-06-28

- **feat(tools): parallel tool-call execution.** `ToolExecutionPolicy.ExecuteBatchAsync` now runs a turn's
  tool calls concurrently, bounded by the new `MaxParallelToolCalls` setting (default 4; 1 = sequential
  fast-path). Result order is preserved (collated by index), state-mutating built-ins (`memory`,
  `manage_mods`, `manage_skills`) are serialized so writes never race, and per-call timeout / duplicate
  rejection / forced-tool reset / consecutive-error counting / cancellation semantics are unchanged.
- **feat(tools): Hermes / Qwen-Agent XML tool-call parsing.** `LlmToolCallTextExtractor` now recovers the
  `<tool_call><function=NAME><parameter=KEY>VALUE</parameter>…</function></tool_call>` template many local
  GGUF models emit as text when native `tool_calls` is empty (parameter values kept as strings; wrapper
  tags stripped). Joins the existing JSON / `arguments_json` / `read_skill(...)` / `Action=write` formats.
- **feat(context): real BPE token counting.** `ITokenCounter` + `BpeTokenCounter` implement byte-level BPE
  (cl100k_base / o200k_base, resolved by `BpeEncodingResolver`) for exact pre-flight counts, loaded via
  `IBpeRanksProvider`. Falls back automatically to the calibrating estimator on unknown model / missing
  data / AOT load failure. Activate by adding the tiktoken rank files (see CONTEXT_MANAGEMENT_ROADMAP).
- **feat(skills): agent-authored skills.** New `manage_skills` tool (create/update/list/get/delete) +
  `ISkillStore` lets the model write, version (via `ILuaScriptVersionStore`), persist, and immediately
  reuse its own skills through the same role's `read_skill` catalog. `AgentBuilder.WithSkillAuthoring(...)`.

## 4.12.1 - 2026-06-28

- **fix(prompts): memory-usage instruction now reaches native tool-calling roles.** In
  `AiToolContractPromptFormatter`, the positive memory guidance ("when asked to remember/save/record,
  call the memory tool") lived *after* the `supportsNativeToolCalling` early-return, so native
  tool-calling roles whose base prompt never mentions memory (e.g. Creator) received **no** memory
  instruction at all and silently ignored "remember the …" tasks — leaving it to the model to infer.
  The detection + a strengthened imperative now run ahead of the early-return, so both the native and
  text-shaped paths get it (gated on the role actually having the `memory` tool). Tests:
  `DeterministicToolContractEditModeTests` (native+memory includes the imperative; native without memory
  omits it).

## 4.12.0 - 2026-06-28

- **Lua mod versioning (`manage_mods versions` / `revert`).** Mod load/reload now records a revision per
  edit into the existing `ILuaScriptVersionStore` (keyed `mod:<id>`); `LuaModManifest.Version` auto-derives
  from the revision count. New `manage_mods versions` lists the revision history (revision 0 = original) and
  `manage_mods revert` rolls a mod back to a recorded revision — a non-destructive revert (the reload
  re-records the restored source as the new current revision, so history stays an audit trail). A no-op
  reload (identical source) does not grow history. With no version store wired, load/reload still work and
  `versions` reports no history.
- **Runtime mod-handler error feedback (`manage_mods diagnostics`).** A hook that throws during `Tick`
  previously only raised `ModHandlerErrored` + counted toward host-side auto-unload; it is now also recorded
  in a bounded ring buffer (`MaxRetainedHandlerErrors = 32`, newest kept) so the agent can poll
  `manage_mods diagnostics` next turn to learn of runtime handler failures and repair the mod.
  `GetRecentHandlerErrors` / `ClearRecentHandlerErrors` expose and acknowledge the buffer.

## 4.11.5 - 2026-06-27

- **Lockstep package version.** No portable CoreAI API or runtime behavior changed in this drop; the bump
  keeps `com.neoxider.coreai` aligned with `com.neoxider.coreaiunity` 4.11.5 (WebGL non-streaming
  completions fix) so UPM consumers keep both package versions in sync.

## 4.11.4 - 2026-06-26

- **Lockstep package version.** No portable CoreAI API or runtime behavior changed in this drop; the bump
  keeps `com.neoxider.coreai` aligned with `com.neoxider.coreaiunity` 4.11.4 (WebGL chat render cap fix)
  so UPM consumers keep both package versions in sync.

## 4.11.3 - 2026-06-23

- **Lockstep package version for Unity inspector fix.** No portable CoreAI API or runtime behavior
  changed in this drop; `com.neoxider.coreai` is versioned with `com.neoxider.coreaiunity` so UPM
  consumers can keep both package versions aligned.

## 4.11.2 - 2026-06-23

- **Force-inject a skill into agent history (no model turn).** New
  `AgentSkillInjection.InjectSkillIntoHistory(store, roleId, skill)` pushes a `SkillSet`'s `read_skill`
  payload (instructions + tool schemas) straight into a role's history — exactly as if the agent had
  already called `read_skill` — without running the agent. The agent does not start a response; the skill
  is just available on its next turn. Stored with the internal `"tool"` history role, so the model sees it
  while the visible chat stays clean. `ReadSkillLlmTool.BuildSkillPayloadJson` builds the payload (always
  includes instructions, not gated on the skill having callable tools).

## 4.11.1 - 2026-06-23

- **Tool failures are surfaced again, accurately.** A failed tool-only turn now resolves to
  `Tool call failed: <tool>: <reason>.` (e.g. `manage_mods: attempt to index a function value`) instead of
  the misleading generic `LLM request failed.` / `structured validation failed`. This reverses the 4.10.4
  hide at the orchestrator level; the chat UI still gates these `Tool call …` lifecycle lines symmetrically
  by `ShowToolCallsInChat` (hidden = hidden for both success and failure), so a clean-chat configuration
  stays clean while the model always receives the full error. Restores the `AiOrchestratorHistory` /
  `AiOrchestratorToolFailureFallback` tests that pin this behavior.
- **Documented tool-call result logging.** `TOOL_CALL_SPEC.md` now describes the per-call
  `[ToolCall] … status=OK|FAIL dur=…ms args=… result=…` debug line and the `LogToolCalls` /
  `LogToolCallArguments` / `LogToolCallResults` / `LogMeaiToolCallingSteps` flags, plus how success/failure
  is surfaced to the model vs the user. New EditMode tests assert the FAIL line carries the tool name,
  status, and the real result detail.

## 4.11.0 - 2026-06-23

- **Live-turn diagnostics.** `AgentTurnTrace` now carries the turn `Status` (`Completed`/`Failed`),
  a `RecordedAtUtcTicks` timestamp, and the observed `ToolCalls` (name, success, duration, source,
  detail). `AiOrchestrator.RecordTrace` populates these from the completion result without changing
  orchestration or persistence behavior.
- **Readable turn-trace sink.** New `IAgentTurnTraceReader.TryGetLatestTrace(roleId, out trace)`.
  `InMemoryAgentTurnTraceSink` implements it, retaining the latest trace per role (bounded) in
  addition to the existing ring buffer. The default `NullAgentTurnTraceSink` is unchanged, so the
  feature degrades gracefully when no readable sink is registered.

## 4.10.5 - 2026-06-22

- Restore live token streaming for tool-declared turns (4.10.4 buffered them and lost streaming).
  Keep the failed-tool status suppression.

## 4.10.4 - 2026-06-21

- **Failed tool-only completions stay model/internal-only.** `AiOrchestrator` no longer synthesizes visible
  `Tool call failed: ...` / `Tool calls failed: ...` assistant text when a streaming or non-streaming tool
  round has no real model answer. The Unity streaming retry instruction for failed tools is unchanged.

## 4.10.3 - 2026-06-21

Adversarial module audit fixes (core). Two independent passes (find + verify) over the LLM transport,
orchestration/context, memory/skills, and Lua-execution clusters; the items below were confirmed by both.

- **SSE idle-timeout no longer leaks timers.** `MeaiOpenAiChatClient.ReadWithIdleTimeoutAsync` drove a
  fresh `Task.Delay(timeout)` per 8 KB read and never cancelled it when the read won, leaving one live
  timer + `CancellationTokenRegistration` per read for the full timeout. It now uses a per-read linked
  CTS, cancels it on the hot path, and observes the abandoned read so a post-dispose fault is not raised
  as an unobserved task exception.
- **Unified error path for the exception-based retry loop.** `LoggingLlmClientDecorator` now catches
  `OperationCanceledException` (rethrow) and non-retryable exceptions (structured `Ok=false` result)
  inside the exception-retry loop, matching the result-based loop instead of letting a raw exception
  escape `CompleteAsync`.
- **Order-independent duplicate tool-call detection.** `ToolExecutionPolicy` canonicalizes argument keys (sorted) before
  hashing the call signature, so the same call re-emitted with a different key order is
  recognized as a duplicate.
- **Token-calibration fixes.** The streaming path no longer double-feeds the calibration EMA (the
  redundant `RecordTokenObservation` after `SanitizeAndPublish` was removed), and
  `CalibratingTokenEstimator` persists the scale **after** releasing its lock so estimation no longer
  serializes behind a disk write.
- **Context-overflow retry actually shrinks.** When history summarization is disabled (or a fixed recent
  budget override is set), `AiOrchestrator` now clamps the history budget by the per-retry-shrunk policy
  budget, so a context-overflow retry no longer re-sends a byte-identical oversized request.
- **Streaming consumer cancels its producer.** `QueuedAiOrchestrator` links a consumer-abandonment token
  into the producer, so breaking out of the public stream (without cancelling the caller token) stops the
  inner LLM stream instead of draining it into an unbounded queue off-screen.
- **Injective memory scope keys.** `ScopedAgentMemoryStoreDecorator` length-prefixes each scope part, so
  distinct user/session tuples can no longer collide on the same key (a cross-user isolation breach). The
  unscoped default path (bare role id) is unchanged.
- **Skill tool-name collisions are visible.** `call_skill_tool` keeps the first-registered tool for a
  duplicate name (deterministic) and logs a warning, instead of silent last-write-wins misrouting.
- **Memory tool correctness.** `append` now dedupes on whole trimmed lines (not a case-insensitive
  substring, which silently dropped short facts), and mutations load the state once and thread it through
  `SaveMutation` instead of re-reading the store mid read-modify-write.
- **Lua mod runtime hardening.** Event dispatch snapshots the handler list (so a handler calling
  `hooks_on` for the in-flight event can no longer throw `InvalidOperationException` out of `Tick`),
  honours the no-drop contract by only dequeuing an event when the budget covers all its handlers, and
  guards per-mod dispatch so one mod cannot abort the whole tick. `SecureLuaEnvironment.RunChunk` now
  applies the documented `OneShotHardLimitSteps` (500k) instead of the guard's 200k default.

## 4.10.2 - 2026-06-21

- Version aligned with `com.neoxider.coreaiunity` (the packages are kept in lockstep with identical versions). There
  were no functional core changes; this release's changes were in the Unity layer (see `CoreAiUnity/CHANGELOG.md`: chat
  tool-call notification display fix and EditMode test fixes).

## 4.10.0 - 2026-06-20

- **Vision / image input (core).** `MeaiOpenAiChatClient` now serializes image content (MEAI
  `DataContent` / `UriContent` with an `image/*` media type) on a message as OpenAI multimodal
  `content` parts (`{type:"text"}` + `{type:"image_url"}` with a data URI), so a vision-capable model
  actually receives attached images. Text-only messages are unchanged. Exposed
  `BuildOpenAiMessageContent(...)` for verification (covered by `MeaiOpenAiVisionEditModeTests`).
- **Persistent file-backed Lua mod packages.** New `ILuaModSourceStore` (with `NullLuaModSourceStore`
  default and a host-side `FileLuaModSourceStore`) persists a mod's **source plus its
  `LuaModManifest`** (`id`, `name`, `description`, `version`, `author`, `capabilities`, `active`,
  `entry`). The file-backed store lays each package out under
  `persistentDataPath/CoreAI/Mods/<id>/` as `manifest.json` + `main.lua`. This is separate from the
  per-mod `store_set`/`store_get` key/value store (`FileLuaModStore`); the source store persists the
  mod itself. With no store wired the runtime uses `NullLuaModSourceStore` and behaves exactly as
  before (in-memory only).
- **Auto-persist + rehydrate.** `LuaModRuntime` gains a `sourceStore` constructor parameter (appended
  with a default, `autoPersistMods` defaults to `true`, so all existing callers compile unchanged).
  Every successful `LoadMod` / `ReloadMod` auto-saves the source and manifest; `UnloadMod` marks the
  stored package dormant (`Active = false`) instead of deleting it. All store calls are best-effort —
  a store failure is logged and never aborts a load. On startup `RehydrateFromStore(hostGrant,
  allowFull = false)` re-loads every active stored mod, returning the count restored, so a mod loaded
  once via chat survives a restart. The `manage_mods` tool auto-persists through this path.
- **Export / import / forget — move mods between players.** `ExportMod(id)` returns a self-contained
  bundle `{"manifest":{...},"source":"..."}` (or `null` for an unknown id); `ImportMod(bundleJson,
  hostGrant, allowFull = false)` loads it on another host; `ForgetMod(id)` permanently removes the
  stored package. The `manage_mods` tool exposes the matching `export`, `import`, and `forget` actions
  alongside `load`, `reload`, `unload`, `list`, and `get_source`. A mod folder can also be copied
  directly between players' `persistentDataPath/CoreAI/Mods/<id>/`.
- **Full OFF by default for persisted/shared mods (security).** `RehydrateFromStore` and `ImportMod`
  both intersect the mod's requested capabilities with the host grant and then strip
  `LuaCapabilities.Full` unless the host explicitly passes `allowFull: true`. Capability parsing is
  fail-closed (an empty/unparsable manifest capability string resolves to `None`, not `All`). A
  persisted, rehydrated, imported, or copied mod can never silently escalate to reflection access.
- **First-class `.lua` TextAssets.** A `.lua` ScriptedImporter imports any `*.lua` file as a
  `TextAsset`, so mods can be authored with a real `.lua` extension (editor recognition, drag-and-drop
  references) instead of the `.lua.txt` workaround; `asset.text` returns the source. The importer is
  text-only with no MoonSharp dependency, so it works in no-Lua builds too.
- **Docs.** Added `FIRST_MOD.md` ("Your first Lua mod in 5 minutes"): what a mod is, a copy-paste
  minimal mod, the capability tiers, the three ways to load (agent / C# / `.lua` TextAsset),
  persistence, sharing, and a Full-mode example with the security note. `LUA_GAME_API.md` gains a
  Persistence & Sharing section; `LUA_ACCESS_MODES.md` notes that persisted/shared mods are non-Full
  by default. Ships with a no-LLM Full-mode mod demo and example `.lua` mods.

## 4.9.0 - 2026-06-20

- **Context pruning — stale reasoning.** `ConversationHistoryPruner` now strips stale
  `<think>…</think>` reasoning blocks from every assistant turn except the newest one (lossless,
  prune-before-summarize, prompt-copy only — durable history is untouched). Assistant turns that are
  pure reasoning are dropped. Completes the roadmap §7 "prune stale thinking" item alongside the
  existing superseded-tool-result and duplicate collapsing.
- **WebGL Lua (core).** `SecureLuaEnvironment.WebGlLuaOptIn` + `ICoreAISettings.EnableLuaOnWebGl`
  (default **`true`**): `IsSupported` now honors the setting on the WebGL player instead of a hard block.
  Added `SecureLuaEnvironment.TryRunSelfTest(out report)` for a player-side sandbox self-test.
- **Audit hardening (core).** Sandbox now caps `string.format` output (allocation-bomb parity with
  `string.rep`). `LuaModRuntime` adds a global per-tick event-dispatch budget on top of the per-mod cap (bounds
  worst-case main-thread stall with many mods; surplus carries over, never dropped). Lua
  world-transaction state is reset/aborted on every top-level run (`ILuaTransactionScope`) so an aborted
  `coreai_world_begin` cannot leak buffered commands into the next script. The streaming SSE tool-call
  accumulator keys parallel calls by index and **surfaces** malformed/truncated argument JSON instead of
  silently sending empty args. `SmartToolCallingChatClient.TrimToolCallHistory` trims assistant+tool turns
  as coupled pairs so a `tool` message is never orphaned (provider 400). Re-audit follow-ups: the
  world-transaction reset also covers the mod tick loop (per guarded handler/timer); malformed streamed
  tool-call arguments are **rejected before execution** (not just logged); mod event dispatch rotates
  round-robin so no mod starves under sustained load; SSE tool calls emit in ascending index order.

## 4.8.1 - 2026-06-19

- **Release sync.** `com.neoxider.coreai` is bumped to `4.8.1` to stay version-aligned with
  `com.neoxider.coreaiunity`. No portable-core API changes; the Unity package adds Unity 6.5
  `PanelRenderer` chat-host compatibility while preserving the Unity 6.3 `UIDocument` path.

## 4.8.0 - 2026-06-18

- **Chat UI text options.** Added optional `ICoreAiChatTextOptions` and matching `CoreAiChatOptions` fields for
  send/stop/clear/collapse/open-chat labels and tooltips. The original `ICoreAiChatOptions` contract remains
  source-compatible for host projects that provide custom options.

## 4.7.0 - 2026-06-18

- **Reflection-free skill proxy path.** `call_skill_tool` no longer manually reflects delegates, `Task.Result`, or
  parameter metadata. The proxy now invokes skill tools through `IJsonInvocableLlmTool` when available, or through
  the existing MEAI `AIFunction` contract.
- **Skill actions and tool calls.** `DelegateLlmTool` now exposes both `IAIFunctionLlmTool` and
  `IJsonInvocableLlmTool`, so delegate-backed tools and void actions can be placed inside `SkillSet` and called via
  `call_skill_tool`; empty/void results return an explicit `{"success":true}` payload to the model.
- **Skill-only agents validate correctly.** `AgentBuilder.ValidateOnBuild()` now treats registered skills as a valid
  tool source for `ToolsAndChat` / `ToolsOnly` agents instead of warning that no tools are present.

## 4.6.2 - 2026-06-18

- **Version alignment.** Patch release aligned with `com.neoxider.coreaiunity` 4.6.2 for UPM consumers that pin
  matching package versions.

## 4.6.1 - 2026-06-18

- **NoLua package compile fix.** Patch release aligned with `com.neoxider.coreaiunity` 4.6.1 so UPM consumers can
  pin matching versions when Lua is disabled.

## 4.6.0 - 2026-06-18

- **SkillSet tool execution hardening.** `read_skill` / `call_skill_tool` now share a resolver that supports
  `DelegateLlmTool`, `IAIFunctionLlmTool`, and `IAIFunctionsLlmTool`, serializes structured MEAI results
  consistently, and returns explicit tool results or errors back to the model.
- **Skill meta-tools respect allowlists.** Restricted tool runs keep the SkillSet meta-tools when the allowlist
  intersects a skill's inner tool names, so agents can still call allowed tools through `call_skill_tool`.
- **Required-tool retry.** Smart tool calling retries a required tool when the model emits plain text or omits
  the call, then switches back to auto tool choice after the forced call succeeds.
- **Agent session diagnostics split.** `AgentSessionSnapshot` now exposes separate system-prompt and history-only
  text views, and live role discovery can include prompt-provider roles from manifests in addition to policy roles.
- **Memory tool argument tolerance.** `memory` write/append/insert/delete/rename operations accept `new_text` as a
  fallback content field when a model fills the edit field instead of `content`.
- **Lua access-mode docs cleanup.** Replaced the old access-mode audit artifact with `LUA_ACCESS_MODES.md` and
  moved non-blocking future Lua/world work into the Unity backlog.

## 4.5.0 - 2026-06-18

- **Repository line-ending normalization.** Added Unity-friendly `.gitattributes` coverage for source, YAML assets,
  Visual Studio project files, and common binary assets to prevent CRLF/LF churn and binary phantom diffs.
- **Streaming context-overflow recovery.** `AiOrchestrator.RunStreamingAsync` now mirrors the bounded
  `MaxContextOverflowRetries` recovery path from `RunTaskAsync`, rebuilding the request with increasing
  `ContextRetryLevel` before any visible stream text is emitted.
- **Cache-safe memory placement.** Tail placement is now the only runtime path, and the old prefix-placement
  setting was removed. The stable `## Memory` system-prefix block is a cached snapshot; mid-session memory edits
  are sent as a separate `## Memory (updates)` system-role tail message, then consolidated back into the prefix
  only at a cold-cache boundary: initial snapshot, conversation compaction, or context-overflow retry.
- **Memory read action.** The built-in `memory` tool now supports `action = "read"` and returns the current durable
  memory document, length, and latest version without mutating the store.
- **Wait tool.** Added portable `WaitLlmTool` and `AgentBuilder.WithWaitTool(...)` so an agent can intentionally
  pause for a bounded number of seconds, receive a normal tool result, and continue the same tool-calling loop.
- **Tool-result pairing regression coverage.** EditMode tests now guard that native tool calls are followed by
  `FunctionResultContent` with the original call id, so the next model iteration receives the actual tool result.
- **Empty tool-result normalization.** A tool that returns `null` or an empty payload is now converted into an
  explicit successful JSON tool result instead of silently looking like a missing return.
- **Token calibration persistence.** Added `ITokenCalibrationStore`; Unity hosts persist calibration scale per model
  while portable hosts keep a no-op default store.
- **Full Lua blacklist policy.** Full-tier reflection bindings can now receive an `IFullLuaAccessBlacklistPolicy`
  so host games can deny selected component types or members even when Full Lua access is enabled.
- **Lua mod MessagePipe bridge.** `LuaModRuntimeTicker` publishes `LuaModEventEmitted` through MessagePipe for host
  UI/telemetry/repair flows that should observe persistent mod `report()` output without polling the runtime.

## 4.4.0 - 2026-06-15

> Context management overhaul (Claude Code / Cline / Kilo-grade): prefix/tail placement, threshold compaction,
> tool-result policy, API-token calibration, bounded overflow recovery, context pruning, world-state tail, deterministic
> prefix, prompt-cache verification + tool-call/memory fixes. See entries below.

- **Agent memory clear regression fix.** The memory tool `clear` action now removes the role key instead of saving an
  empty versioned row.
- **Tool result memory defaults.** Built-in `Programmer` and `CoreMechanicAI` now default to
  `ToolResultMemoryPolicy.Full`; other built-in roles keep `CompactSummary`.
- **Prompt-cache usage verification.** Added cache read/write token counters to LLM completion/stream
  results, `LlmUsageRecord`, `LlmUsageReported`, and turn diagnostics, with MEAI
  `UsageDetails.AdditionalCounts` parsing for provider cache counters.
- **Compaction by threshold.** Added `ICoreAISettings.ConversationCompactionTriggerRatio` (default `0.8`)
  and `ConversationContextBuildArgs.CompactionTriggerRatio`. Deterministic and LLM-assisted context managers
  now leave all history verbatim and do not call `SaveSummary` while estimated history tokens are below
  `historyBudget * ratio`; unset/invalid request ratios fall back to the CoreAI default threshold.
- **Deterministic tool contract prefix.** Added shared ordinal-by-name tool ordering, canonical
  Newtonsoft JSON schema rendering with recursively sorted object keys for text-shaped tool contracts,
  and EditMode regression coverage that guards stable fixed-input system prefixes from generated
  GUID/timestamp leakage.
- **Dynamic world-state observation placement.** `AiPromptComposer.BuildRuntimeContext` now exposes the
  per-role/global runtime context section independently, and the tail-placement path can send it as the last
  system-role chat-history message headed `## World State`; flag-off placement in the system prompt was removed
  in 4.5.0.
- **Context editing before compaction.** Added `ConversationHistoryPruner` and roadmap §7 settings
  (`EnableContextPruning`, `MaxRetainedToolResultMessages`) so prompt-history copies collapse exact
  consecutive duplicates and retain only the newest durable `tool` / `## Tool Results` observations before
  budget partitioning. Durable chat history stores are not modified.
- **Emergency context-overflow recovery.** `AiOrchestrator.RunTaskAsync` now performs bounded
  multi-pass recovery for `LlmErrorCode.ContextLengthExceeded`: `ICoreAISettings.MaxContextOverflowRetries`
  defaults to `3` (`0` disables), retry passes advance `ContextBudgetRequest.ContextRetryLevel`, and
  `DefaultContextBudgetPolicy` applies a `0.75^level` history-budget factor instead of the old one-shot
  halving.
- **Token accounting calibration.** Added a portable `CalibratingTokenEstimator` registered as the default
  `ITokenEstimator`, with Latin-preserving script-aware estimates, higher Cyrillic/CJK density, and bounded
  EMA calibration from observed real prompt-token usage behind `ICoreAISettings.EnableTokenCalibration`
  (default true). `HeuristicTokenEstimator` remains as the simple fallback.
- **Tool result memory policy.** Added per-role `ToolResultMemoryPolicy` with default
  `CompactSummary`; executed tool results can now persist into chat history as one `tool` entry and
  replay as provider-safe user observations on later turns.
- **Context prefix stability flag.** Added an opt-in setting so `## Conversation Summary` can be sent as the first
  system-role chat-history message, before recent verbatim turns, instead of rewriting the system prompt prefix.
  The opt-in flag was later removed when tail placement became the only supported path.
- **Default context window raised to 128K.** `CoreAISettings.ContextWindowTokens` and related
  last-resort context-budget defaults now use `131072` tokens instead of `8192`; per-role
  `RoleMemoryConfig.ContextTokens` defaults to `0`, meaning inherit the global
  `ICoreAISettings.ContextWindowTokens` unless a role explicitly overrides it.
- **Agent session inspector Edit Mode snapshots.** `AgentSessionInspector` can now build a read-only best-effort
  snapshot from serialized settings/prompts/policy inputs and marks live request-only fields as
  `(unavailable in Edit Mode)`.
- **Conditional tool contract prompt.** Native tool-calling backends now receive the minimal
  `## Tool Contract` guidance while text-shaped/local backends keep the full `Available tools`,
  schema, and JSON-call prompt block.
- **OpenAI-compatible reasoning controls.** `IOpenAiHttpSettings` now exposes a tri-state
  `ReasoningMode` (`ProviderDefault`, `Disabled`, `Enabled`), optional `ThinkingBudgetTokens`, and
  `ExtraBodyJson`. `MeaiOpenAiChatClient` merges provider-specific JSON into both streaming and
  non-streaming chat completions and emits Qwen/vLLM-style `enable_thinking` /
  `chat_template_kwargs.enable_thinking` only when the mode is explicitly not provider-default.
- **Lua mod report logging control.** `LuaModRuntime` now mutes persistent mod `report()` output by
  default and exposes per-mod report logging state so hosts can opt into diagnostics without timer
  mods flooding the console.
- **WorldEdit transform coverage.** Non-Full Lua WorldEdit now exposes safe spawn, destroy, parent,
  move, rotate, and set-transform commands, and Programmer guidance directs visible scene edits
  through `coreai_world_*` APIs instead of hard-coded Full-mode visual recipes or invented `game.*`
  APIs.
- **Lua mod runtime errors are observable.** `LuaModRuntime` now raises `ModHandlerErrored` when an
  active mod's hook or timer fails during `Tick`, allowing hosts to route asynchronous mod failures
  into repair or telemetry flows instead of only logging and incrementing `ErrorCount`.
- **TMP-safe strings.** Decorative Unicode glyphs in user-visible strings were replaced with ASCII where the default
  TMP/WebGL font cannot render them; prompt-context ellipses (`…`) used in conversation-summary budget math were
  deliberately kept as single characters so the `MaxSummaryChars` accounting and its EditMode coverage stay correct.
- **English-only docs.** Remaining Russian text in `Assets/CoreAI/Docs` was translated to English and the `_RU` doc
  mirrors were removed.

## [4.2.0] - 2026-06-13

- **Full-tier member visibility split.** `CoreAiFullUnityLuaRuntimeBindings` now exposes only **public** members by
  default; non-public access is an explicit opt-in (`allowNonPublicMembers` ctor flag). The reflection member cache is
  keyed by visibility so public-only and private-enabled bindings never collide.
- **Full Lua Mode guidance.** The built-in Programmer prompt and `execute_lua` metadata now document the
  diagnostic-first Full workflow: inspect with one-shot Lua, read `Success` / `Output` / `Error`, then use `manage_mods`
  for persistent hook/timer behavior. The guidance explicitly forbids invented Lua APIs such as `game.enemies`,
  `game.create`, and `GameObject.Find`.
- **Release sync.** `com.neoxider.coreai` is bumped to `4.2.0` to stay version-aligned with the Unity package's
  mod-driven Unit Forge / Full Access demos and the optional-module editor tool.

## [4.1.0] - 2026-06-12

- **Lua mod lifecycle metadata for host managers.** `LuaModRuntime.ModSourceUnloaded` now reports the unloaded source
  and capability tier, allowing host UIs to move a mod from active to saved/inactive state without losing source code.
- **Release sync.** `com.neoxider.coreai` is bumped to `4.1.0` so the portable core and Unity package stay
  version-aligned for the new wave auto-battler mod-management demo.

## [4.0.8] - 2026-06-12

- **Lua mod host persistence hooks.** `LuaModRuntime` now raises `ModSourceLoaded` after successful `LoadMod`/
  `ReloadMod` and `ModSourceUnloaded` after `UnloadMod`, including automatic unloads. The runtime still does not
  autoload arbitrary mod source by itself; hosts and demo scenes can now persist their selected mod set without coupling
  that policy into the generic Lua runtime.

## [4.0.7] - 2026-06-12

- **Release sync.** `com.neoxider.coreai` is bumped to `4.0.7` so portable CoreAI and `com.neoxider.coreaiunity` remain
  version-aligned. Unity-side LiveMechanics persistence and docs changes are listed in the Unity package changelog.

## [4.0.4] - 2026-06-12

- **Lua tool contract accuracy.** `execute_lua` metadata no longer advertises scene-specific helper globals such as
  `create_item()` as if they were always available. The tool now points Programmer agents at the real generic rule-slot
  APIs (`logic_list`, `logic_define`, `logic_reset`, `report`) and includes a working `loot_formula` example for
  live-mechanics edits.
- **MoonSharp callback guidance.** `manage_mods` metadata now shows valid Lua callback syntax for
  `hooks_on('event', function(...) ... end)` and `hooks_every(seconds, function() ... end)`, preventing invalid
  `hooks_on('event') function() ... end` mod code.

## [4.0.3] - 2026-06-12

- **Tool schema repair feedback.** `ToolExecutionPolicy` now validates required arguments from each tool's
  `ParametersSchema` before invoking the MEAI function binding. Malformed calls such as `manage_mods` with `{}` now
  return a normal failed tool result that names the missing `action` argument and includes the expected JSON schema, so
  the Programmer can retry with corrected arguments instead of receiving a low-level `AIFunctionFactory` exception.

## [4.0.2] - 2026-06-12

- **Tool-only chat failure fallback.** `AiOrchestrator` now preserves terminal `ExecutedToolCalls` from streaming
  completions and turns empty tool-only responses into an explicit tool status message. Failed `Programmer` tool turns
  now surface the real tool error, for example `manage_mods 'load' failed: attempt to index a function value`, instead
  of running structured validation and showing `Response is empty or whitespace`.
- **Tool trace diagnostics.** `LlmToolCallTrace` now carries a short `Detail` string for failed native, missing,
  unknown, duplicate, and timeout tool calls so UI fallbacks and logs can report the actual failure cause.

## [4.0.1] - 2026-06-12

- **Chat source history for tool roles.** `AiOrchestrator` now enables short-term chat history for requests with
  `SourceTag = "Chat"` even when the target role defaults to history-off (for example `Programmer`). The global role
  policy is not mutated and disk persistence stays off unless the role explicitly enables it, so non-chat Lua/repair
  tasks remain isolated while chat panels keep session instructions such as response language.

## [4.0.0] - 2026-06-12

Major release: Lua as a second game language (production-ready), capability tiers, Full opt-in mode, LLM mod tools, demo
scenes, and performance hardening.

### Breaking / API

- **`LuaCapabilities.All` no longer includes `Full`.** Full reflection access requires explicit `LuaCapabilities.Full`
  (host opt-in via `CoreAILifetimeScope.enableFullLuaAccess` or per-mod caps).
- **`ICapabilityScopedLuaBindings`** — binding providers can gate APIs by capability tier;
  `AggregatingGameLuaRuntimeBindings` implements it.
- **`GameLuaBindingsExtensibility.Register(bindings, requiredCapabilities)`** — extensions declare minimum capability
  flags.
- **`CoreAiPrefabRegistryAsset.OnValidate`** — invalidates internal prefab cache when edited (fixes stale MCP/asset
  patches).

### Lua runtime & security

- **`LuaLogicSlots`**, **`LuaModRuntime`** (atomic reload, consecutive error budget, capability-scoped game APIs).
- **`LuaModsLlmTool` (`manage_mods`)** — list/get_source/load/reload/unload; `LuaModRuntime.TryGetModSource`.
- **`GameLuaToolExecutor` + DI** — `execute_lua` / `manage_mods` registered for built-in **Programmer** role in
  `WorldCommandsInstaller`.
- **`CoreAiFullUnityLuaRuntimeBindings`** — Full-tier `unity_*` reflection APIs (allow-all; planned blacklist
  documented).
- Scene whitelist: **`luaAllowedScenes`** on `CoreAILifetimeScope` → `coreai_world_load_scene`.
- Sandbox: rate limits, output caps, capability fail-closed for restricted mods.
- `LuaApiRegistry` now exposes callbacks through MoonSharp `CallbackFunction` wrappers, so host validation failures
  surface to Lua as `ScriptRuntimeException` instead of leaking raw CLR exceptions.

### World commands

- **`ICoreAiCustomWorldCommandHandler`** + `CoreAiWorldCommandExecutor.RegisterCustomHandler` — extend world actions
  from game code.
- **`set_color`** uses **`MaterialPropertyBlock`** (fixes material instance leak).

### Demos (`Assets/CoreAI.Demos/`)

- LuaMods, WorldCommands, Skills, LiveMechanics (LLM + chat). FullAccess: controller + README at this release;
  `FullAccessDemo.unity` scene + PlayMode smoke completed in a later release (done).

### Performance

- `LuaModRuntime.Tick` — reusable mod list scratch buffer (no per-frame array alloc).
- See **`Docs/PERF_REVIEW_2026-06-12_RU.md`**.

### Diagnostics

- CoreAiUnity runtime: direct `Debug.*` replaced with **`IGameLogger` / `GameLoggerUnscopedFallback`** (`CoreAi.cs`,
  chat panels, `LuaCoroutineRunner.SetLogger`, etc.).

### Docs

- `LUA_GAME_API.md`, `LUA_BEST_PRACTICES_RU.md`, `MOONSHARP_NATIVE_APIS_RU.md`, `LUA_ACCESS_MODES.md`, demo READMEs,
  perf review.

## [v3.2.0] - 2026-06-11

### API design

- **`RoleId`** — strongly-typed agent role identifier (`readonly struct`, ordinal equality, `IsBuiltIn`, statics for all
  built-in roles like `RoleId.SmartChat`). Implicitly convertible to/from `string`, so it works with every existing API
  (`AgentBuilder`, `AiTaskRequest.RoleId`, `CoreAi.AskAsync`) without overloads. Inline `"SmartChat"` literals in the
  runtime replaced with `BuiltInAgentRoleIds.SmartChat`.
- **`AskWithCallback` replaces `Ask` as the fire-and-forget convenience.** The primary idiom is awaitable `AskAsync`;
  the callback overload is now explicitly named `AskWithCallback(message, onDone?, priority)`. The old `Ask(...)`
  remains as an `[Obsolete]` alias.

### Lua sandbox

- **Generation rate limit (runaway-loop guard).** New `LuaGenerationRateLimiter` (sliding window, default 20/60 s,
  injectable clock/limits, `maxPerWindow <= 0` disables) wired into `LuaAiEnvelopeProcessor`: both envelope executions
  and scheduled Programmer repair generations consume slots. A saturated window fails the envelope with a
  `Lua rate limit exceeded` message and skips repair scheduling, so a failing script cannot spin a generate→fail→repair
  loop against the LLM. Per-script instruction/time budgets (`InstructionLimitDebugger`) unchanged.

### Diagnostics

- **`TokenBudgetTextFormatter`** — pure (UnityEngine-free) text layer extracted from the Unity token-budget overlay:
  `FormatTokens` / `FormatCost` / `FormatLoad` (+ `nearLimit` flag) render the same diagnostic strings for any UI (IMGUI
  overlay, custom UGUI panels, logs). Covered by new EditMode tests.

## [v3.1.0] - 2026-06-10

### Reliability

- **Retry backoff now uses full jitter.** `LoggingLlmClientDecorator` retry delays are drawn uniformly from `[0, base]`
  where base is the previous exponential `min(2 * 2^attempt, 30)` seconds, so fleets of agents no longer retry in
  lockstep after a mass 429 (thundering-herd fix). Explicit `Retry-After` headers still take precedence. Delay
  computation is exposed as `ComputeBackoffBase` / `ComputeBackoffDelay` for testability.
- **Tool-name repair metric.** `ToolExecutionPolicy.ToolNameRepairCount` (process-wide, `Interlocked`) counts casing
  repairs performed by `TryRepairToolName`, making systemic prompt degradation observable; `ResetToolNameRepairCount()`
  for test/session resets.
- **Retry error-feedback reclaimed from history.** After a fully-failed tool-call batch is retried successfully,
  `SmartToolCallingChatClient` removes the obsolete error-feedback message pairs (assistant tool-call + tool result,
  removed as whole pairs so the history stays OpenAI-valid) instead of letting them consume tokens until the general
  trim. Partially-failed batches are kept, since their successful results may still inform the model.

### Lua sandbox

- **Two escape vectors closed.** `StripRiskyGlobals` now also removes `string.dump` (MoonSharp implements it —
  compiled-bytecode leak; nilling it in the shared string table also blocks `('x'):dump()`) and `collectgarbage`
  (heap/timing oracle stub).
- New escape-vector EditMode tests: `string.dump` (direct and via string metatable), `coroutine.close`,
  `collectgarbage`, `getmetatable('')`, `rawget`/`_G` bypass attempts.

### Agent memory

- **Off-main-thread async I/O.** `FileConversationSummaryStore` gains `LoadSummaryAsync` / `SaveSummaryAsync` /
  `ClearSummaryAsync` that run file I/O on the thread pool, serialized with the sync paths via a per-store
  `SemaphoreSlim`. Atomic tmp-file write semantics unchanged; `ConfigureAwait(false)` throughout; WebGL falls back to
  inline execution (no threads).

### Diagnostics

- New `TokenBudgetCalculator` (pure, testable) backing the Unity-side token-budget overlay: tokens/request, optional $
  /session from configurable per-1K prices, rolling-window request-load aggregation.

## [v3.0.0] - 2026-06-10

### Major — Lua/MoonSharp is now an optional module

- **`COREAI_NO_LUA` scripting define.** Defining `COREAI_NO_LUA` compiles the entire Lua sandbox out of both
  `CoreAI.Core` and `CoreAI.Source`, exactly mirroring the existing `COREAI_NO_LLM` opt-out convention. Core
  orchestration, LLM, chat, and agent memory build and run with no MoonSharp usage; with the define set you may also
  remove the `org.moonsharp.moonsharp` package.
- Whole-file guarded under `#if !COREAI_NO_LUA`: `SecureLuaEnvironment`, `LuaCoroutineHandle`, `LuaApiRegistry`,
  `LuaExecutionGuard`, `InstructionLimitDebugger`, `LuaAiEnvelopeProcessor` (Core) and `LuaCoroutineRunner` (Source).
- **Graceful no-op when disabled.** `CorePortableInstaller` and `WorldCommandsInstaller` skip Lua registrations under
  the define; `WorldCommandsInstaller` falls back to the Core-side `CoreDefaultLuaRuntimeBindings` /
  `NullLuaExecutionObserver` so the DI graph still resolves. `AiGameCommandRouter`'s `LuaAiEnvelopeProcessor` dependency
  is compiled out (no longer a hard constructor dependency) so command routing degrades to world-command execution only.
- Lua/MoonSharp EditMode and PlayMode tests are guarded so both build configurations compile. Verified: default build
  (Lua on) and `COREAI_NO_LUA` build both compile with zero errors.

### Reliability hardening (code audit follow-up)

- **`HttpClientOpenAiTransport` — socket-exhaustion fix.** Replaced per-request `new HttpClient` (disposed every call,
  sockets stuck in `TIME_WAIT`) with shared `Lazy<HttpClient>` instances over an `HttpClientHandler`. Per-request
  timeouts are now enforced via a linked `CancellationTokenSource` instead of mutating the shared client's `Timeout`;
  streaming no longer disposes the shared client. (`HttpClientHandler` is used rather than `SocketsHttpHandler` so the
  transport stays valid on Unity's .NET Standard 2.0 profile.)
- **Crash-safe atomic JSON writes.** `FileAgentMemoryStore` (4 write sites) and `FileConversationSummaryStore` now write
  to a `.tmp` file and `File.Replace`/`File.Move` into place, so a crash mid-write can no longer corrupt agent memory or
  conversation summaries.
- **`LuaCoroutineHandle.Kill()` — real termination.** Replaced the empty `try/catch` (which only set `_disposed`) with a
  forced yield via MoonSharp `Coroutine.AutoYieldCounter`, plus typed exception handling; `_disposed` guarantees the
  coroutine is no longer resumable.

### Fixes

- **`CoreAIFacade` portable-Core regression.** Removed a `[RuntimeInitializeOnLoadMethod(SubsystemRegistration)]`
  (`UnityEngine`) attribute that had been added to the UnityEngine-free `CoreAI.Core` assembly and broke its
  compilation. The Play Mode / domain-reload static reset of `CoreAIAgent` now lives in the Unity layer
  (`CoreAi.Invalidate()` calls `CoreAIAgent.Reset()`).
- **`AgentConfigExtensions.AskAsync` validation order.** Role-registration validation now runs *before* the
  orchestrator-null check, so an unregistered role reports the clear `role not registered` error regardless of whether
  the orchestrator is initialized yet (the 2.6.5 fail-fast test previously never compiled and so never caught this).
- Timeout now surfaces as `OperationCanceledException` without an inner `TimeoutException` (HTTP transport change
  above).

### Core policy registration safety (carried from 2.6.5 dev)

- `AgentBuilder.Build()` applies role configuration to `CoreAIAgent.Policy` when policy is already initialized;
  `BuildDetached()` for policy-free construction.
- `AgentConfigExtensions` fail-fast coverage for unregistered roles; `CoreAi.SetResolver` edit-mode coverage.

### Semver

- **Major bump to `3.0.0`** (lockstep with `com.neoxider.coreaiunity` `3.0.0`): Lua becoming an optional, compile-out
  module is a structural change to how the packages are consumed.

## [v2.6.5] - 2026-06-10

### Policy registration and orchestration safety

- Tightened `AgentBuilder` API so `Build()` now applies role config to `CoreAIAgent.Policy` by default; added
  `BuildDetached()` for detached construction without global side effects.
- Added `AgentMemoryPolicy.HasRole(string roleId)` for explicit role-registration checks.
- Added explicit role validation in `AgentConfigExtensions.AskAsync(...)` so unregistered roles fail fast with a clear
  `role not registered` error instead of implicit fallback behavior.

## [v2.6.4] - 2026-06-06

### Lockstep patch with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.6.4` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- No portable runtime behavior change; the backend-managed authorization, streaming tool-loop completion, and chat
  collapse idempotency fixes live in `com.neoxider.coreaiunity`.

## [v2.6.3] - 2026-06-01

### Chat options parity with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.6.3` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- Added portable chat options `EnableStopGeneration` and `ShowClearButton`. Unity consumes these through
  `CoreAiChatConfig` / `CoreAiChatPanel`; the portable package remains Unity-free.
- Defaults preserve existing behavior: stop generation is enabled and the clear button is shown unless a host explicitly
  disables them.

## [v2.6.2] - 2026-06-01

### Lockstep patch with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.6.2` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- Portable package metadata documents the WebGL streaming continuation fix; the runtime and verification changes for
  WebGL chat Stop/recovery live in `com.neoxider.coreaiunity`.

## [v2.6.0] - 2026-05-29

### WebGL streaming and Lua platform guard

- Bumped `com.neoxider.coreai` to `2.6.0` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching minor
  versions.
- `MeaiOpenAiChatClient` now treats OpenAI-style `data: [DONE]` SSE frames as terminal stream sentinels. WebGL native
  streaming can finish promptly without waiting for the browser connection to close.
- `SecureLuaEnvironment` now exposes an explicit platform support guard. WebGL player builds report Lua as unsupported
  before MoonSharp can initialize reflection-heavy loader paths that crash IL2CPP/WebGL.
- `LuaAiEnvelopeProcessor` now publishes a controlled Lua failure when the runtime is unavailable instead of
  constructing the sandbox on unsupported platforms.
- Updated Lua sandbox documentation to state that Lua is temporarily unavailable on WebGL and to describe the supported
  future restoration paths.

## [v2.5.4] - 2026-05-29

### Lockstep patch with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.5.4` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- No portable runtime behavior change; the WebGL SSE cancellation and Editor Play Mode main-thread marshaling hardening
  live in `com.neoxider.coreaiunity`.

## [v2.5.3] - 2026-05-27

### Lockstep patch with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.5.3` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- No portable runtime behavior change; the Unity fixes live in `com.neoxider.coreaiunity`.

## [v2.5.1] - 2026-05-25

### Lockstep patch with CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.5.1` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- Added portable `IAIFunctionLlmTool` / `IAIFunctionsLlmTool` contracts so Unity MEAI binding can discover tool
  functions without reflection duck typing.

## [v2.5.0] - 2026-05-24

### Version Parity With CoreAI Unity

- Bumped `com.neoxider.coreai` to `2.5.0` so portable CoreAI and `com.neoxider.coreaiunity` publish with matching
  versions.
- Updated the Unity package dependency contract to `com.neoxider.coreai` `2.5.0`.
- No additional portable runtime behavior change beyond the release-train alignment for the Unity ScriptableObject
  wrapper and options/snapshot work.

## [v2.4.0] - 2026-05-24

### Portable Options and Snapshot Contracts

- Added Unity-free runtime options/snapshots for Unity-authored configuration: `CoreAiChatOptions`,
  `CoreAISettingsOptions`, `OpenAiHttpOptions`, `GameLogSettingsOptions`, `AiPermissionsOptions`,
  `AgentPromptsDefinition`, and `SkillSetDefinition`.
- Moved Unity-free logging contracts (`GameLogFeature`, `GameLogLevel`, `IGameLogSettings`) into the portable CoreAI
  package.
- Preserved the rule that `Assets/CoreAI` has no `UnityEngine` dependency; Unity-specific authoring stays in
  `com.neoxider.coreaiunity`.

### Migration Notes

- Runtime/tests should prefer plain options/classes over mutating Unity `ScriptableObject` assets.
- Unity assets remain supported through wrapper methods in `com.neoxider.coreaiunity`.

## [v2.3.1] — 2026-05-08

### LLMUnity Text-Mode Tool Calling

Local GGUF models (Qwen3.5-4B via LLMUnity/llama.cpp) output tool calls as plain text instead of native
`FunctionCallContent`. This release ensures the full SkillSet pipeline works end-to-end on text-only backends.

#### `LlmToolCallTextExtractor`

- **Function-call syntax fallback** — `read_skill("Alchemy")`, `read_skill(Crafting)`,
  `call_skill_tool("tool", '{"args":"..."}')` are now parsed into `Match` objects. Matches only when the entire trimmed
  response looks like a function call (prose with parentheses is ignored).
- **`arguments_json` key** — `LooksLikeToolCallJson` and `TryExtract` now accept `"arguments_json"` as an alternative to
  `"arguments"` (Qwen3.5 emits this non-standard key).
- **String-value args re-parsing** — when `"arguments_json"` contains a serialized JSON string (e.g.
  `"{\"skill_name\":\"Alchemy\"}"`), the value is re-parsed into a proper JSON object before extraction.

#### `ToolExecutionPolicy`

- **JObject → string normalization** — `ExecuteSingleAsync` now normalizes `Newtonsoft.Json.Linq.JObject` and `JArray`
  values in `FunctionCallContent.Arguments` to JSON strings before calling `AIFunction.InvokeAsync`. This is the
  **single chokepoint** for all tool calls (native, text-extracted, function-call syntax), ensuring MEAI delegates with
  `string` parameters never receive raw Newtonsoft tokens.

#### `CallSkillToolLlmTool`

- **`InvokeDelegateWithJson`** — when a delegate parameter expects `System.String` but the JSON token is `JObject`/
  `JArray`, serialize to `Formatting.None` string instead of throwing `InvalidCastException`.

#### `SmartToolCallingChatClient` / `MeaiLlmClient`

- **`NormalizeJTokenValues`** helper — converts `JObject`/`JArray` values in argument dictionaries to JSON strings,
  applied in both streaming and non-streaming text extraction paths.
- **`IsValidToolCallJson`** (streaming) — now accepts `"arguments_json"` key.

## [v2.3.0] — 2026-05-08

### Dual-Backend with Auto-Fallback

- **`FallbackLlmClientDecorator`** — new decorator wrapping primary + secondary `ILlmClient`. When the primary backend
  fails (exception, `BackendUnavailable`, `RateLimited`, `Timeout`, `ProviderError`, `ContextLengthExceeded`), the
  request is automatically retried on the secondary. User cancellation (`OperationCanceledException`) is never retried.
- **Streaming fallback** — if the primary streaming enumerator throws on the first chunk, the decorator falls back to
  secondary streaming transparently.
- **`FallbackCount`** property — tracks how many times the secondary was invoked.

### Inspector: Fallback Backend

- **`CoreAISettingsAsset`** — new **🔄 Fallback Backend (secondary)** section:
    - `enableFallbackBackend` — master toggle.
    - `secondaryApiBaseUrl` — secondary HTTP endpoint.
    - `secondaryApiKey` — secondary API key.
    - `secondaryModelName` — secondary model identifier.
- **`HasValidFallbackBackend`** computed property — true when toggle is on AND URL + model are set.
- **`LlmPipelineInstaller`** — when `HasValidFallbackBackend` is true, the primary `ILlmClient` is wrapped in
  `FallbackLlmClientDecorator` with a secondary `OpenAiChatLlmClient` built from `SecondarySettingsAdapter`.

### Tests

- 5 new EditMode tests: `Fallback_PrimarySucceeds_SecondaryNotCalled`, `Fallback_PrimaryFails_SecondaryIsCalled`,
  `Fallback_PrimaryReturnsRetryableError_SecondaryIsCalled`, `Fallback_Cancellation_DoesNotFallback`,
  `Fallback_MultipleFails_CounterIncrements`.

## [v2.2.0] — 2026-05-08

### Tool Call History Truncation

- **`MaxToolCallHistoryMessages`** (default 20) — `SmartToolCallingChatClient` now trims the oldest tool call message
  pairs (Assistant + Tool result) from the MEAI message list during long tool-calling loops. Prevents unbounded context
  growth within a single request.
- When the count exceeds the limit, the oldest pairs are removed while preserving system and user messages.
- Setting exposed in `ICoreAISettings`, `CoreAISettings` static proxy, and `CoreAISettingsAsset` Inspector (🛡️
  Resilience & Safety). `0` = no limit.

### Rate Limiter Metrics

- **`RateLimiterMetrics`** struct — snapshot of rate limiter state: `MaxRequestsPerWindow`, `WindowSeconds`,
  `AcceptedInWindow`, `TotalRejected`.
- **`IInGameLlmChatService.GetRateLimiterMetrics()`** — exposes sliding-window rate limiter diagnostics for dashboard /
  UI display.
- `InGameLlmChatService` now tracks `TotalRejected` count.

### Tool-Level Retry (clarification)

- `maxConsecutiveErrors` already works globally across all tools in `ToolExecutionPolicy`. Per-tool granularity is
  unnecessary for the current architecture — the global counter resets on any successful execution, which handles
  mixed-tool scenarios correctly.

## [v2.1.0] — 2026-05-08

### Production Resilience — Runtime Safety Guardrails

Four runtime guardrails to prevent context overflow, infinite hang-loops, and runaway model generation.

#### New settings (`ICoreAISettings` / `CoreAISettings` / Inspector)

| Setting                     | Default        | Location                                                                                                                                                                                                 |
|-----------------------------|----------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **`MaxToolResultChars`**    | `8000`         | `ToolExecutionPolicy` — soft-truncates tool result strings before they re-enter the LLM context window.                                                                                                  |
| **`DefaultToolTimeoutMs`**  | `30000`        | `ToolExecutionPolicy` — wraps each tool invocation in a linked `CancellationTokenSource`; if the tool (e.g. HTTP call) hangs, the timeout fires and returns an error result instead of blocking forever. |
| **`MaxResponseChars`**      | `0` (disabled) | `SmartToolCallingChatClient` — when > 0, truncates final assistant text to prevent runaway generation.                                                                                                   |
| **`MaxToolCallRoundtrips`** | `10`           | `SmartToolCallingChatClient` — hard cap on tool-calling loop iterations; prevents infinite recursive tool calling.                                                                                       |

#### Design

- **Centralized enforcement.** Timeout + truncation live in `ToolExecutionPolicy` (covers native + text-extracted
  calls); roundtrip + response limits live in `SmartToolCallingChatClient`.
- **Zero breaking changes.** All features are additive with safe defaults; existing agents behave identically unless
  settings are overridden.
- **Inspector integration.** All four settings exposed in **CoreAISettingsAsset** under **🛡️ Resilience & Safety**
  foldout with tooltips and min-value constraints.

#### Tests

- **`ResilienceFeaturesEditModeTests`** — 8 tests validating truncation, timeout, and roundtrip limits independently of
  LLM backends.

#### Documentation

- **`README.md`**, **`README_RU.md`**, **`CoreAiUnity/README.md`** — resilience bullet points.
- **`AGENT_BUILDER.md`** — Resilience & Safety section with usage examples.

## [v2.0.0] — 2026-05-08

### Major — Skill-Based Tool Orchestration

Introduces **`SkillSet`** — named groups of tools with dedicated prompt instructions, inspired by the **Microsoft
Semantic Kernel `KernelPlugin`** pattern. Skills reduce context bloat by injecting only the active skill's instructions
into the system prompt at request time.

#### New public API

- **`SkillSet`** (`CoreAI.Ai`) — immutable container: `Name`, `Instructions` (prompt text), `Tools`
  (`IReadOnlyList<ILlmTool>`), `ToolNames` (cached `string[]` for `AllowedToolNames`).
    - Constructor: `new SkillSet(name, instructions, params ILlmTool[] tools)`.
    - `FromFile(name, filePath, tools)` — load instructions from a `.txt` / `.md` file on disk.
    - `FromTextContent(name, text, tools)` — load instructions from pre-loaded text (e.g. Unity `TextAsset.text`).
    - `MergeToolNames(params SkillSet[])` — combine multiple skills into one allowlist.
    - `BuildActiveInstructions(params SkillSet[])` — compose `## Skill: {Name}` prompt sections from active skills.
- **`AgentBuilder.WithSkill(SkillSet)`** / **`WithSkills(params SkillSet[])`** — register skill tools and instructions
  in the fluent builder. Tools are added to the agent's tool list; skills are stored on `AgentConfig.Skills`.
- **`AgentConfig.Skills`** (`IReadOnlyList<SkillSet>`) — skills registered via `WithSkill`. Null when no skills.
- **Skill runtime context provider** (internal at the time) — previously injected only the matching skills' instructions
  into the system prompt. Current builds keep the lightweight skill catalog in the stable system prefix and load full
  instructions through `read_skill`.

#### Design

- **Zero orchestrator changes.** Uses existing `AllowedToolNames` + `FilterToolsForRequest()` for tool filtering and
  existing `IAgentRuntimeContextProvider` + `AiPromptComposer.AppendRuntimeContext()` for instruction injection.
- **Zero new dependencies.** Pattern inspired by Semantic Kernel's `KernelPlugin`, implemented purely on CoreAI's
  existing abstractions.
- **Backwards compatible.** Agents without skills behave identically to v1.x.

#### Usage example

```csharp
var quizSkill = new SkillSet("Quiz",
    instructions: "When quiz is active, generate questions using spawn_quiz. " +
                  "Wait for the answer, then verify with check_answer.",
    new DelegateLlmTool("spawn_quiz", "Create quiz", (string q) => ...),
    new DelegateLlmTool("check_answer", "Check answer", (int idx) => ...)
);

var lessonSkill = new SkillSet("Lesson",
    instructions: "Explain concepts step by step. Use advance_lesson to proceed.",
    new DelegateLlmTool("advance_lesson", "Move to next topic", () => ...)
);

var teacher = new AgentBuilder("Teacher")
    .WithSystemPrompt("You are a teacher.")
    .WithSkill(quizSkill)
    .WithSkill(lessonSkill)
    .WithMemory()
    .Build();

teacher.ApplyToPolicy(policy);

// Activate only quiz tools + instructions for this turn:
await orch.RunTaskAsync(new AiTaskRequest {
    RoleId = "Teacher",
    AllowedToolNames = quizSkill.ToolNames
});
```

#### Tests

- **`SkillSetEditModeTests`** — tests covering: SkillSet construction, instruction injection, per-request filtering,
  MergeToolNames, and AgentBuilder.WithSkill integration.

### Semver

- **`2.0.0`** with **`com.neoxider.coreaiunity` `2.0.0`**. Major bump — new public API surface (`SkillSet`,
  `AgentConfig.Skills`, `AgentBuilder.WithSkill/WithSkills`).

## [v1.7.5] — 2026-05-05

### Lockstep with coreaiunity 1.7.5 (Unity-only)

- **Semver:** **`1.7.5`** with **`com.neoxider.coreaiunity` `1.7.5`**. No portable **`CoreAI.Core`** API changes — Unity
  release adds optional chat tool-call UI and renames **`CoreAISettingsAsset`** temperature override field to
  **`enableTemperatureOverriding`** (see Unity changelog).

## [v1.7.4] — 2026-05-05

### Lockstep with coreaiunity 1.7.4 (Unity-only)

- **Semver:** **`1.7.4`** with **`com.neoxider.coreaiunity` `1.7.4`**. No portable **`CoreAI.Core`** API changes — Unity
  release documents LLMUnity runtime host defaults (see Unity changelog).

## [v1.7.3] — 2026-05-05

### Streaming request option (lockstep with coreaiunity 1.7.3)

- **`LlmCompletionRequest.BufferFullStreamingIterationWhenToolsDeclared`** — optional **`bool?`**. When **`Tools`** is
  non-empty: **`true`** buffers the full assistant iteration before emitting any **`LlmStreamChunk.Text`**; **`null`**/
  **`false`** (default) keeps the **hybrid JSON hold** (stream only the prefix that cannot be part of incomplete
  text-shaped tool JSON, then hold until balanced **`{...}`** closes). Intended as an escape hatch for exotic delta
  fragmentation; Unity **`MeaiLlmClient`** implements both modes.
- **Semver:** **`1.7.3`** with **`com.neoxider.coreaiunity` `1.7.3`**.

## [v1.7.2] — 2026-05-05

### Lockstep with coreaiunity 1.7.2 (WebGL)

- **Semver:** **`1.7.2`** with **`com.neoxider.coreaiunity` `1.7.2`**. No portable **`CoreAI.Core`** API changes — Unity
  **`CoreAiPersistFs.jslib`** now runs **`FS.syncfs`** single-flight (queues coalesced follow-up) so concurrent
  **`CoreAi_PersistFsSync`** calls from **`FileAgentMemoryStore`** no longer trigger Emscripten’s *“2 FS.syncfs
  operations in flight”* warning or related WebGL stalls.

## [v1.7.1] — 2026-05-05

### Lockstep & tests

- **Semver:** **`1.7.1`** with **`com.neoxider.coreaiunity` `1.7.1`**. No portable API changes — Unity EditMode adds
  **`FailedCompletion_BackendUnavailable_RetriesAndSucceeds`** for **`LoggingLlmClientDecorator`** (result-based
  **`BackendUnavailable`** retry, same as **`RateLimited`** in v1.7.0).

## [v1.7.0] — 2026-05-05

### Streaming — `LlmStreamChunk` marker for buffered Meai iterations

- **`LlmStreamChunk`** — **`BufferedStreamingNoToolBinding`** plus optional **`BufferedStreamingUseToolProgressHint`**.
  **`MeaiLlmClient.CompleteStreamingAsync`** yields marker chunks for unbound iterations, hybrid JSON hold, native tool
  deltas, and text-shaped tool execute (host chat: short **`StreamingToolProgressHint`** vs animated dots — see
  **`com.neoxider.coreaiunity` ≥ 1.7.0**).
- **Sampling temperature:** **`ICoreAISettings.OverrideTemperature`** (default **off**). When off,
  **`MeaiOpenAiChatClient`** omits the JSON **`temperature`** field and **`MeaiLlmClient`** does not set MEAI
  **`ChatOptions.Temperature`** (HTTP + LLMUnity use backend defaults). When on, **`AiOrchestrator`** sets
  **`LlmCompletionRequest.SendTemperature`** and sends **`ICoreAISettings.Temperature`**.
  **`LlmCompletionRequest.SendTemperature`** is also set for LLM-assisted compaction. **`ConfigureHttpApi`** enables the
  override flag so programmatic HTTP setup still sends temperature.
- **HTTP retries:** **`LoggingLlmClientDecorator`** now retries **`LlmCompletionResult`** with **`RateLimited`** /
  **`BackendUnavailable`** (same backoff as for **`LlmClientException`**). Previously only thrown exceptions retried;
  **`MeaiLlmClient`** converts HTTP errors to failed results, so 429 produced no **`LLM ↺`** lines and no second
  attempt. Default **`ICoreAISettings.MaxLlmRequestRetries`** / asset field is **1** retry (minimum clamp **1**).

## [v1.6.19] — 2026-05-05

### Lockstep with coreaiunity 1.6.19 (Unity-only)

- **Semver:** **`1.6.19`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity **`CoreAILifetimeScope`** registers **`FileAgentMemoryStore`** on WebGL player so chat history and
  agent memory JSON persist (with existing **`CoreAi_PersistFsSync`** after writes).

## [v1.6.18] — 2026-05-04

### Lockstep with coreaiunity 1.6.18 (Unity-only)

- **Semver:** **`1.6.18`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity **`FetchSseOpenAiTransport`** uses synchronous **`TaskCompletionSource`** continuations + true async
  **`ReadAsync`** so WebGL single-threaded awaits no longer park forever on a non-existent thread pool, and
  **`Stream.Read`** no longer blocks the JS event loop while waiting for fetch chunks.

## [v1.6.17] — 2026-05-04

### Lockstep with coreaiunity 1.6.17 (Unity-only)

- **Semver:** **`1.6.17`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity **`FetchSseOpenAiTransport`** + **`CoreAiSseFetch.jslib`** now await the real **`fetch`** response
  status before returning, so **`MeaiOpenAiChatClient`** sees the actual HTTP code instead of the default **`HTTP 0`**
  that was masking CORS / network errors as transport failures.

## [v1.6.16] — 2026-05-04

### Lockstep with coreaiunity 1.6.16 (Unity-only)

- **Semver:** **`1.6.16`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity WebGL **`fetch`** default **`credentials: 'omit'`** for SSE (OpenRouter + CORS `*`).

## [v1.6.15] — 2026-05-04

### Lockstep with coreaiunity 1.6.15 (Unity-only)

- **Semver:** **`1.6.15`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity **`CoreAISettingsAssetEditor`** moves WebGL streaming toggles under **Advanced**.

## [v1.6.8] — 2026-05-03

### Orchestration — scope cancel and `Task.IsCanceled`

- **`QueuedAiOrchestrator`** — handle **`TaskCanceledException`** explicitly (before **`OperationCanceledException`**)
  in **`RunOneAsync`** and **`RunOneStreamingAsync`**. When the inner **`RunTaskAsync` / `RunStreamingAsync`** await
  completes with **`TaskCanceledException`** (e.g. **`TaskCompletionSource.TrySetCanceled()`** on a gate task), the
  queued task must complete as **canceled**, not **faulted**; **`CancelTasks`** on an active scoped task then reports
  **`Task.IsCanceled == true`** as expected by **`QueuedAiOrchestratorEditModeTests`**.

### Semver

- Lockstep **`1.6.8`** with **`com.neoxider.coreaiunity`**.

## [v1.6.7] — 2026-05-03

### Lockstep with coreaiunity 1.6.7 (Unity-only)

- **Semver:** **`1.6.7`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity **`MeaiLlmClient`** incremental streaming + tests.

## [v1.6.6] — 2026-05-03

### Lockstep with coreaiunity 1.6.6 (Unity-only)

- **Semver:** **`1.6.6`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity chat streaming UI thread hop + clear button UXML.

## [v1.6.5] — 2026-05-03

### Lockstep with coreaiunity 1.6.5 (Unity-only)

- **Semver:** **`1.6.5`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity chat WebGL streaming gate alignment (**`CoreAiChatService`** / **`CoreAiChatPanel`**).

## [v1.6.4] — 2026-05-03

### WebGL browser — OpenAI-compatible HTTP headers vs public API CORS

- **`MeaiOpenAiChatClient.BuildTransportHeaders`** — when **`UNITY_WEBGL && !UNITY_EDITOR`**, omit **`X-Request-Id`**,
  **`Idempotency-Key`**, **`X-Coreai-Role`**, **`X-Tenant-Id`**, **`X-User-Id`**, and **`X-Session-Id`** (and skip the
  same names from **`IRequestHeaderProvider.GetHeaders()`**), so **`fetch`** preflight to gateways with a narrow
  **`Access-Control-Allow-Headers`** list (e.g. **openrouter.ai**) is not rejected before the POST runs. Trace and
  idempotency remain visible in **`LoggingLlmClientDecorator`** / **`RoutingLlmClient`** logs on the client; use a
  **same-origin proxy** or a backend that whitelists these headers when you need them on the wire in WebGL.

### Semver

- Lockstep **`1.6.4`** with **`com.neoxider.coreaiunity`**.

## [v1.6.3] — 2026-05-03

### Lockstep with coreaiunity 1.6.3 (Unity-only)

- **Semver:** **`1.6.3`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime behaviour
  changes — Unity host **`CoreAILifetimeScope`** registers **`FileAgentMemoryStore` in Editor even when the active build
  target is WebGL** (`#if !UNITY_WEBGL || UNITY_EDITOR`).

## [v1.6.2] — 2026-05-03

### Lockstep with coreaiunity 1.6.2

- **Semver:** lockstep **`1.6.2`** with **`com.neoxider.coreaiunity`**. No portable **`CoreAI.Core`** API or runtime
  behaviour changes in this drop (Unity: marshaler mirror + CraftingMemory / chat persistence tests +
  **`MaxRolledSummaryTokens`** deterministic compaction EditMode coverage — see Unity changelog).

## [v1.6.1] — 2026-05-03

### Chat history summarization controls (host settings)

- **`ICoreAISettings`** — **`EnableConversationHistorySummarization`** (default true),
  **`ConversationHistoryRecentTokenBudgetOverride`**, **`ConversationRolledSummaryMaxTokens`** (default interface
  implementations preserve legacy stubs).
- **`AiOrchestrator`** — applies the above when building **`ConversationContextBuildArgs`**;
  **`UnlimitedHistoryTokenBudget`** when summarization is disabled.
- **`ConversationContextBuildArgs.MaxRolledSummaryTokens`** — forwarded from settings;
  **`ConversationRolledSummaryLimiter`** truncates rolled summary text by **`ITokenEstimator`**.
- **`DeterministicConversationContextManager`** / **`LlmAssistedConversationContextManager`** — apply the rolled-summary
  cap before **`SaveSummary`** and when returning a stored-only snapshot.

### Semver

- Lockstep **`1.6.1`** with **`com.neoxider.coreaiunity`** (Unity: **`CoreAISettingsAsset`** fields + custom inspector
  foldout **Chat history summarization**; docs **`COREAI_SETTINGS.md`**).

## [v1.6.0] — 2026-05-03

### Minor release — server-managed protocol, ambient LLM context, WebGL SSE bridge

- **`LlmCompletionRequest.IdempotencyKey`** — optional; when empty, **`MeaiLlmClient`** assigns one key per request
  **instance** so decorator retries (e.g. **`RefreshOnUnauthorizedDecorator`**) reuse the same HTTP
  **`Idempotency-Key`**.
- **`IOpenAiHttpSettings`** — **`IRequestHeaderProvider? HeaderProvider`** for optional extra headers (defaults
  **`null`** on adapters until needed).
- **`LlmRequestContext`** — portable `AsyncLocal` ambient frame carrying `AgentRoleId`/`TraceId`/`IdempotencyKey`.
  **`MeaiLlmClient`** populates it on every `CompleteAsync`/`CompleteStreamingAsync` from `LlmCompletionRequest`; HTTP
  transports read it during header assembly without having to plumb the request through MEAI's `IChatClient` seam. Use
  `LlmRequestContext.Begin(...)` / `Scope` for nested manual frames.
- **`LlmAuthContextRegistry`** — portable static for `ILlmAuthContextProvider`. **`MeaiOpenAiChatClient`** emits
  **`X-Tenant-Id`** / **`X-User-Id`** / **`X-Session-Id`** from the registered provider on server-managed requests.
- **`MeaiOpenAiChatClient.BuildTransportHeaders`** — emits `Idempotency-Key` / `X-Request-Id` / `X-Coreai-Role` from
  `LlmRequestContext.Current`, then auth headers from `LlmAuthContextRegistry`, then any extra headers from
  **`IOpenAiHttpSettings.HeaderProvider`**. Earlier sources win; **`HeaderProvider`** idempotency/request-id only fill
  missing slots.
- **Documentation** — **`LLM_ROUTING.md`** entitlement contracts; **`SERVER_MANAGED_PROTOCOL.md`** wire contract and
  CORS/SSE checklist.

### Semver

- Lockstep **`1.6.0`** with **`com.neoxider.coreaiunity`** (Unity: WebGL fetch SSE, **`RefreshOnUnauthorizedDecorator`**
  hardening, **`LlmClientRegistry`** wrapping, validators — see Unity changelog).

## [v1.5.29] — 2026-05-03

### Lockstep with coreaiunity 1.5.29

- **Semver:** lockstep **`1.5.29`** with **`com.neoxider.coreaiunity`** (no Core-only API change in this drop).

## [v1.5.28] — 2026-05-02

### Remove legacy `PlayerChat` built-in role id

- **`BuiltInAgentRoleIds.PlayerChat`** removed — use **`PlainChat`** (simple chat, no MemoryTool by default) or
  **`SmartChat`** (chat + MemoryTool + persisted history).
- **`BuiltInAgentSystemPromptTexts.PlayerChat`** removed; prompts live under **`PlainChat`** / **`SmartChat`** only.
- **`CompositeRoleStructuredResponsePolicy`** routes **`PlainChat`** and **`SmartChat`** through
  **`PlayerChatResponsePolicy`** (free-form text).
- **`InGameLlmChatService`** uses **`SmartChat`** for system prompt + **`AgentRoleId`**.
- Demo / defaults: **`CoreAiChatConfig`** default **`RoleId`** is **`SmartChat`** (Unity package).
- **Semver:** lockstep **`1.5.28`** with **`com.neoxider.coreaiunity`**.

## [v1.5.27] — 2026-05-02

### Built-in chat role split: PlainChat + SmartChat

- **`BuiltInAgentRoleIds`** — added **`PlainChat`** and **`SmartChat`** built-in role IDs.
- **`BuiltInDefaultAgentSystemPromptProvider`** + **`BuiltInAgentSystemPromptTexts`** — new default system prompts for
  both chat roles.
- **`AgentMemoryPolicy`** defaults:
    - **`PlainChat`**: persisted chat history ON, `MemoryTool` OFF.
    - **`SmartChat`**: persisted chat history ON, `MemoryTool` ON (`append`).
- **`LlmConversationalRolePolicy`** treats both **`PlainChat`** and **`SmartChat`** as conversational user-facing roles.
- **Semver:** lockstep **`1.5.27`** with **`com.neoxider.coreaiunity`**.

## [v1.5.26] — 2026-05-01

### HTTP SSE (`HttpClient`) — keep client until body is read

- **`HttpClientOpenAiTransport.OpenSseResponseStreamAsync`** no longer wraps **`HttpClient`** in **`using`** for the
  streaming path. Returning from the method disposed **`HttpClient`** immediately, which **canceled** the open SSE
  request (`The request was aborted: The request was canceled.`, `chunks=0`). **`OpenAiHttpSseOpenResult`** now owns
  **`HttpClient`** and disposes it **after** the content stream and **`HttpResponseMessage`**.
- **Semver:** lockstep **`1.5.26`** with **`com.neoxider.coreaiunity`**.

## [v1.5.25] — 2026-05-01

### WebGL-safe HTTP LLM — pluggable transport

- **`IOpenAiHttpTransport`**, **`OpenAiHttpPostRequest`**, **`OpenAiHttpPostResult`**, **`OpenAiHttpSseOpenResult`** —
  portable HTTP surface for **`/chat/completions`** without **`UnityEngine`** in the contract.
- **`HttpClientOpenAiTransport`** — default **`System.Net.Http`** implementation (SSE + non-stream); honors
  **`MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory`** in the Editor.
- **`MeaiOpenAiChatClient`** — requires **`IOpenAiHttpTransport`**; convenience ctor **`(settings, log)`** when
  **`!UNITY_WEBGL || UNITY_EDITOR`**. When **`SupportsSseStreaming`** is false, **`GetStreamingResponseAsync`** uses
  full JSON completion and **simulated** **`ChatResponseUpdate`** yields.
- **Semver:** lockstep **`1.5.25`** with **`com.neoxider.coreaiunity`** (Unity: **`UnityWebRequestOpenAiTransport`**,
  WebGL scene guard, docs, tests).

## [v1.5.24] — 2026-05-01

### OpenAI-compatible HTTP streaming (SSE) — local server compatibility

- **`MeaiOpenAiChatClient`** — SSE lines accept **`data:`** with or without a space after the colon (LM Studio /
  llama.cpp variants). **`ExtractDeltaUpdate`** falls back to **`choices[0].message`** and **`choices[0].text`** when
  **`delta.content`** is empty so streamed replies are not dropped.
- **Diagnostics** — log **HTTP status** and **Content-Type** immediately after response headers; **Warn** when the
  stream ends with **zero** parsed deltas (empty or non–OpenAI-shaped chunks).
- **Edit Mode** — extra **`MeaiOpenAiChatClientSseEditModeTests`** cases for `data:` variants and message-only chunks.
- **Semver:** lockstep **`1.5.24`** with **`com.neoxider.coreaiunity`** (Unity package: fullscreen chat option in
  **`CoreAiChatConfig`**).

## [v1.5.23] — 2026-05-01

### OpenAI-compatible MEAI HTTP — portable `HttpClient`

- **`MeaiOpenAiChatClient`** — moved to **`CoreAI.Infrastructure.Llm`** in portable **`CoreAI.Core`**:
  **`System.Net.Http.HttpClient`** for non-streaming and SSE (no **UnityEngine** / **UnityWebRequest**). **`await`**
  without **`ConfigureAwait(false)`** so synchronization context is preserved when the host sets one (e.g. Unity / WebGL
  main thread).
- **`IOpenAiHttpSettings`**, **`OpenAiHttpConstants`** — live next to the client in portable Core (Unity layer
  re-exports or implements the same settings surface).
- **`UNITY_EDITOR`:** **`MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory`** — optional **`HttpClient`** factory
  for EditMode tests with **`HttpMessageHandler`** mocks (**must be cleared after tests**).
- **Semver:** lockstep **`1.5.23`** with **`com.neoxider.coreaiunity`** (Unity package adds
  **`MeaiOpenAiChatClientHttpEditModeTests`**).

## [v1.5.22] — 2026-05-01

### Lockstep packaging (`com.neoxider.coreaiunity`)

- **Semver:** lockstep **`1.5.22`** with **`com.neoxider.coreaiunity`**. No portable **CoreAI.Core** API or behavior
  change; **v1.5.22** composition fix (**`RegisterCorePortable` / `IAgentMemoryStore`**) ships in the Unity package
  only.

## [v1.5.21] — 2026-05-01

### Portable Core — JSON + API hygiene

- **`FileConversationSummaryStore`** — serializes with **Newtonsoft.Json** only; **`System.Text.Json`** removed from
  **`CoreAI.Core`** asmdef precompiled references.
- **`LlmStructuredPayloadSanitizer`** — JSON/markdown fence helpers moved out of **`ProgrammerLuaResponseParser`**
  (renamed from duplicate **`LlmResponseSanitizer`** type in **`CoreAI.Ai`**);
  **`CoreAI.Infrastructure.Llm.LlmResponseSanitizer`** remains for system-prompt echo stripping.
- **`Log.Instance`** backing field is **`volatile`** for safer multi-threaded reads after composition.
- **`AgentConfigExtensions.Ask`** — fire-and-forget uses **`Task`** (`RunAskFireAndForgetAsync`) instead of
  **`async void`**.
- **Semver:** lockstep **`1.5.21`** with **`com.neoxider.coreaiunity`** (Unity changelog lists WebGL/chat/composition
  changes).

## [v1.5.20] — 2026-05-01

### Lockstep packaging (WebGL host composition)

- **Semver:** lockstep **`1.5.20`** with **`com.neoxider.coreaiunity`**. No portable **CoreAI.Core** API or
  **`FileConversationSummaryStore`** implementation change; **`CoreAILifetimeScope`** WebGL registration lives in the
  Unity package (**`InMemoryConversationSummaryStore`** instead of file-backed summaries).

## [v1.5.19] — 2026-05-01

### Agent memory — LLM compaction contract (documentation)

- **`LlmAssistedConversationContextManager`** — XML `<remarks>` state that the orchestrator’s **main** system prompt
  (role instructions, universal prefix, memory, tool contract) is **never** included in the auxiliary compaction
  `LlmCompletionRequest`; only transcript-related text goes into **`UserPayload`**, **`ChatHistory`** stays **null**,
  and **`LlmContextCompactionOptions.SystemPrompt`** supplies the summarizer instructions.
- **`LlmContextCompactionOptions.SystemPrompt`** — property docs clarify it is **compaction-only**, not the primary role
  system string.
- **Semver:** lockstep **`1.5.19`** with **`com.neoxider.coreaiunity`** (Unity package ships Edit/Play tests and
  settings docs for the same contract).

## [v1.5.18] — 2026-04-30

### Offline / stub UX and chat failures (portable Core)

- **`LlmConversationalRolePolicy`** — classifies roles that should get **short user-facing** replies in **stub/offline**
  flows (e.g. **`PlainChat`**, **`SmartChat`**, **`AINpc`**, ids containing **`teacher` / mentor / tutor
  `**, names ending with **`chat`**, excluding **`Merchant`**).
- **`StubLlmClient`** — conversational roles return **`[stub] Offline — LLM unavailable (stub).`** instead of echoing
  **`UserPayload`** or emitting JSON **`ApplyWaveModifier`** for custom ids like **`Teacher`**.
- **`AiOrchestrator.RunTaskAsync`** — when **`AiTaskRequest.SourceTag`** is **`Chat`**, LLM failure / empty result /
  authority denied returns a **short printable message** (error text or default) instead of **`null`**, so
  **`CoreAiChatService`** can show text in the bubble. Non-chat callers still get **`null`** on failure.
- **Semver:** lockstep **`1.5.18`** with **`com.neoxider.coreaiunity`**.

## [v1.5.17] — 2026-04-30

### Lockstep packaging (Unity — `UnityMainThreadLlmAsyncMarshaler`)

- **Semver:** lockstep **`1.5.17`** with **`com.neoxider.coreaiunity`** — no portable **CoreAI.Core** API change.
- **`UnityMainThreadLlmAsyncMarshaler`:** **`Application.isPlaying`** is **never** read from non–script-main threads
  (`ManagedThreadId` vs **`onBeforeRender`** mirror). Avoids **`get_isPlaying` / AggregateException** on MEAI **`Task`
  /thread-pool paths**
  (`UnityMainThreadLlmAsyncMarshalerEditModeTests.InvokeAsync_WhenNotPlaying_CompletesUnderMainThreadWait_FromThreadPool`).

## [v1.5.16] — 2026-04-30

### Lockstep packaging (Unity — `UnityMainThreadLlmAsyncMarshaler`)

- **Semver:** lockstep **`1.5.16`** with **`com.neoxider.coreaiunity`** — no portable **CoreAI.Core** API change.
- **`UnityMainThreadLlmAsyncMarshaler`** (Unity package): **`Application.isPlaying`** is not reliably readable from MEAI
  continuation **threads** (**main thread / `UnityException`**). Use a **`Application.onBeforeRender`** **mirror**:
  **edit-time / unknown** ⇒ same **inline** path as **`!playing`** (**`ToolCallExtractionParityEditModeTests`**);
  **mirror says Editor Play Mode** ⇒ **`UniTask.SwitchToMainThread`** (keeps
  **`UnityMainThreadLlmAsyncMarshalerPlayModeTests`** valid in the Editor).

## [v1.5.15] — 2026-04-30

### LLM — `SmartToolCallingChatClient` native tool calls vs MEAI **10.x** `ChatMessage.Contents`

- **`FlattenAssistantContents`** — walks assistant turns using non-generic **`IList`** contents (MEAI
  **`ChatMessage.Contents`**), instead of LINQ **`SelectMany(... ?? Enumerable.Empty<AIContent>())`**, which could yield
  **no** **`FunctionCallContent`** items → false “text-only” exits and **premature consecutive-error stops** (`EditMode`
  **`SmartToolCallingChatClientEditModeTests`** regressions).
- **`ConcatenateAssistantTextContents`** — enumerates **`Contents`** via **`object`** for the same **IList** contract.
- **Semver:** lockstep **`1.5.15`** with **`com.neoxider.coreaiunity`**.

## [v1.5.14] — 2026-04-30

### Lockstep + API clarity (behavior in Unity package)

- **Semver:** lockstep **`1.5.14`** with **`com.neoxider.coreaiunity`** — no new portable **CoreAI.Core** symbols;
  **Edit Mode** `UnityMainThreadLlmAsyncMarshaler` bypass (**`UNITY_EDITOR`**, **`!Application.isPlaying`**) and
  regression tests live in the Unity package.
- **Docs / XML:** **`CoreAi`** static entrypoint comments — **non-streaming** chat is async via **`await`** only;
  discourage **`.Result` / `.Wait()`** on Unity’s managed **main thread**.

## [v1.5.13] — 2026-04-30

### Verification & docs (lockstep packaging)

- **Edit Mode:** **`LlmAsyncMarshalerEditModeTests`**,
  **`ToolExecutionPolicyEditModeTests.ExecuteSingle_UsesToolInvocationMarshaler_WhenProvided`**,
  **`CoreAISettingsToolMarshalerEditModeTests`**.
- **Docs (Unity monorepo):** **`ARCHITECTURE.md`**, **`COREAI_SETTINGS.md`**, **`DEVELOPER_GUIDE.md`**,
  **`Assets/CoreAiUnity/Tests/PlayMode/README.md`** — document **`ToolInvocationMarshaler`** + HTTP main-thread
  semantics.
- **Semver:** lockstep **`1.5.13`** with **`com.neoxider.coreaiunity`** (no portable API change).

## [v1.5.12] — 2026-04-30

### LLM / tools — Unity thread safety (portable hook)

- **`ILlmAsyncMarshaler`** + **`PassThroughLlmAsyncMarshaler`** — host can marshal MEAI **`AIFunction.InvokeAsync`**
  before Unity-only tool bodies run.
- **`ICoreAISettings.ToolInvocationMarshaler`** (default: pass-through) — **`ToolExecutionPolicy`** wraps each native
  tool call.
- **Semver:** lockstep **`1.5.12`** with **`com.neoxider.coreaiunity`**.

## [v1.5.11] — 2026-05-01

### Meta

- **Semver:** lockstep **`1.5.11`** with **`com.neoxider.coreaiunity`** — no portable **CoreAI.Core** API change in this
  tag; sibling Unity package reorganizes Play Mode tests into **`FastNoLlm`**, **`LlmVerification`**, and
  **`Scenarios`** assemblies (`Assets/CoreAiUnity/Tests/PlayMode/`).

## [v1.5.10] — 2026-05-01

### Version alignment

- **`com.neoxider.coreai` 1.5.10** is released in lockstep with **`com.neoxider.coreaiunity` 1.5.10** so UPM projects
  can pin the same version on both packages.
- **Portable Core** (`Assets/CoreAI`): no additional API or behavior changes in this tag beyond the version bump;
  Unity-side fixes and tooling live in the Unity package changelog.

#### Package **`1.5.10`**.

## [v1.5.9] — 2026-04-30

### Release alignment

- **`com.neoxider.coreai`** and **`com.neoxider.coreaiunity`** use the **same semver (1.5.9)** in this monorepo drop so
  UPM consumers can pin one version mentally.

### WebGL / IL2CPP — LLM + orchestration continuation hygiene

Single-threaded Unity player loop: avoid unnecessary **SyncContext-captured** continuations in the hot path.

- **`SmartToolCallingChatClient.GetResponseAsync`** — remove per-iteration **`Task.Yield()`**; add
  **`ConfigureAwait(false)`** on **`_innerClient.GetResponseAsync`** and **`policy.ExecuteBatchAsync`**.
- **`AiOrchestrator.RunTaskAsync`** — **`ConfigureAwait(false)`** on primary **`_llm.CompleteAsync`** (structured retry
  already had it).
- **`QueuedAiOrchestrator.RunOneAsync`** — **`ConfigureAwait(false)`** on **`_inner.RunTaskAsync`**.
- **`LuaTool.ExecuteAsync`**, **`ScriptedLlmClient` streaming** — **`ConfigureAwait(false)`** / **`Task.Delay(0)`**
  instead of bare **`Task.Yield()`**.
- **`GameConfigTool`**, **`InventoryTool`** — **`ConfigureAwait`** on inner **`await`**s for consistency.

#### Package **`1.5.9`**.

## [v1.5.6] — 2026-04-30

### LLM — MEAI assistant text helper

- **`SmartToolCallingChatClient.ConcatenateAssistantTextContents(ChatResponse)`** — joins all **`TextContent`** parts in
  **`response.Messages`**. Used by **`com.neoxider.coreaiunity`** **`MeaiLlmClient.CompleteAsync`** when
  **`ChatResponse.Text`** is empty but messages still hold text (provider / MEAI shape differences).

#### Package **`1.5.6`**.

## [v1.5.5] — 2026-05-01

### Architecture Refactoring — 3 Improvements

Continuation of the v1.5.4 audit. Addresses remaining deferred items: code deduplication, stale preprocessor guards, and
orchestrator decomposition.

#### ARCH-6: Request Builder Extraction

- 🏗 **`AiOrchestrator.BuildCompletionRequest`** — extracted `LlmCompletionRequest` construction into a single private
  method. Eliminates 3x copy-paste between `RunTaskAsync` (main invocation), `RunTaskAsync` (structured retry), and
  `RunStreamingAsync`. Adding a new field to `LlmCompletionRequest` now requires updating exactly one method instead of
  three.

#### ARCH-7: Remove Stale `#if UNITY` from Portable Interfaces

- 🏗 **`ILlmClient.CompleteStreamingAsync`** — removed `#if UNITY_2021_3_OR_NEWER` guard around the Default Interface
  Method (DIM) fallback. The package minimum is `unity: 6000.0` which fully supports C# 8 DIM and `IAsyncEnumerable`.
  The streaming interface is now unconditionally available for non-Unity .NET test runners and pure .NET hosts.
- 🏗 **`IAiOrchestrationService.RunStreamingAsync`** — same removal of stale `#if UNITY_2021_3_OR_NEWER` guard.

#### ARCH-3 (partial): Post-Processing Extraction

- 🏗 **`AiOrchestrator.SanitizeAndPublish`** — extracted shared post-processing logic into a single private method:
  tool-call JSON sanitization (defense-in-depth strip), chat history persistence (`AppendChatMessage`), and game command
  publishing (`ApplyAiGameCommand`). Both `RunTaskAsync` and `RunStreamingAsync` now call this method instead of
  duplicating ~35 lines each.

#### Metrics

| Metric                                    | Before | After |
|-------------------------------------------|--------|-------|
| `AiOrchestrator.cs` lines                 | 803    | 751   |
| `LlmCompletionRequest` construction sites | 3      | 1     |
| Post-processing duplication sites         | 2      | 1     |
| `#if UNITY` in portable Core              | 2      | 0     |

#### Package **`1.5.5`**.

## [v1.5.4] — 2026-05-01

### Comprehensive Audit — 8 Bug Fixes + 6 Architectural Improvements

Full code audit of CoreAI.Core covering orchestration, LLM pipeline, tool calling, memory, routing, streaming, and
sandbox subsystems.

#### Bug Fixes

- 🐛 **BUG-1: `QueuedAiOrchestrator` deadlock risk** — merged `_scopeLock` into `_queueLock` (now a single `_lock`) to
  eliminate inconsistent lock ordering between `CancelTasks`/`Enqueue` (which nested `_scopeLock` inside `_queueLock`)
  and `ReleaseScopeToken` (which took `_scopeLock` independently).
- 🐛 **BUG-2: CTS Dispose-after-Cancel race** — `activeToCancel?.Cancel()` in `QueuedAiOrchestrator.Enqueue` and
  `CancelTasks` now guarded with `SafeCancel` (catches `ObjectDisposedException`) to handle the race with concurrent
  `ReleaseScopeToken.Dispose()`.
- 🐛 **BUG-3: `ClientLimitedLlmClientDecorator` counter drift** — `_requestCount` now decrements back when the limit is
  exceeded, so rejected requests don't permanently consume quota.
- 🐛 **BUG-4: `InGameLlmChatService` orphan responses** — split single `_lock` into `_historyLock` and `_rateLock`.
  History snapshot and append are atomic relative to `ClearHistory()`. Rate limiting no longer contends with history
  operations.
- 🐛 **BUG-5: `ToolExecutionPolicy` false positive tool failures** — replaced `string.Contains("\"Success\":false")` with
  `JObject.Parse`-based detection via `IsToolResultSuccess()`. Falls back to string heuristic only for non-JSON results.
- 🐛 **BUG-6: `LlmToolCallTextExtractor.StripCodeBlocks` offset safety** — added
  `Debug.Assert(result.Length == text.Length)` to catch offset desync if regex behavior changes.
- 🐛 **BUG-7: `MemoryTool.ExecuteAsync` unnecessary state machine** — removed `async` keyword from fully synchronous
  method. Returns `Task.FromResult` directly, eliminating overhead.
- 🐛 **BUG-8: `SmartToolCallingChatClient` streaming tool-calling bypass** — added runtime warning log when streaming is
  used with registered tools. Documents that tool-calling loop, duplicate detection, and consecutive error protection
  are bypassed in streaming mode.

#### Architectural Improvements

- 🏗 **ARCH-1: `CoreAISettings` thread safety** — added `_lock` around `Instance` getter/setter and `ResetOverrides()` to
  prevent torn reads from parallel test runners or async continuations.
- 🏗 **ARCH-2: `CoreAIAgent` thread safety** — static properties now backed by `volatile` fields to prevent torn reads
  when `Initialize` is called from Unity main thread and properties are accessed from ThreadPool continuations.
- 🏗 **ARCH-4: `AgentMemoryPolicy` thread safety** — added `_lock` to all dictionary/set operations (`_roleConfigs`,
  `_customTools`, `_runtimeContextProviders`, `_additionalSystemPrompts`, `_overrideUniversalPrefix`,
  `_streamingOverrides`). Prevents dictionary corruption from concurrent coroutine/async access.
- 🏗 **ARCH-5: `QueuedAiOrchestrator` `IDisposable`** — implements `IDisposable` to clean up `CancellationTokenSource`
  objects in `_scopeTokens` on shutdown. Safe for double-dispose.
- 🏗 **ARCH-9: `InMemoryAiOrchestrationMetrics` bounded storage** — added `MaxRoles = 256` cap with least-used eviction
  to prevent unbounded per-role dictionary growth from dynamically generated roleIds.
- 📝 **TODO.md** — updated version header, marked 4 completed items from this audit.

#### Package **`1.5.4`**.

## [v1.5.3] — 2026-04-30

### LLM-assisted context compaction (portable)

- **`LlmAssistedConversationContextManager`** — optional auxiliary `ILlmClient.CompleteAsync` to fold evicted history
  into a rolling summary (Kilocode-style); sync **`BuildSnapshot`** remains deterministic via
  **`DeterministicConversationContextManager`**.
- **`IAsyncConversationContextManager.BuildSnapshotAsync`** — **`AiOrchestrator`** now awaits this path when building
  chat history (including streaming), passing the orchestration trace id for compaction logs.
- **`ICoreAISettings.EnableLlmContextCompaction`** (default false) — **`RegisterCorePortable`** wires
  **`ConversationContextManagerFactories.Create(...)`** so Unity can enable LLM compaction from
  **`CoreAISettingsAsset`** without moving logic out of Core.
- **`SelectingConversationContextManager`** — when global compaction is enabled, each request selects LLM vs
  deterministic rollup using **`ConversationContextBuildArgs.UseLlmContextCompaction`** (from
  **`AgentMemoryPolicy.RoleMemoryConfig.UseLlmContextCompaction`**, gated by **`ICoreAISettings`**).
- **`RoleMemoryConfig.UseLlmContextCompaction`** — defaults true for **`AgentBuilder`** agents and built-in
  **`Creator`**, **`Analyzer`**, **`AINpc`**, **`PlainChat`**, **`SmartChat`**, **`Merchant`**, **`CoreMechanicAI`**;
  built-in **`Programmer`** defaults false (deterministic truncation/summary only).
  **`AgentBuilder.WithLlmContextCompaction(bool)`** and **`AgentMemoryPolicy.ConfigureLlmContextCompaction`** override
  per role.
- **`AgentBuilder`** — **`Build()`** logs non-fatal **`Log.Instance`** warnings for common misconfigurations (empty
  system prompt for custom roles, tool modes without tools, LLM compaction requested while the global gate is off,
  etc.). Use **`SuppressBuildWarnings`** to silence in tests, or **`ValidateOnBuild()`** / **`AgentBuilderIssue`** for
  assertions. **`BuiltInAgentRoleIds.IsBuiltIn`** helps skip “missing prompt” noise for stock roles.
  **`WithSystemPrompt`** XML docs now spell out the three prompt layers and point to **`DEVELOPER_GUIDE.md`**.

#### Package **`1.5.3`**.

## [v1.5.2] — 2026-04-30

### Context budget, compaction, and transcripts (portable core)

- **Budget & estimation** — portable `ContextBudget`, `ContextBudgetRequest`, `IContextBudgetPolicy`
  (`DefaultContextBudgetPolicy`), and `ITokenEstimator` (`HeuristicTokenEstimator`, ~chars/4). `AiOrchestrator`
  allocates a `HistoryTokenBudget` from role/context window minus completion reserve and estimated
  system/user/tool-contract size, fed into `IConversationContextManager.BuildSnapshot` via
  `ConversationContextBuildArgs`.
- **Persisted summaries** — portable `InMemoryConversationSummaryStore` (process lifetime, per role) is the default
  backing store for deterministic compaction; `FileConversationSummaryStore` (System.IO + System.Text.Json) for
  cross-launch persistence under a host-supplied directory. **`RegisterCorePortable`** registers the in-memory
  implementation unless the host passes **`suppressDefaultConversationSummaryStore: true`** after registering its own
  `IConversationSummaryStore` (Unity **`CoreAILifetimeScope`** registers `FileConversationSummaryStore` at
  `%persistentDataPath%/CoreAI/ConversationSummaries` this way). **`AiOrchestrator`** without DI uses
  **`InMemoryConversationSummaryStore`** instead of **`NullConversationSummaryStore`**. Use
  **`NullConversationSummaryStore`** only when tests need no accumulation.
- **Context overflow retry** — new `LlmErrorCode.ContextLengthExceeded`. HTTP mapping in `MeaiOpenAiChatClient` (413 +
  common overload phrases) and provider code mapping in `LlmProviderError`. `AiOrchestrator.RunTaskAsync` may
  **`CompleteAsync` once more** at `ContextBudgetRequest.ContextRetryLevel = 1` (halved history budget) via
  `IConversationCompactionCoordinator`.
- **`LlmCompletionRequest.ContextWindowTokens`** is now populated from orchestration.
- **`AgentTurnTrace`** adds `HistoryTokenBudget` / `ChatHistoryMessageCount`; portable
  `ConversationHistoryBudgetApplied` messaging DTO added.
- **Transcript hooks** — `ConversationEntry`, `IConversationTranscriptStore`, `NullConversationTranscriptStore`;
  `FileAgentMemoryStore` implements transcript persistence (`transcriptEntriesJson`) plus migration from flat chat.

#### Package **`1.5.2`**.

## [v1.5.1] — 2026-04-30

### WebGL Stability: Retry + Timeout + Error Propagation

Critical fixes for WebGL (Emscripten) production stability. Eliminates LLM pipeline hangs and silent failures in
single-threaded environments.

#### Retry Multiplier Fix

- **`AiOrchestrator.RunTaskAsync`** — removed the `for (attempt...)` retry loop. The orchestrator now invokes
  `_llm.CompleteAsync` exactly **once**. Network-level retries (HTTP 429/5xx, exponential backoff) remain exclusively in
  `LoggingLlmClientDecorator`, eliminating the `M × N` retry multiplier bug where orchestrator retries × decorator
  retries caused up to `2 × 3 = 6` redundant requests on a single failure.

#### WebGL-Compatible Timeouts

- **`AiOrchestrator.RunTaskAsync` / `RunStreamingAsync`** — removed all `CancellationTokenSource.CancelAfter()` calls.
  These relied on `System.Threading.Timer`, which is non-functional in WebGL's Emscripten runtime (single-threaded, no
  native timer callbacks), causing indefinite hangs on timeout.
- **`LoggingLlmClientDecorator.CompleteAsync` / `CompleteStreamingAsync`** — same removal of `CancelAfter` and linked
  `CancellationTokenSource` wrapping. `cancellationToken` from the caller is passed through directly.
- **`CoreAiChatService`** — timeout responsibility now lives here, using **`CancelAfterSlim`** from
  `Cysharp.Threading.Tasks` (UniTask). This mechanism is based on Unity's `PlayerLoop` and is fully compatible with
  WebGL's execution model. Both `SendMessageAsync` and `SendMessageStreamingAsync` create a linked
  `CancellationTokenSource` with `CancelAfterSlim(TimeSpan)` when `LlmRequestTimeoutSeconds > 0`.

#### Error Propagation

- **`CoreAiChatService.SendMessageAsync`** — removed the `catch (Exception)` block that silently swallowed errors and
  returned `null`. Exceptions now propagate to `CoreAiChatPanel`, which already has a `catch (Exception ex)` block that
  displays the error message to the user (e.g., "Error: Connection refused") instead of showing a generic "No response."
  message.

#### Package version **`1.5.1`**.

## [v1.5.0] — 2026-04-30

### Architecture: Portable LLM pipeline decoupling

Migrated core LLM pipeline classes into `CoreAI.Core` (portable, `noEngineReferences: true`):

#### Moved from `CoreAI.Source` → `CoreAI.Core`

- **`LoggingLlmClientDecorator`** — `IGameLogger` → `ILog`, `RoutingLlmClient` type-check → `ILlmPreflightAnnotator`.
- **`ToolExecutionPolicy`** — `IGameLogger` → `ILog`, `GlobalMessagePipe` → `IToolCallEventPublisher`,
  `CoreAi.NotifyToolExecuted` → `IToolExecutionNotifier`.
- **`SmartToolCallingChatClient`** — `IGameLogger` → `ILog`, portable `LlmToolCallTextExtractor`.
- **`ClientLimitedLlmClientDecorator`** — already portable, moved for consistency.

#### New portable abstractions

- **`IToolCallEventPublisher`** + `NullToolCallEventPublisher` — lifecycle events without MessagePipe dependency.
- **`IToolExecutionNotifier`** + `NullToolExecutionNotifier` — subscriber notification without `CoreAi` static
  dependency.
- **`ILlmPreflightAnnotator`** — replaces hard type-check against `RoutingLlmClient`.

#### Documentation

- Updated `ARCHITECTURE.md`, `STREAMING_ARCHITECTURE.md`, `DEVELOPER_GUIDE.md` to reflect the adapter chain.

- Package version **`1.5.0`**.

## [v1.4.0] — 2026-04-30

### Resilience: TryRepairToolName + HTTP retry with Retry-After

Two production resilience features for robust LLM orchestration.

- ✨ **`ToolExecutionPolicy.TryRepairToolName`** — case-insensitive tool name repair before `AIFunction` resolution.
  Model writes `MEMORY` → system silently maps to `memory`. Empty tool list → passthrough (backwards compatible).
  Unknown tool → structured error with available names for self-correction.
- ✨ **`LoggingLlmClientDecorator` HTTP retry** — retries `RateLimited` (429) and `BackendUnavailable` (5xx) with
  `Retry-After` header or exponential backoff (2s→4s→8s→16s→30s cap). `maxHttpRetryAttempts` injected from
  `ICoreAISettings.MaxLlmRequestRetries`.
- ✨ **`MeaiOpenAiChatClient.BuildHttpException`** — parses `Retry-After-Ms` (ms precision, Azure/LiteLLM) with priority
  over `Retry-After` (seconds).
- ✨ **`ComputeBackoff(attempt)`** — exponential backoff helper: `2^(attempt+1)` capped at 30s.
- 🧪 **EditMode:** `TryRepairToolName` (5 tests), `ExecuteSingle` repair (2 tests), `ComputeBackoff` curve,
  text-extraction edge cases (4 tests).
- 🧪 **PlayMode:** `ToolNameRepairPlayModeTests` — 3 hybrid scripted+real-LLM tests for repair, self-correction, and
  mixed-case text prefix.
- 🔧 Package version **`1.4.0`**; align `com.neoxider.coreaiunity` to **`1.4.0`**.

## [v1.3.0] — 2026-04-30

### Portable text-extractor + tool-call diagnostic surface

- ✨ **`CoreAI.Ai.LlmToolCallTextExtractor`** — engine-agnostic helper that extracts (`TryExtract`) or strips
  (`StripForDisplay`) embedded tool-call JSON from assistant text. Same brace-counted, code-block-aware logic that the
  Unity-side streaming pipeline used internally, now portable so the orchestrator and any other consumer can apply
  identical rules at boundary points.
- ✨ **`LlmToolCallTrace`** struct in `CoreAI.Ai` — `(Name, Success, DurationMs, Source)` record for one tool call.
  Source is `native` / `text` / `duplicate` / `missing`.
- ✨ **`LlmCompletionResult.ExecutedToolCalls`** + **`LlmStreamChunk.ExecutedToolCalls`** — non-empty when the turn
  invoked tools. Stream propagates the list on the `IsDone` chunk; non-streaming on the result. Used by Unity-side
  `LoggingLlmClientDecorator` to render `tools=[name(ok,12ms)]` on every `LLM ◀` line.
- 🛡 **`AiOrchestrator`** runs `LlmToolCallTextExtractor.StripForDisplay` on the assistant text before persisting to chat
  history or publishing `ApplyAiGameCommand`, both for sync and streaming paths. Logs a warning if the strip changed
  anything (defense-in-depth — should be a no-op once Unity-side extraction succeeds).
- Package version **`1.3.0`**; align `com.neoxider.coreaiunity` to **`1.3.0`**.

## [v1.2.1] — 2026-04-29

### AllowedToolNames semantics + streaming facade

- **Breaking (narrow):** `AiTaskRequest.AllowedToolNames` / `LlmCompletionRequest`: **`null`** still means “do not
  filter role tools”; a **non-null empty array** now means “attach **no** tools” (chat-only allowlist), matching
  lesson-slot “no quiz/dnd this turn” use cases.
- `AiOrchestrator.FilterToolsForRequest` implements the above; docs updated (`LLM_ROUTING.md`,
  `LESSON_ORCHESTRATION.md`, `AiTaskRequest` XML).
- **`CoreAi.StreamChunksAsync(AiTaskRequest, CancellationToken)`** (Unity façade) forwards to
  `CoreAiChatService.SendMessageStreamingAsync` so hosts can pass `AllowedToolNames` / `ForcedToolMode` on the same code
  path as `RunTaskAsync`.
- **Tests:** `RunTaskAsync_EmptyAllowedToolNames_SendsNoTools`,
  `RunStreamingAsync_UsesSameToolFiltering_AsRunTaskAsync`.
- **EditMode:** `CoreServicesInstallerEditModeTests` — no invalid `GlobalMessagePipe.SetProvider(null)` in TearDown
  (MessagePipe does not support null).

Package version **`1.2.1`**; align `com.neoxider.coreaiunity` to **`1.2.2`**.

## [v1.2.0] — 2026-04-29

### Lesson/practice orchestration APIs for a consumer

- Added per-role runtime context providers on `AgentMemoryPolicy` so lesson slots can inject context without UI
  prompt-spaghetti.
- Added `AllowedToolNames` filtering and chat-only tool suppression on `AiTaskRequest`/`LlmCompletionRequest`.
- Added `ILlmToolCallHistory`, `ScriptedLlmClient`, `LlmToolResultEnvelope`, and `IAgentTurnTraceSink` for deterministic
  tests, structured tool results, and diagnostics.
- Package version **`1.2.0`**; aligned with `com.neoxider.coreaiunity` **`1.2.0`**.

## [v1.1.0] — 2026-04-29

### Portable LLM routing and policy contracts

- ✨ **Portable routing model** — added `LlmRouteProfile`, `LlmRouteRule`, `LlmRouteTable`, `ILlmRouteResolver`, and
  `LlmRouteResolver` under `CoreAI.Core`; `LlmExecutionMode.Stub` is now an alias for offline deterministic responses.
- ✨ **Portable registry and policy contracts** — added `ILlmClientRegistry`, `ILlmAuthContextProvider`,
  `ILlmEntitlementPolicy`, `LlmEntitlementDecision`, `ILlmUsageSink`, and `LlmUsageRecord`.
- ✨ **Provider error DTO** — added `LlmProviderError` for stable backend/provider codes such as `quota_exceeded`,
  `subscription_required`, `model_not_allowed`, and `rate_limited`.
- 📝 **Docs:** added `Assets/CoreAI/Docs/LLM_ROUTING.md`.
- 🔧 Package version **`1.1.0`**; aligned with `com.neoxider.coreaiunity` **`1.1.0`**.

## [v1.0.3] — 2026-04-29

### Unity chat UX alignment

- 🔧 Package version **`1.0.3`**; aligned with `com.neoxider.coreaiunity` **`1.0.3`**.

## [v1.0.2] — 2026-04-28

### Long context and tool-call identity

- ✨ **Conversation context management** — added portable `IConversationContextManager`, `ConversationContextSnapshot`,
  and `IConversationSummaryStore` contracts for long-running chat history compaction.
- ✨ **Deterministic summary fallback** — `DeterministicConversationContextManager` keeps recent messages in chat history
  and moves older turns into a `## Conversation Summary` system section without requiring an extra LLM call.
- ✨ **Tool-call identity** — added `LlmToolCallInfo` with `CallId`, `TraceId`, role, tool name, and sanitized arguments.
  Tool lifecycle events now expose `Info` while preserving `ToolName` and `ArgumentsJson` accessors.
- 🔧 Package version **`1.0.2`**; aligned with `com.neoxider.coreaiunity` **`1.0.2`**.

## [v1.0.1] — 2026-04-28

### Production runtime extension points

- ✨ **LLM usage telemetry** — added portable `LlmUsageReported` contract for token accounting and quota integrations.
- ✨ **Typed LLM errors** — `LlmErrorCode`, `LlmClientException`, and structured error fields on completion/stream chunks
  let UI and retry code handle quota, auth, rate-limit, timeout, and backend failures without parsing strings.
- ✨ **Runtime prompt context** — `IAiPromptContextProvider` lets projects append per-request context to prompts without
  mutating static role configuration.
- ✨ **Scoped memory contracts** — `AgentMemoryScope`, `IAgentMemoryScopeProvider`, and `ScopedAgentMemoryStoreDecorator`
  allow user/session/topic isolation while preserving role-only keys by default.
- ✨ **Tool lifecycle events** — added portable `LlmToolCallStarted`, `LlmToolCallCompleted`, and `LlmToolCallFailed`
  contracts for diagnostics and gameplay integrations.
- 🔧 Package version **`1.0.1`**; aligned with `com.neoxider.coreaiunity` **`1.0.1`**.

## [v1.0.0] — 2026-04-28

### Stable LLM mode contracts

- ✨ **`LlmExecutionMode`** — portable public mode contract for `Auto`, `LocalModel`, `ClientOwnedApi`, `ClientLimited`,
  `ServerManagedApi`, and `Offline`.
- ✨ **LLM routing events** — added portable `LlmBackendSelected`, `LlmRequestStarted`, and `LlmRequestCompleted` message
  contracts for Unity MessagePipe integration without adding MessagePipe dependencies to `CoreAI.Core`.
- 🔧 Package version **`1.0.0`**; aligned with `com.neoxider.coreaiunity` **`1.0.0`**.

## [v0.25.14] — 2026-04-27

### Release

- 🔧 Version **0.25.14**; release train aligned with `com.neoxider.coreaiunity` **0.25.14** (see Unity package changelog
  for `CoreAiChatPanel` UX fixes).

## [v0.25.13] — 2026-04-27

### MEAI tool argument binding

- 🐛 **`CompatibilityLlmTool` native argument binding** — the MEAI executor parameter is now named `ingredients`,
  matching the JSON schema. Valid model calls such as `{"ingredients":["Fire","Earth"]}` no longer fail before reaching
  the tool with a missing `ingredientsObj` argument.
- 🧪 **EditMode coverage:** added an `AIFunction.InvokeAsync` regression for `check_compatibility` using the public
  `ingredients` argument name.
- 📝 **`MEAI_TOOL_CALLING.md`** — documents that .NET `AIFunction` parameter names must match `ILlmTool.ParametersSchema`
  property names.
- 🔧 Version **`0.25.13`**; `com.neoxider.coreaiunity` aligned to **`0.25.13`**.

## [v0.25.12] — 2026-04-27

### Queue scheduling hardening

- 🐛 **`QueuedAiOrchestrator` latest-wins scopes** — `CancellationScope` now cancels older active and pending work as
  soon as a newer task with the same scope is enqueued, including streaming tasks.
- 🐛 **Queue fairness and cancellation** — equal priorities are FIFO, streaming and non-streaming tasks share one
  effective priority order, and pending tasks observe external cancellation before they start.
- 🧪 **EditMode coverage:** queue tests now cover priority ordering, FIFO tie-breaking, active and pending scope
  cancellation, pending external cancellation, `CancelTasks(scope)`, and shared sync/stream priority.
- 🔧 Version **`0.25.12`**; `com.neoxider.coreaiunity` aligned to **`0.25.12`**.

## [v0.25.11] — 2026-04-27

### Tool contract hardening

- ✨ **`AiOrchestrator` tool contract injection** — roles with registered tools now get a compact `## Tool Contract`
  block in the system prompt that lists available tools, schemas, and rules: call tools through the tool interface when
  requested, pass required arguments structurally, and do not claim registered tools are unavailable. This nudges local
  models toward real tool calls without weakening tests.
- 🐛 **Structured retry keeps tool context** — the structured-response retry path now preserves `Tools`, `ChatHistory`,
  `ForcedToolMode`, `RequiredToolName`, and `MaxOutputTokens` from the original request instead of retrying with
  text-only context.
- 🧪 **EditMode coverage:** orchestrator regression test verifies that tool-enabled roles receive the tool contract,
  required-tool hint, and parameter schema in `LlmCompletionRequest.SystemPrompt`.
- 🔧 Version **`0.25.11`**; `com.neoxider.coreaiunity` aligned to **`0.25.11`**.

## [v0.25.10] — 2026-04-27

### Agent memory policy defaults

- 🔧 **`AgentMemoryPolicy.RoleMemoryConfig` constructor** — default `persistChatHistory` is now **`false`**. Built-in
  agent roles that use only the two-argument form (`MemoryTool` + default action) therefore do **not** imply
  cross-session chat persistence when `WithChatHistory` is off (matches the role table in docs and
  `AgentBuilderChatHistoryEditModeTests`). **`PlainChat`** / **`SmartChat`** still set `persistChatHistory: true`
  explicitly in the policy constructor.
- 🔧 Version **`0.25.10`**; `com.neoxider.coreaiunity` aligned to **`0.25.10`**.

## [v0.25.9] — 2026-04-27

### Per-agent MaxOutputTokens (additive)

- ✨ **`AgentBuilder.WithMaxOutputTokens(int? tokens)`** — persistent per-agent response token cap for roles that should
  stay short (NPC chat) or intentionally verbose (planners) without setting the limit on every call.
- ✨ **`AgentMemoryPolicy.RoleMemoryConfig.MaxOutputTokens`** + **`SetMaxOutputTokens(roleId, int?)`** — policy-level
  storage for the per-role override. `null` / non-positive values clear the override.
- 🔧 **Priority via orchestrator:** `AiTaskRequest.MaxOutputTokens` (per-call) → `AgentBuilder.WithMaxOutputTokens` /
  policy (per-agent) → `ICoreAISettings.MaxTokens` (global fallback in the Unity LLM client) → provider default. Direct
  `LlmCompletionRequest.MaxOutputTokens` remains the highest priority when calling an `ILlmClient` directly.
- 🧪 **EditMode coverage:** orchestrator tests for per-agent forwarding, per-call override priority, and unset role
  fallback.
- 🔧 Version bumped to **`0.25.9`** so `com.neoxider.coreai` and `com.neoxider.coreaiunity` publish with matching package
  versions.

## [v0.25.4] — 2026-04-27

### ✨ Unified MaxTokens fallback (additive)

- ✨ **`ICoreAISettings.MaxTokens`** — new interface property with **default-implementation `=> 0`** (DIM, C# 8+);
  existing implementers (test stubs etc.) compile unchanged. Semantics: `0` / negative = "not set, fallback skipped";
  positive = global LLM response token cap that the Unity layer back-fills uniformly into **both** backends (HTTP via
  `MeaiOpenAiChatClient` and local GGUF via `LlmUnityMeaiChatClient`).
- ✨ **`AiTaskRequest.MaxOutputTokens`** (`int?`) — per-call override, symmetric with `ForcedToolMode`/
  `RequiredToolName`. Forwarded by `AiOrchestrator.RunTaskAsync`, `RunStreamingAsync`, and the structured-retry path
  into `LlmCompletionRequest.MaxOutputTokens`.
- 🔧 **Priority**: `LlmCompletionRequest.MaxOutputTokens` (per-request direct client call) →
  `AiTaskRequest.MaxOutputTokens` (per-call via orchestrator) → `ICoreAISettings.MaxTokens` (global fallback) → provider
  default. Previously `CoreAISettings.MaxTokens` was a read-only getter with no consumer — visible in the inspector but
  never applied.
- 🧪 **`MaxTokensFallbackEditModeTests`** — 4 tests covering: settings-default fallback, per-request override, settings=0
  leaves provider default, streaming path applies the same fallback.
- 🔧 Version bumped to **`0.25.4`** (minor — additive public API). `coreaiunity 0.25.8 → coreai 0.25.4`.

## [v0.25.7] — 2026-04-27

### Release sync with `com.neoxider.coreaiunity 0.25.7`

- 🔧 **`com.neoxider.coreai`** stays at **`0.25.3`** — no public **`CoreAI.Core`** API changes. Unity-only release:
  Editor `CoreAISettings` bootstrap, PlayMode recall on 5xx, `TROUBLESHOOTING`. Details:
  `Assets/CoreAiUnity/CHANGELOG.md` (0.25.7).

## [v0.25.3] — 2026-04-26

### Release sync with `com.neoxider.coreaiunity 0.25.3`

- 🔧 Package version bumped to `0.25.3`. Manifest dependency `coreaiunity 0.25.3 → coreai 0.25.3`.
- ✅ No **`CoreAI.Core`** public API changes — Unity-layer release only. Details: `Assets/CoreAiUnity/CHANGELOG.md`
  (0.25.3: chat hotkeys C/Esc, `Update` + poll when UITK has no focus, `FocusController` fix, `OnCollapsedStateChanged`
  hook, UXML/tooltips).

## [v0.25.2] — 2026-04-26

### Release sync with `com.neoxider.coreaiunity 0.25.2`

- 🔧 Package version bumped to `0.25.2`. Manifest dependency `coreaiunity 0.25.2 → coreai 0.25.2`.
- ✅ No `CoreAI.Core` public API changes — release sync only. See CoreAI Unity CHANGELOG 0.25.2 (UXML emoji cleanup + new
  `Docs/STREAMING_WEBGL_TODO.md` with a plan to fix WebGL SSE streaming in
  `OpenAiChatLlmClient.CompleteStreamingAsync`).

## [v0.25.1] — 2026-04-26

### Release sync — version alignment with `com.neoxider.coreaiunity 0.25.1`

- 🔧 Package version bumped to `0.25.1` to align with `com.neoxider.coreaiunity 0.25.1` (two WebGL/input fixes — see
  below).
- 🔧 Manifest dependency `com.neoxider.coreaiunity` now requires `com.neoxider.coreai 0.25.1` (was `0.25.0`).
- ✅ **No breaking changes to `CoreAI.Core` API** — pure release sync. Existing code using `LlmToolChoiceMode`,
  `AiTaskRequest.ForcedToolMode`, orchestrator, etc. continues to work.

### CoreAI Unity 0.25.1 release context (what actually changed in the Unity layer)

- 🐛 **WebGL TextField focus persistence** — `CoreAiChatPanel` keeps `WebGLInput.captureAllKeyboardInput = false` every
  frame (Update watchdog under `#if UNITY_WEBGL && !UNITY_EDITOR`). Fixes the “focus lasts one frame then drops” symptom
  in WebGL builds.
- 🐛 **Both Unity input systems** — `OrchestrationDashboard` no longer crashes with
  `Active Input Handling = Input System Package (New)`. `CoreAI.Source.asmdef` declares a soft dependency on
  `Unity.InputSystem` via `versionDefines` (`COREAI_HAS_INPUT_SYSTEM`).
- Details: `Assets/CoreAiUnity/CHANGELOG.md` (0.25.1 entry).

## [v0.25.0] — 2026-04-26

### Forced Tool Mode — deterministic tool selection per request

- ✨ **`LlmToolChoiceMode` enum** (`CoreAI.Ai`): `Auto` (default, model decides), `RequireAny` (provider must emit at
  least one tool call from the available set), `RequireSpecific` (provider must call a named tool — uses
  `RequiredToolName`), `None` (text-only response, tool calls forbidden).
- ✨ **`AiTaskRequest.ForcedToolMode` + `RequiredToolName`** — application-layer code (intent classifiers, retry
  pipelines) can now request guaranteed tool emission for a single call without changing the agent definition. Default
  is `Auto`, so existing behaviour is preserved.
- ✨ **`LlmCompletionRequest.ForcedToolMode` + `RequiredToolName`** — propagated 1-to-1 through
  `AiOrchestrator.RunTaskAsync`, `RunStreamingAsync` and the structured-retry path; LLM adapters in the Unity layer
  translate this to provider-native tool-choice (Microsoft.Extensions.AI `ChatOptions.ToolMode`).
- 🔧 **Streaming multi-round tool loop is unchanged** — `ForcedToolMode` only applies to the first iteration of a
  streaming session; after the first tool result is fed back, the model is reset to `Auto` so it can finalise with text
  instead of being pinned into an infinite tool-call loop.
- 🧪 **Tests:** new `ForcedToolModeEditModeTests` validate `LlmCompletionRequest`/`AiTaskRequest` plumbing and
  orchestrator forwarding.

### Release sync

- 🔧 Version bumped to `0.25.0` (minor — new public API). Dependency contract `com.neoxider.coreaiunity` `0.25.0+`.

## [v0.24.2] — 2026-04-26

### Release sync

- 🔧 Version bumped to `0.24.2` to match `com.neoxider.coreaiunity` `0.24.2`.
- 🔧 Synced Unity-layer hardening: HTTP error response body logging in `MeaiOpenAiChatClient` (both non-streaming and SSE
  paths), `ToolExecutionPolicy.maxConsecutiveErrors` clamped to `Math.Max(1, value)`.

## [v0.24.0] — 2026-04-26

### Streaming tool-calling hardening (release sync)

- 🔧 Version bumped to `0.24.0` to match `com.neoxider.coreaiunity` `0.24.0`.
- 🔧 Synced Unity-layer hardening: `ToolExecutionPolicy` (shared duplicate detection / error tracking), pattern-aware
  text JSON parser with multi-tool and code-block protection, native SSE `delta.tool_calls` parsing, stop/clear race
  condition fix.

## [v0.23.3] — 2026-04-26

### Release sync

- 🔧 Version bumped to `0.23.3` to match `com.neoxider.coreaiunity` `0.23.3`.
- 🔧 Synced Unity-layer reliability update: idempotent `CoreAIGameEntryPoint` startup guard prevents duplicate CoreAI
  initialization in scenes with accidental double composition.
- 🧪 Synced test coverage additions in Unity host: `CoreAIGameEntryPointEditModeTests` and additional
  streaming/tool-cycle guards in `MeaiLlmClientEditModeTests`.

## [v0.23.2] — 2026-04-26

### Release sync

- 🔧 Version bumped to `0.23.2` to match `com.neoxider.coreaiunity` `0.23.2` (includes non-stream HTTP cancellation fix
  used by Chat stop / Esc).

## [v0.23.1] — 2026-04-26

### Release sync

- 🔧 Version bumped to `0.23.1` to match `com.neoxider.coreaiunity` `0.23.1` and ensure downstream projects resolve the
  latest reliability fixes.

## [v0.23.0] — 2026-04-25

### Agent Control API UI

- ✨ **Chat UI updated.** `CoreAiChatPanel` adds a stop control that interrupts agent generation.
- ✨ **Default clear behavior.** The clear control in `CoreAiChatPanel` clears the UI and short-term chat history
  (`CoreAi.ClearContext(roleId, true, false)`). Full reset (including long-term memory) uses
  `ClearChat(clearChatHistory: true, clearLongTermMemory: true)`.
- 🔧 `com.neoxider.coreai` / `com.neoxider.coreaiunity` package versions aligned.
- 🔧 Release synced with the Unity layer for streaming + tool calling (`MeaiLlmClient` single-cycle: tool JSON suppressed
  in UI, tools run inside the same streaming pipeline).
- 🔧 For tool roles (`AgentMode.ToolsAndChat`, `AgentMode.ToolsOnly`) streaming is enabled per-role by default;
  `ChatOnly` still follows global/explicit overrides.
- 🔧 PlayMode reliability synced: stricter HTTP stream cancellation plus stabilized
  `Streaming_CancellationToken_StopsStream` and `MemoryTool_AppendsMemory`.

## [v0.22.0] — 2026-04-25

### Agent Control API — Full Lifecycle Management

- ✨ **Granular context clearing.**
  `CoreAi.ClearContext(string roleId, bool clearChatHistory, bool clearLongTermMemory)` — separate flags for chat
  history vs long-term memory (`MemoryTool`).
- ✨ **Tool invocation hook.** `CoreAi.OnToolExecuted` — global
  `ToolExecutedHandler(roleId, toolName, arguments, result)` for reactive integration (audio, VFX, analytics).
  Subscriber exceptions do not break the LLM pipeline.
- ✨ **`CoreAi.NotifyToolExecuted`** — internal hook invoked from `SmartToolCallingChatClient` after each successful tool
  call.
- ⚠️ **Breaking:** `SmartToolCallingChatClient` constructor now requires `roleId` (`string`) before
  `maxConsecutiveErrors`.

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.22.0** (Unity-layer release: `CoreAiChatPanel` stop via `Esc`
  and send-button stop state + tooltip). No portable-core API changes.

## [v0.21.9] — 2026-04-25

### Agent Control API

- ✨ **Stop + clear APIs.** `IAiOrchestrationService` adds `CancelTasks(string cancellationScope)`. `CoreAi` adds
  `CoreAi.StopAgent(string roleId)` and `CoreAi.ClearContext(string roleId)` for cancelling in-flight LLM work and
  clearing chat history.

## [v0.21.8] — 2026-04-25

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.8** (Unity layer: LLMUnity preprocessor guard refactor,
  automatic `COREAI_HAS_LLMUNITY` via `versionDefines`, fixes `CS0246` when LLMUnity is absent). No portable-core
  changes.

## [v0.21.7] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.7** (Unity layer: `CoreAiChatPanel` FAB collapse,
  auto-collapse on small screens, `PlayerPrefs` persistence). No portable-core changes.

## [v0.21.6] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.6** (Unity layer: removed forced `InputField` focus hacks in
  `CoreAiChatPanel`, WebGL caret flicker / lost keys fix). No portable-core changes.

## [v0.21.4] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.4** (Unity layer: WebGL input focus hardening in
  `CoreAiChatPanel`). No portable-core changes.

## [v0.21.3] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.3** (Unity layer: `CoreAiChatPanel` WebGL focus/typing
  stability). No portable-core changes.

## [v0.21.2] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.2** (Unity layer: `TextField` focus fix in `CoreAiChatPanel`
  after sending a message). No portable-core changes.

## [v0.21.1] — 2026-04-23

### Release sync

- 🔧 Version aligned with `com.neoxider.coreaiunity` **0.21.1** (Unity layer: chat UI/scrollbar, timeouts, tests).

## [v0.21.0] — 2026-04-23

### Orchestrator streaming

- ✨ **`IAiOrchestrationService.RunStreamingAsync(AiTaskRequest, CancellationToken)`** — new interface member (C# 8 DIM
  fallback calls `RunTaskAsync` and yields one final chunk with `IsDone=true`).
- ✨ **`AiOrchestrator.RunStreamingAsync`** — real streaming implementation. Same path as `RunTaskAsync` (prompt
  composer, authority, memory, tools, structured validation) but emits chunks as they arrive and publishes
  `ApplyAiGameCommand` only after the stream completes. Shared request build logic moved to private `BuildRequest`.
- ✨ **Structured validation** runs on the fully accumulated text after streaming ends. On failure, emits a terminal
  `LlmStreamChunk` with `Error = "structured validation failed: ..."` (no automatic stream retry — caller decides).
- 📚 **`RunStreamingAsync` contract** warns: any wrapper over `IAiOrchestrationService` (queue, logging, timeout,
  authority) must override this method explicitly or the DIM fallback silently disables streaming.

## [v0.20.3] — 2026-04-23

### Streaming pipeline — end-to-end visibility fix

- 🐛 **Critical: streaming was invisible in the UI.** `ILlmClient.CompleteStreamingAsync()` has a default interface
  implementation that falls back to `CompleteAsync()` and emits the whole answer as **one** terminal chunk after
  generation. Wrappers that did not override the method hid real streaming. Fixed in `CoreAiUnity` (see its CHANGELOG).
- 📝 `ILlmClient.CompleteStreamingAsync()` docs now warn that decorators (logging, routing, timeouts) **must** override
  streaming explicitly or the DIM fallback kills streaming.

## [v0.20.2] — 2026-04-23

### Streaming Configuration

- ✨ **`ICoreAISettings.EnableStreaming`** — global switch for LLM response streaming (SSE for HTTP API, callback queue
  for LLMUnity). Default `true`.
- ✨ **`AgentBuilder.WithStreaming(bool)`** — per-agent override of the global flag (e.g. chat NPC forced streaming vs
  strict JSON parser / tool-only non-streaming).
- ✨ **`AgentMemoryPolicy.SetStreamingEnabled(roleId, bool?)`** and **`IsStreamingEnabled(roleId, fallback)`** — per-role
  override storage and effective flag resolution.
- ✨ **`AgentConfig.EnableStreaming`** (`bool?`) — nullable override propagated to policy via `ApplyToPolicy()`.
- 🔧 **Precedence** (highest to lowest): UI (`CoreAiChatConfig.EnableStreaming`) → per-agent
  (`AgentBuilder.WithStreaming`) → global (`CoreAISettings.EnableStreaming`).

## [v0.20.1] — 2026-04-23

### Streaming Robustness

- ✨ **`ThinkBlockStreamFilter`** (`CoreAI.Ai`) — reusable stateful filter that strips `<think>...</think>` from the LLM
  stream. Unlike regex, handles tags split across chunks (common with DeepSeek / Qwen).
    - `ProcessChunk(string)` — process a chunk, return only visible text.
    - `Flush()` — end the stream (return trailing text if the model cut off mid-response).
    - `Reset()` — reuse the same instance.

### Streaming API

- 📝 **Stream contract:** `ILlmClient.CompleteStreamingAsync()` always ends with a final chunk `IsDone=true` (even on
  empty model output) so callers can close the UI reliably.
- 📚 `ILlmClient.CompleteStreamingAsync()` docs note implementations should run on Unity’s main thread
  (`UnityWebRequest`).

## [v0.20.0] — 2026-04-23

### Streaming API

- ✨ **`LlmStreamChunk`** — stream chunk type with `Text`, `IsDone`, `Error`, and usage stats.
- ✨ **`ILlmClient.CompleteStreamingAsync()`** — new interface member returning `IAsyncEnumerable<LlmStreamChunk>`.
  Default implementation falls back to `CompleteAsync()` with a single chunk.
- ✨ **`MeaiLlmClient.CompleteStreamingAsync()`** — real streaming via `IChatClient.GetStreamingResponseAsync()` with
  `<think>` filtering.

### 3-Layer Prompt Architecture

- 🔧 **Bug fix:** `AgentBuilder.WithSystemPrompt()` did not register prompts in `IAgentSystemPromptProvider`, so
  AgentBuilder prompts were ignored and AiOrchestrator always used ManifestProvider.
- ✨ **Three-layer system prompt** in `AiPromptComposer.GetSystemPrompt()`:
    - **Layer 1:** `CoreAISettings.universalSystemPromptPrefix` — shared rules for all agents
    - **Layer 2:** Base prompt from ManifestProvider / ResourcesProvider (`.txt` assets)
    - **Layer 3:** Extra prompt from `AgentBuilder.WithSystemPrompt()` (via `AgentMemoryPolicy`)
- 🔧 **`AgentBuilder.Build()`** — no longer appends `universalPrefix` (handled in `AiPromptComposer`)
- 🔧 **`AgentConfig.ApplyToPolicy()`** — registers system prompt via `policy.SetAdditionalSystemPrompt()`
- ✨ **`AgentMemoryPolicy.SetAdditionalSystemPrompt()` / `TryGetAdditionalSystemPrompt()`** — stores AgentBuilder extra
  prompts
- ✨ **`AgentBuilder.WithOverrideUniversalPrefix()`** — disable `universalPrefix` per role (parsers, validators, fully
  custom prompts)
- ✨ **`AgentMemoryPolicy.SetOverrideUniversalPrefix()` / `IsUniversalPrefixOverridden()`** — per-role universal prefix
  control

### Breaking Changes

- **`AiPromptComposer` constructor** — optional `AgentMemoryPolicy` and `ICoreAISettings` parameters (backward
  compatible with `= null`)
- **`universalPrefix`** now applies to all roles by default (opt out with `.WithOverrideUniversalPrefix()`)

## [v0.19.3] — 2026-04-22

### Prompt Optimization

- 🔧 **Removed duplicate tool-calling rules** from all seven built-in agent prompts (C# constants + `.txt` resources).
  Saves ~100–150 tokens per request — rules already live in `UniversalSystemPromptPrefix`.
- 📝 **Prompt wording:** added response length limits for AiNpc (1–3 sentences) and built-in chat roles (1–5 sentences).
- 🔧 **Native tool calling:** dropped legacy manual JSON tool-formatting guidance from `Agent.cs` and
  `AllToolCallsPlayModeTests.cs`; samples and tests use native `MEAI` function calling.

### Editor UX

- ✨ **`CoreAI/Create Scene Setup`** — Unity menu action for quick scene wiring:
    - Adds `CoreAILifetimeScope` with assigned assets
    - Generates default assets (Settings, LogSettings, PromptsManifest, etc.)
    - Creates `LLM` + `LLMAgent` when using LLMUnity backend (or Auto+LlmUnityFirst)
    - Duplicate guard and Undo (Ctrl+Z)

### Stability

- 🐛 **HTTP timeout logging:** `MeaiOpenAiChatClient` — timeout/network issues downgraded from `LogError` to `LogWarning`
  so PlayMode tests stay green in Unity Test Runner.
- 🐛 **PlayMode tests:** fixed `AllToolCalls_MemoryTool_WriteAppendClear` failure from conflicting text JSON prompts vs
  native tool calls.
- 🛡️ **UI safety:** `try/catch` in `async void OnSendClicked` (`InGameChatPanel.cs`) to avoid silent UI crashes on
  network errors.

### Documentation

- 📚 **READMEs (EN + RU)** — full dependency install guide:
    - NuGet DLLs (Microsoft.Extensions.AI, etc.) with version table
    - Git URL packages and transitive deps (VContainer, MoonSharp, LLMUnity, UniTask, MessagePipe)
    - New steps: Create Scene Setup, LLM backend setup
- 🔗 **Link fix:** repaired broken relative links in `README_RU.md` for GitHub repo home navigation.

## [v0.19.2] — 2026-04-14

### Changed

- **AgentMemory:** smarter `ChatHistory` trimming before the LLM client. History is capped by message count
  (`MaxChatHistoryMessages`, default 30) and approximate token budget (`ContextTokens / 2`). Reduces HTTP context
  blow-ups and huge bills while older turns stay in JSON.
- **AgentBuilder:** optional `maxChatHistoryMessages` on `.WithChatHistory()`.

## [v0.19.1] — 2026-04-14

### Fixes & Stability

- 🐛 **Duplicate tool-call guard:** documented how `MeaiLlmClient` resets failed-call counters per session;
  `executedSignatures` scoping isolates each request.
- 🔧 **`Agent.cs` test harness:**
    - Test phrases exposed in Inspector `[TextArea]` for live scenario tweaks and to avoid identical-prompt loops.
    - Added `ClearMemory()` to reset history between button presses so the model does not anchor on prior mistakes.
- 📝 **Docs:** clarified `SceneLlmAgentProvider` with `DontDestroyOnLoad` — needs an `LLMAgent` component or registered
  agent name.

## [v0.19.0] — 2026-04-10

### Crafting & Validation

- ✨ **`CompatibilityChecker`** — ingredient compatibility checks for CoreMechanicAI
    - Rules for arbitrary element counts (pairs, triples, quads, …)
    - `CompatibilityRule.Pair()` and `CompatibilityRule.Group()` factory helpers
    - Element groups (IronOre → Metal, WaterFlask → Water) with automatic resolution
    - Custom validators (`ICompatibilityValidator`) for game logic
    - Weighted scoring: rules covering more elements win
- ✨ **`CompatibilityLlmTool`** — `ILlmTool` wrapper for function calling (LLM can validate before crafting)
- ✨ **`JsonSchemaValidator`** — LLM JSON validation without external deps
    - Required fields and types (string, number, integer, boolean, array, object)
    - Numeric ranges (min/max) and enums
    - Strips markdown fences (`` `json...` ``)
    - `ToPromptDescription()` — schema blurb for system prompts
- 🧪 **45+ EditMode tests** for CompatibilityChecker, JsonSchemaValidator, and CompatibilityLlmTool

## [v0.18.0] — 2026-04-10

### Architecture — DI Migration

- 🔧 **`CoreAISettings` → static proxy** — no longer stores independent field copies; reads delegate to DI-registered
  `ICoreAISettings Instance`.
    - Direct field writes kept for backward compatibility (override wins over Instance).
    - Added `CoreAISettings.ResetOverrides()` for tests.
- 🔧 **`LuaAiEnvelopeProcessor`** — takes `ICoreAISettings` via constructor (optional). No longer reads
  `CoreAISettings.MaxLuaRepairRetries` at init.
- ❌ **Removed** `SyncToStaticSettings()` — replaced with `CoreAISettings.Instance = settings`.

## [v0.16.0] — 2026-04-09

### PlayMode Tools & Editor

- ✨ **`SceneLlmTool`** — runtime scene inspection for the LLM:
    - `find_objects` — find GameObjects by name/tag
    - `get_hierarchy` — list children
    - `get_transform` / `set_transform` — position, rotation, scale
- ✨ **`CameraLlmTool`** — vision tool: PlayMode `capture_camera` screenshots as Base64 JPEG `dataUri` (multimodal models
  like LLaVA / gpt-4o).
- 🛠 **Threading** — both tools marshal Unity API work via `UniTask.SwitchToMainThread()` to avoid MEAI background-thread
  crashes.
- 🛠 **`CoreAiPrefabRegistryAsset` automation** — `OnValidate` fills `Key` from AssetDatabase GUID and syncs `Name` when
  prefabs are assigned in the Inspector.

## [v0.15.0] — 2026-04-09

### Tool Calling Engine

- ✨ **Robust JSON extraction** — rewrote tool-call parsing in `LlmUnityMeaiChatClient.TryParseToolCallFromText`. Fragile
  regex removed; brace scanning (`IndexOf('{')`) tolerates missing closing fences (\`\`\`) and braces inside string
  args. PlayMode `MemoryTool_AppendsMemory` passes.
- ⚙️ **Reasoning-mode stripping** — preprocess strips `<think>...</think>` before JSON parse so “thinking aloud”
  (DeepSeek) does not break tool JSON.

### Editor UX

- ✨ **Auto plugin load** — `[InitializeOnLoadMethod]` in `CoreAIBuildMenu` generates required `ScriptableObject` assets
  (`CoreAiSettingsAsset`, routing manifests, permissions) under `Settings/` and `Resources/` on project load / import.
- ✨ **Quick Settings** — **CoreAI → Settings** menu opens the global `CoreAISettings.asset` singleton.

## [v0.14.0] — 2026-04-09

### Agent Memory & Persistence

- ✨ **Persistent chat history** — full dialog context survives between play sessions.
    - `WithChatHistory(persistToDisk: true)` on `AgentBuilder` (or `RoleMemoryConfig`) enables disk persistence.
    - Files live under `Application.persistentDataPath/CoreAI/AgentMemory/`.
    - Orchestrator reloads JSON on restart; ephemeral fallback when disk persistence is off.
- 🧪 PlayMode `ChatHistoryPlayModeTests` cover context restore after scene/engine “restart”.

## [v0.13.0] — 2026-04-09

### Action / Event System

- ✨ **`DelegateLlmTool`** — generic `ILlmTool` that exposes any C# delegate (Action/Func) to the LLM via MEAI with JSON
  schema inferred from the signature.
- ✨ **`CoreAiEvents`** — tiny built-in static pub/sub bus linking agents to game code without extra deps.
- ✨ **`AgentBuilder` extensions:**
    - `WithAction(name, description, delegate)` — wire a method straight to the agent.
    - `WithEventTool(name, description, hasStringPayload)` — emit triggers on `CoreAiEvents`.
- 🧪 EditorMode `CoreAiEventsEditModeTests`.

## [v0.12.0] — 2026-04-08

### Architecture

- **Single `ILog` logger** — collapsed the dual-logger setup
    - `ILog` adds `Debug/Info/Warn/Error(msg, tag)`
    - `LogTag` subsystem strings (`Core`, `Llm`, `Lua`, `Memory`, `Config`, `World`, `Metrics`, `Composition`,
      `MessagePipe`)
    - `Log.Instance` static + VContainer DI both supported
    - `NullLog` default no-op for tests / pre-DI

- **`MemoryToolAction` unification** — one enum definition
    - Moved to `MemoryToolAction.cs`
    - Removed duplicates from `AgentBuilder.cs` and `AgentMemoryPolicy.cs`
    - `AgentBuilder.WithMemory(defaultAction)` now applies correctly

### Changed

- **Core tool classes** use `ILog` tags:
    - `MemoryTool` → `LogTag.Memory`
    - `LuaTool` → `LogTag.Lua`
    - `GameConfigTool` → `LogTag.Config`
    - `InventoryTool` → `LogTag.Llm`
- `CoreAIGameEntryPoint` — `IGameLogger` → `ILog`
- `CoreServicesInstaller` — registers `ILog` (`UnityLog`) and sets `Log.Instance`
- `GameLoggerUnscopedFallback` — bridges `Log.Instance` before DI boots
- Removed manual `Log.Instance` wiring from `CoreAILifetimeScope` (now in `CoreServicesInstaller`)

### Unity implementation

- `UnityLog` — `ILog` impl mapping `LogTag` to `GameLogFeature` flags
- `IGameLogger` kept for Unity layer (`FilteringGameLogger`, `GameLogSettingsAsset`)
- Tag filtering still driven by `GameLogSettingsAsset` in the Inspector

## [v0.11.0] — 2026-04-07

### Added

- **Universal system prompt prefix** — shared preamble for every agent
    - `CoreAISettings.UniversalSystemPromptPrefix` static property for code-driven setup
    - Prepended to **every** system prompt (built-in and custom)
    - Centralizes cross-model rules without duplication
    - `BuiltInAgentSystemPromptTexts.WithUniversalPrefix()` helper
    - `BuiltInDefaultAgentSystemPromptProvider` applies it automatically
    - `AgentBuilder.Build()` applies it to custom agents
- **Global sampling temperature** — `CoreAISettings.Temperature` (default **0.1**) for all agents and both backends
  (LLMUnity + HTTP API)
- **`AgentBuilder.WithTemperature(float)`** — per-agent override; `AgentConfig.Temperature` stores it (defaults to
  `CoreAISettings.Temperature`)
- **`MaxToolCallIterations`** — moved from hardcode to `CoreAISettings.MaxToolCallIterations` (default 2); caps tool
  rounds per request; `MeaiLlmClient` reads the setting

## [v0.10.0] — 2026-04-06

### Added

- **WorldCommand as MEAI tool call** — LLM-driven world control via function calling
    - `IWorldCommandExecutor` — engine-agnostic contract in **CoreAI**
    - `WorldTool.cs` — MEAI `AIFunction` (CoreAiUnity)
    - `WorldLlmTool.cs` — `ILlmTool` wrapper (CoreAiUnity)
    - Actions: `spawn`, `move`, `destroy`, `load_scene`, `reload_scene`, `bind_by_name`, `set_active`, `play_animation`,
      `show_text`, `apply_force`, `spawn_particles`, `list_objects`
- **`list_objects`** — enumerate scene hierarchy objects (name, position, active, tag, layer, child count) with optional
  name filter
- **`play_animation`** — play clips on Animator or legacy Animation via
  `Animator.runtimeAnimatorController.animationClips`
- **`list_animations`** — list available clips from the AnimatorController; resolve targets by `instanceId` or
  `targetName`
- **`targetName` on commands** — name-based targeting alongside `instanceId` for
  move/destroy/set_active/play_animation/apply_force/spawn_particles (`_instances` first, then `GameObject.Find`)
- `WorldToolEditModeTests.cs` / `WorldCommandPlayModeTests.cs` — coverage for world tools
- **Inspector debug logging on `CoreAISettingsAsset`**
    - `LogLlmInput` — prompts (system/user) + tools
    - `LogLlmOutput` — model replies + tool results
    - `EnableHttpDebugLogging` — raw HTTP JSON
- `tool_call_id` on tool messages for LM Studio
- Idempotent `MemoryTool.append` to stop duplicate appends when the model loops

### Changed

- `MeaiOpenAiChatClient` — tool results read from `msg.Contents`
- `MemoryTool.ExecuteAsync` — returns JSON strings for correct serialization
- `TestAgentSetup` — adds `WorldExecutor` for PlayMode
- Dropped `LogAssert.Expect` for connection errors in PlayMode (only when host is down)

### Fixed

- Tool results were empty (`[tool]` content) — fixed `Contents` extraction
- LM Studio 400 — required `tool_call_id` on tool messages
- Memory append triple-writes — idempotency guard
- Write test flakiness — clarified hint text

---

## [v0.9.0] — 2026-04-06

### Added

- `MeaiLlmClient` — single MEAI client for every backend
    - `MeaiLlmClient.CreateHttp(settings, logger, memoryStore)` — HTTP API
    - `MeaiLlmClient.CreateLlmUnity(unityAgent, logger, memoryStore)` — local GGUF
- `MeaiOpenAiChatClient` — MEAI `IChatClient` for HTTP
- `LlmUnityMeaiChatClient` — MEAI `IChatClient` for LLMUnity (split out)
- `OfflineLlmClient` — deterministic canned replies per role (replaces stub)
- `CoreAISettings.ContextWindowTokens` — default context size (8192)
- `AgentBuilder.WithChatHistory(int?)` — inherit or override history window
- `AgentConfig.ContextWindowTokens` / `WithChatHistory`
- `CoreAISettingsAsset.AutoPriority` — `LlmUnityFirst` vs `HttpFirst`
- Inspector **🔗 Test Connection** button
- `Docs/MEAI_TOOL_CALLING.md` — architecture notes

### Changed

- `MeaiLlmUnityClient` / `OpenAiChatLlmClient` — thin factories delegating to `MeaiLlmClient`
- PlayMode tests build `CoreAISettingsAsset` through the factory
- `LlmBackendType.Stub` → `LlmBackendType.Offline`
- `AGENT_BUILDER.md` — client creation examples
- Removed duplicate docs: `MEAI_FUNCTION_CALLING.md`, `README_MEAI.md`

### Architecture

- Shared MEAI pipeline for HTTP + LLMUnity
- `FunctionInvokingChatClient` handles automatic tool calling
- No manual text parsing for tool calls

---

## [v0.8.0] — 2026-04-06

### Added

- `CoreAISettingsAsset` — single ScriptableObject settings singleton
- `IOpenAiHttpSettings` — adapter interface for HTTP settings
- `OpenAiChatLlmClient(CoreAISettingsAsset)` constructor
- `CoreAISettingsAssetEditor` — custom Inspector
- Default `CoreAISettings.asset` in Resources
- LLMUnity options: `DontDestroyOnLoad`, `StartupTimeout`, `KeepAlive`
- Auto priority: LlmUnityFirst / HttpFirst

---

## [v0.7.0] — 2026-04-06

### Added

- Unified MEAI tool-calling format
- `LuaTool.cs` + `LuaLlmTool.cs`
- `InventoryTool.cs` + `InventoryLlmTool.cs`
- `CoreAISettings.cs` (static)
- `AgentBuilder` — fluent builder for custom agents
- `WithChatHistory()` — dialog history retention
- `WithMemory()` — persistent memory
- `AgentMode` — ToolsOnly, ToolsAndChat, ChatOnly
- Merchant NPC sample with tools

### Removed

- `AgentMemoryDirectiveParser` — superseded by the MEAI pipeline
