# Changelog - `com.neoxider.coreaiunity`

Unity host: **CoreAI.Source** build, EditMode / PlayMode tests, Editor menus, documentation. Depends on
**`com.neoxider.coreai`**.

## [Unreleased]

## [7.63.1] - 2026-12-02

### Added

- `CoreAiChatPanel.ReloadTranscriptFromStore()` re-renders the visible transcript from the chat store. Since 7.62
  `HydrateStartupMessagesFromStore` keeps the rows of a transcript already on screen, so a host that changed the
  stored history itself (an import, a restore from its server) had no way to show it short of clearing the chat. It
  returns false and changes nothing while a turn is running.

### Fixed

- The Rbx API skill lines added in 7.62.10 (pressure plate) and 7.63.0 (faces) are in the skill's source and its
  Resources copy, so the shipped copies match again, and the prompt token cost tables are current.
- NPC speech bubbles appear again. `CoreAiNpcEntryPoint` attached the bubble view only at `Start`, when the
  PanelRenderer usually has not handed over its root yet, so every bubble stayed off the panel and was never drawn.
  The view is now attached on the first tick the root exists and again after the panel rebuilds it.
- A timeout message the host supplies - an override of `CoreAiChatPanel.ResolveTimeoutMessage` or
  `ResolveCancelledMessage`, or `CoreAiChatOptions.TimeoutMessage` - is shown exactly as returned. Since 7.62 every
  timeout bubble was prefixed with the endpoint description, so a game showed `host default (...) - <its notice>` to
  players and could no longer recognise its own notice. The framework's own timeout wording still names the
  endpoint.

### Tests

- PlayMode, with a graphics device: the chat overlay tests drive the entry point's tick before reading the panel,
  the paced-SSE test declares the plain OpenAI-compatible dialect of its loopback fake (a loopback endpoint without
  one holds undecided text for an implicit think opener), the composed-display capture gives its test panel the
  packaged theme (a panel without a theme draws nothing), and the completions-fallback check runs against the
  readiness probe: endpoint activation checks only the model list and never spends a completion.
- EditMode, with a graphics device: the overlay surface and the runtime UI host tests wait a few editor updates
  for the PanelRenderer root instead of expecting it on the creating call.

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

- Engine-free orchestration coverage verifies ephemeral turn results, failure and cancellation,
  and the isolation of an explicitly supplied transcript.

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

- Chat panel, overlay and Hub chat captions relabel on a runtime locale change and stop listening when their UI is destroyed.

## [7.57.1] - 2026-11-27

### Fixed

- Missing package metas are restored; binary Roblox files are excluded from WebGL builds (IL2CPP).
### Fixed

- A fresh Block World's generator bookkeeping no longer marks its kept world unsaved, so the world stays saved until a real edit.
### Changed

- Chat session notices, role errors and chat panel/overlay captions use the host's active string table; English stays the default, so existing text is unchanged until a host registers a locale.

## [7.57.0] - 2026-11-27

### Known issue

- A fresh Block World writes `BlockWorldLegacyColumns` at the first streaming step, so `KeptWorld_FreshBlockWorldStreamingStaysSavedUntilARealEdit` still fails until that bookkeeping write is treated as derived terrain data.

### Added

- Player questions show answer buttons in the Hub chat and the in-world chat overlay, with option descriptions and focus handling; the `ask_user` tool resumes the agent's turn from the selected answer.
- Agent camera capture composes the rendered frame with visible player UI in WebGL and supports camera-only captures and endpoint image capability checks.
- Mobile touch controls, touch launchers for the Hub and chat, a phone breakpoint, and a mobile WebGL text field with a Done button make the host usable on phones.
- HTTPS images on `Decal`, `Texture` and `EditableImage`, including rbxlx/rbxm face images, load through a trusted WebGL transport.

### Changed

- Hub endpoint vision settings use provider metadata and cached probes in Auto, with host and route policies still able to deny a capture.
- Captured UI input cancels held touch actions, and browser text entry follows field visibility, focus and rotation.

### Fixed

- Camera captures bound and downscale WebGL readback, restore the finish hook across player-loop replacement, and report a missing finish phase instead of hanging.
- Clean streaming eviction no longer triggers autosaves, and terrain recovery preserves avatars and support on reused safety pads.
- Thumbstick movement, jump and gesture routing no longer allocate per frame, and touch taps respect UI ownership.

- Runtime UI caches normalized Resources paths separately from their input spellings, so loading dotted paths in either order preserves the correct image.
- Composed camera capture restores its finish hook after a host replaces the player loop. Either Update or LateUpdate can release canceled and expired requests and retry repair. Capture reports a missing native finish phase when the phase stays absent after a retry. Runs without a graphics device return an immediate display error. Graphical batch players can capture.

- Fixed camera capture on lazily allocated or released render textures. Composed capture reads the completed Unity frame before presentation, including overlay UI in WebGL.

- Hub endpoint vision settings now use provider metadata and cached probes in Auto. Detect Vision saves evidence on the selected endpoint, and a host can still deny individual camera captures.

- Camera tools check the serving route's image-input capability. URP offscreen captures render only the selected Base camera, so stacked HUD cameras do not appear in world-only captures.

- Restored agent camera readback in WebGL. Player screenshots include the visible UI by default, and the Vision profile teaches agents how to use their own offscreen camera.

- An `Active = false` GuiObject that listens to input stays the target of `InputBegan` and `InputEnded` over a sinking element, its own ScrollingFrame or Active window included, and that element still marks the input processed.
- Closed and committed the mobile browser text editor when its field scrolls out of view or is clipped by an ancestor, and let touch and mouse pass through Toolkit visuals of `Active = false` Roblox GUI objects to the UI or world below.
- Added a Done button to the mobile browser text editor so users can commit and close it even when keyboard dismissal leaves the viewport and focus unchanged.
- Closed WebGL text entry when its Toolkit field becomes disabled or read-only and kept the overlay in a visible fullscreen container on browsers without Popover.
- Added touch launchers for the Hub and chat, a runtime Hub phone breakpoint, a mobile WebGL text field, and device-safe clipping for Roblox UI.
- Extended browser text entry to runtime GUI and chat text fields, with Escape, final edit flushing, and touch panel rescaling on rotation.
- Kept browser text fields inside the fullscreen host and closed them when their Toolkit screen is hidden.
- Routed touch to the highest Toolkit panel and returned WebGL text entry to Toolkit after Tab or mobile keyboard dismissal. Canvas fullscreen uses the browser top layer for the native field.
- Included uGUI in touch ownership, sized built-in touch buttons in logical pixels, and used the original trusted canvas tap to focus the browser text field.
- Excluded scene physics from UI touch picking and limited first-tap browser keyboard activation to taps that start and end on the same field.
- Debug MCP starts require a development build or a release-player host opt-in. The Hub's remembered bridge follows the same rule, and the Block World fast WebGL profile opts in.
- The offline Unity compile check restores Burst and Collections references from the player DAG when an older response file omits them.
- One WebGL loader: the page loader is the game's default loading screen. A scene holds it with
  `CoreAiDefaultLoadingScreen.Hold()`, shows its own stage on the same bar with `Report(text, progress)`, and Lua
  `ReplicatedFirst:RemoveDefaultLoadingScreen()` (or `CoreAiDefaultLoadingScreen.Remove()`) lifts it; a hold never
  re-opens a loader that already lifted, and a hold always ends: `LiftIfOverdue()` removes it after
  `MaxHoldSeconds` (60 s, runtime-changeable, clamped to 0-600 s) even when the game never says it is ready;
  `Hold()` returns whether the caller took the hold, so only its owner releases it. The bar no
  longer restarts between stages: download 0-60 %, shader warm-up 60-85 %, the game scene 85-95 %, the holding
  game 95-100 % (`CoreAiDefaultLoadingScreen.BarProgress`). Page side: `coreaiPage.setShaderLoaderProgress(stage,
  progress, text)` with stage 3 for a holding game. The template is 24,540 bytes, inside its 24 KB budget.
- Restored readable English XML summaries in the shared PlayMode LLM harness.
- Added `UnityWorkScheduler` with a budgeted PlayerLoop and registered Burst kernels.
- Unity work publishes through a main-thread continuation queue and cancels pending sliced operations across play sessions.
- Native Unity and Editor Play Mode dispatch managed work to the thread pool and publish through the PlayerLoop. Registered Burst ranges attach their completion observer before scheduling.
- Registered Burst ranges reserve tracking before scheduling and publish dispatch faults after the handle completes.

- The long-frame report names startup work: a frame sampled during shader warm-up or the scene load says
  `during shader warm-up` / `during scene load`, and the warm-up slice itself is timed as `ShaderWarmup`
  (`RuntimeLongFrame.Phase`). The first minute of a WebGL player used to log long frames with no cause.

- The live PlayMode capturing client forwards native-tool and context-window capability queries, so live runs exercise the same tool path as production decorators.
## [7.56.5] - 2026-11-25

- The repository project no longer installs the LLMUnity package (`ai.undream.llm`), its samples or the LlamaLib
  binaries. The integration code stays and compiles out without `COREAI_HAS_LLMUNITY`; add the package to a
  project to get the local-model backend back. Three test files now compile without the package.

- Bound a role's retained chat history by an 8 MiB escape-aware byte ceiling; compact before the file grows past it and refuse a single append that cannot fit.
- Registry route resolution checks disposal under the mutation lock, and a resolved client cannot enter a
  request after its endpoint generation retires.
- Route snapshots expose whether a context window was endpoint-reported or only a host default.
- Confirm browser world and journal writes by comparing the stamp and exact file bytes in one IndexedDB read.
- Log player frame intervals over one second with timed work and show the latest report in Hub Statistics.
- Mark the endpoint serving the active chat role and keep recovery choices scoped to that role.
- Use the composition's default role for unconfigured Hub chat.
- Flag and clear a retired role's saved route when its ID is entered in Hub AI Settings.
- Restore chat history in 32-entry pages and add a message copy action to the runtime context menu.
- Label Hub and in-world chat sessions with their surface and active role.
- Show the legacy LLM Backend field only under LLM Mode = Auto and report the effective route in the settings inspector.
- Refresh Hub settings placeholder hints on every silent field write, including model-picker copy and credential rebind, instead of polling.
- Enable the chat example menu in the prompt-driven demos and remove the retired IMGUI token-budget overlay from demo scenes.

## [7.56.4] - 2026-11-20

- Block World opts in to mod-owned sub-agent turns through an independent setting in its own mods scope.

## [7.56.3] - 2026-11-20

- Estimate hosted token costs from dated provider rates or the cached OpenRouter catalogue. Show local requests
  as free and surface the same measured usage and pending requests in Hub Statistics and chat.
- Expose the AI inside mods route and profile Thinking in Hub AI Settings. The Block World F2 hint names the Hub.
- Keep endpoint keys optional in the editor and report a local server's own authorization refusal.
- Preserve local 401 and 403 messages during endpoint readiness checks and when displaying typed provider failures.
- Recover a stale inherited model on Responses using the proxy's advice, advertised default or sole model.
- Restore local endpoints after a session-only key expires. Let players restore endpoint Thinking for a profile.
- Keep remote HTTP endpoints inactive at startup when their configured host secret and device key are unavailable.
- Keep token costs tied to each request's origin. Retry failed OpenRouter catalogue fetches and show local cost
  in Statistics even when a server omits token counts.
- Probe GPT-6.2 native tools on the pinned API surface.
- Default sub-agent reports ask for live evidence or remaining work. Block World context brings the
  safe first edit, nearby placement and reserved controls into the build turn.
- The Block World build context identifies the workspace attribute `BuildHereCell` as “here”.
- Keep the composed tool protocol and dispatch on the same captured LLM route. Re-render task rows on change, release
  cleared Hub foldouts, and preserve the full bounded Plan detail in the expanded row.
- Sub-agent hand-offs show task IDs and explain what needs to happen before a blocked task can continue.
- Cover Hub wake and player reply order, and verify streamed assistant bubbles independently of startup messages.
- The in-world and Hub chats update one expandable row per sub-agent task and keep long status text inside the
  chat column with ellipsis. The streaming tool loop checks live mod errors before publishing a lead's final answer.
- Mod sub-agents can use the host's AINpc model route and keep their registered sub-agent tool role.
- The WebGL build profiles launch an imported shader warm-up bootstrap for the first game scene.
  A recorded collection in Resources supplies the variants.
- Camera tools reject non-finite inputs and resolve dotted paths without split allocations.
  The stock WebGL capture reports unavailability promptly. Hosts can supply their own readback.

- A bootstrap scene can warm an assigned shader variant collection progressively and display its
  progress in the CoreAI WebGL loader before opening the game scene.

- WebGL spreads the default look's sky reflection probe across frames. Profiler samples identify
  environment, probe, shadow and per-frame haze work.

- Agent and MCP camera tools use Roblox studs, resolve targets such as `Workspace.Plane`, reject unknown
  arguments and bound pending capture readback with a realtime deadline.

- MCP bridge re-attach fails delivered requests promptly and logs the failed poll or reply in the player.

## [7.56.2] - 2026-11-19

## [7.56.1] - 2026-11-19

- Hub chat preserves configured roles and remembers the player's explicit choice. Role switches discard stale
  display callbacks. The endpoint menu separates shared routing from exact role overrides and can clear either.
- World confirms removal of native snapshots and live world-command objects. Full Access uses World for this
  action. Chat popups close on focus loss or Hub collapse, and long role names fit the header.

- The Hub keeps the visible transcript of each chat role while the player switches roles or closes the Hub.
  New messages and their recovery actions remain in view while the reader is following the conversation.

- Hub lists, trees, and dropdowns use dark teal interaction states and a separate keyboard focus outline.

- The default Hub offers removal of old world-command objects on the World page when their snapshot exists.
  Hosts can still register the dedicated object page. Automatic saves leave an absent, empty snapshot absent.

- The Hub chat uses one bounded endpoint menu with readiness, current selection and a direct Model settings action.
  Hub dropdowns scroll vertically only. Both player chats offer Agent by default and share the host's live list
  of additional player roles.
- Tool result delivery uses the live assumed context window for zero or unlimited windows. Streaming reports a
  typed delivery error with execution receipts when the provider refuses the exchange for length and compaction cannot continue.

- Tool result sizing changes use the live settings asset or options instance. The static sizing properties are read-only.

- The settings asset exposes the 32,000-character tool result warning and optional hard cap in UI Toolkit and at
  runtime. A saved positive legacy `MaxToolResultChars` other than 8,000 becomes the hard cap. The old 8,000 default
  and a saved zero migrate to a disabled cap.

- The chat header keeps built-in role names readable when a long endpoint label is shortened. The Model page
  starts with the chat model, shows one verification stamp beside the selected endpoint and groups scrolling
  under Hub interface. Chat errors describe key state in plain language and keep profile IDs in diagnostics.

- New endpoint drafts reuse a suggested address and distinguish examples from field values. Fetch models fills an
  empty Model field when the server returns one ID and keeps the draft model selected in longer lists. Long chat
  endpoint labels shorten to fit with the full route in the tooltip. AI Settings exposes a live Hub wheel step.

- Saving an unchanged, successfully tested endpoint shows its verification source and time. Forget key appears
  only for a committed player key, and Hub dropdowns leave room for descenders on desktop and narrow layouts.

- AI Settings keeps a saved key with a blank input on the same origin. Changing the host, port or scheme clears the
  draft key with an explanation. Test, Fetch models and Save check this again before sending. Closing a Hub chat
  releases routing subscriptions even before the panel's runtime lifecycle has started.

- Chat Stop scopes cancellation to the actor's chat and team. One-off agent calls keep their own work and job
  ownership. Hosts can enable orchestration at runtime even when the scene starts with it disabled.

- Saving an edit to an endpoint already used by a player chat keeps the existing routes. Missing profiles show a
  readable route label, and a definite connection failure identifies the address that did not answer.

- Device keys are bound to their committed origin and revision. Hub shows the serving Agent route and
  whether its model has answered. Saved HTTP endpoints resume without startup completion probes. Browser
  fetch classification is shared by Test, Fetch models, readiness and chat.

- A saved Agent route activates when the host starts Offline with unrelated session settings. Its first chat retries
  a transient startup probe failure once. The startup log shows restored route state and key presence. Remembered
  legacy host connections also restore their timeout, output cap and sampling settings.

- AI Settings saves the device credential and Agent selection before waiting for a new endpoint to answer. Both
  chats resolve the same Agent route, and the Endpoint dropdown persists its selection. Switching away from a dirty
  form requires one confirmation. Fresh setup offers reachable, configurable local model servers.
- The Hub restores the Agent's visible history and the in-world chat reports how many messages were restored.
  Chat errors identify the endpoint, with a key reminder after a restart when Remember was turned off.

- Player build exclusions hold during the whole build: an asset import worker loads the editor code too, and its
  domain load restored the parked folders mid-build, so WebGL build 71 shipped the local 2K textures and copied
  LlamaLib into the output. The manifest now records the building editor (process id, start time, build running),
  `CoreAIPlayerBuildFolderExclusionGuard.MayRestore` decides every restore (import workers never, another editor
  only once the owner crashed or its build ended), and `CoreAIWebGlStreamingAssetsGuard` skips its restore in
  import workers and drops an emptied parked LlamaLib (LLMUnity's build step moves its files out and back) instead
  of stopping the next build on it. Both WebGL build profiles fail when the build report packs an asset from an excluded folder
  (`ThrowIfExcludedAssetsShipped`), log the output size measured on disk after the local-model folders are removed,
  and `COREAI_WEBGL_FAST_OUTPUT` sends a fast build to another folder.
- The F2 Hub gives the active page first refusal on Escape. Statistics keeps its reset controls during refresh,
  and newly opened Mods editors inherit the Hub wheel step.
- The Hub keeps world-load backup warnings, explains unavailable AI object storage, guards oversized mod
  pastes, reports paced starts through completion, and preserves the logs viewport. Archive selection can
  be cancelled or retried if the browser reports a refusal or fails to answer.
- Hub Chat applies its default role before first bind and follows live defaults until the player selects a role.
  Dropdown text has room for descenders, and buffered in-world turns keep the endpoint's safe explanation.
- MCP shows whether the bridge has attached, keeps form validation beside Connect, and supplies a client-token
  command template. Native startup logs omit bearer credentials.
- The WebGL error dialog promotes a fatal startup failure and focuses Reload. F8 moves focus between the canvas
  and page controls.
- WebGL exposes idle, busy, and unknown mount states, plus a polled IndexedDB stamp and browser quota estimate.
- AI Settings: Test connection shows its verdict in a badge right beside the button (`OK · Answered in 0.6 s by m`,
  `× No reply: 401 wrong key`, `× Timed out after 45 s`), in the plain HTTP form and in the endpoint editor; it clears
  when the address, key or model changes. `HubSettingsPage.ConnectionTestTimeoutSeconds` sets the model's time.
- AI Settings and the endpoint tabs list discovered models newest first and hide superseded ones behind
  **Show older models (N)** (`coreai-hub-model-older`); the selected model always stays visible.
  `HubSettingsPage.ModelArranger` picks the arrangement for one page.
- WebGL page template (`WebGLTemplates~/CoreAI`, installed as `Assets/WebGLTemplates/CoreAI`) rewritten: the canvas
  fills the window or iframe at a device pixel ratio capped at 2 (`COREAI_MAX_DPR`, `?maxDpr=`,
  `window.coreaiPage.setMaxDevicePixelRatio`), a CSS loading screen shows title, version, bar, percent and stage and
  fades after the first frame, and a failed load, a missing WebGL 2, a compression misconfiguration or a runtime error
  shows a message with Reload instead of a frozen bar or `alert()`. The canvas takes keyboard focus; page-scrolling
  and focus-moving keys are held back without touching browser shortcuts; a refused pointer lock no longer stops the
  player; a fullscreen button hides itself in fullscreen. Four Player Settings fields (`COREAI_LOADING_TITLE`,
  `COREAI_LOADING_BACKGROUND`, `COREAI_MAX_DPR`, `COREAI_FULLSCREEN_BUTTON`) configure it. No external requests; the
  stock Unity images are gone (about 22 KB in all). See `WebGLTemplates~/README.md`;
  `tools/webgl-template-preview/preview.mjs` renders and checks it without Unity (CI), and
  `tools/check_format_safety.py` guards its macros.
- Runtime UI: a typed style write (every Roblox GUI property push: colours, boxes, tweens) applies its one property to
  the element instead of running the whole cascade (selector matching over three sheets and every resolved property),
  about 17 microseconds per write on desktop .NET before; a colour write now repaints and lays nothing out.
  `RuntimeUiScreen.RestyleCount`/`TypedOverrideCount` count both paths for tests.
- An `EditableImage` shown by an `ImageLabel` is drawn from one reused point-filtered `Texture2D` per element, refilled
  when the image changes and destroyed with the element.
- Hub: the API usage panel shows the cache hit rate and, for each endpoint, the last request's time to the first
  event and to the first text. `CoreAISettingsAsset` gains **Prompt Cache Stable History**, on by default, and
  `SetPromptCacheStableHistory` to change it at runtime.

- Hub: in a narrow column every field's input moves under its label instead of shrinking past the edge (one rule in
  `CoreAiHubUss.uss` for text, number, dropdown, slider and Thinking fields; checkboxes keep the box beside a
  wrapping label). The Graphics page gains **Leaves** (Solid / Cutout) and, under Advanced, **Terrain mesh memory
  (MB)**. An untouched new endpoint draft reads "New draft, not saved." and lists missing parts from the first edit.

- Player builds can leave project folders out: `CoreAIPlayerBuildExclusions` (editor) lists them and the build
  targets that apply (default `Assets/CoreAIRbxTexturesLocal/Resources` for WebGL, which kept about 105 MB of
  local 2K textures in the fast build), changeable from code and per run with `COREAI_PLAYER_BUILD_EXCLUDE`.
  `CoreAIPlayerBuildFolderExclusionGuard` parks the folders under `Library/CoreAI/PlayerBuildExcluded` for the
  build and restores them after success, failure, cancel, domain reload or editor quit; without the override
  the player uses the packaged texture catalog. See `dev-docs/WEBGL_BUILD_PROFILES.md`.
- Hub AI Settings: provider templates come from `HubSettingsPage.DefaultProviderTemplates` or a page's
  `ProviderTemplates` catalog and refresh live; a template draft gets its hint and key need. The draft line beside Save
  reads New draft, Unsaved changes, Missing ... or Saved (never Saved for an unsaved endpoint) and says when a cloud
  provider still needs a key; an unsaved draft is listed on the Endpoints tab. **Save and use** saves, switches on and
  routes an edited endpoint in one press. Discovered models put the current model first, follow
  `HubSettingsPage.ModelRanking` and get a filter beyond 12 entries, and a late list is shown only for the address it
  came from. Advanced gains `HubEndpointOptionRow` rows (API surface, tool calls, total timeout, response wait,
  thinking budget, extra request JSON) with `AddEndpointOption` / `RemoveEndpointOption`, and lists every other
  endpoint field read only. Thinking is one marked track with the six mode names; the Advanced copy stays in the draft
  without a second track.
- Hub look: `CoreAiHubUss.uss` redefines the runtime theme's colour variables on the Hub and its popups, adds hover,
  focus, pressed and disabled rules, and styles the shared widgets, sub-tabs (Current / Endpoints / Statistics,
  Mods / Logs), endpoint rows, the Mods search and network sections and a scrollable mod About panel. The Controls
  gallery covers every control kind in normal, selected, focus, disabled and narrow states, plus the reserved mod
  start-progress row.
- `CoreAiChatUsageFormatter.FormatMultiline` writes `Tokens:`, `Cost:` and `Context:` rows that tell measured counts,
  missing telemetry, unset prices and known or provider-set capacity apart.

- Runtime endpoints carry the OpenAI API surface: `LlmClientRegistry` implements
  `ILlmEndpointApiSurfaceController.SetEndpointApiSurface`, which persists the choice and applies it to the next
  request without reactivation; `OpenAiChatLlmClient` implements `ILlmApiSurfaceController`, and
  `OpenAiHttpLlmSettings` gains a serialized API surface with `SetApiSurface`. GPT-6 Sol and Luna tool turns keep
  their thinking effort when the request goes to the Responses API.

- Shared chat usage snapshots expose transient latest-request context occupancy, clear stale occupancy when a request
  starts, and keep context presentation options configurable at runtime.

- Hub Thinking and advanced endpoint effort use labelled discrete sliders with keyboard and pointer input. Restoring
  settings preserves drafts without saving; dialect remains separate. Unconfigured framework requests resolve to Medium
  and explicit Off remains distinct from Minimal.

- `WorldSkillStoreProvider.ExportWorldSkillsAsync/ImportWorldSkillsAsync` give the project archive a skills part:
  every stored skill of a world with its revisions, and an import under the world's authoring limits that keeps the
  configured roles' host skills read-only and reports each record. The MCP server no longer lists tools held by
  agent-written skills.

- `WorldSkillStoreProvider.Apply` installs the read-only world catalog for the configured roles also when authoring
  starts disabled, so skills stored in earlier sessions stay readable after a restart with `Enabled = false`;
  enablement gates only `manage_skills` and its prompt line. Readers fall back to host skills once the provider is
  disposed, and `WorldSkillAuthoringOptions.MaxDescriptionCharacters` bounds catalog descriptions.

- The overlay sender exposes the existing usage tracker and request progress to Lua chats, with main-thread formatting,
  cached usage notifications, runtime tracker replacement and subscription cleanup. Shared chat cost text distinguishes
  estimates from unavailable pricing.

### License

- Everything after 7.56.0 is under the [PolyForm Noncommercial License 1.0.0](LICENSE.md) again
  (`PolyForm-Noncommercial-1.0.0` in all seven `package.json` files): non-commercial use is free, and commercial use by
  a company of any size or by a solo developer needs a commercial licence from neoxider@gmail.com. Releases 7.55.0 and
  7.56.0 were published under PolyForm Small Business 1.0.0 and keep it; earlier releases keep the license they were
  published under.

### Breaking

- **`CoreAISettingsAsset.maxConcurrentOrchestrations` defaults to 0, no cap (was 2).** The shipped
  `CoreAISettings`, `CoreAISettings 35b`, `CoreAISettings_OpusApi` and `QwenDemoSettings` assets are set to 0 too;
  the field accepts 0 and its tooltip says to set 1 for an endpoint that answers one request at a time (a
  one-slot local server). The live switch is the registered `AiOrchestrationQueueOptions.MaxConcurrent`. The
  Block World runs nesting 2 as an experiment (`BlockWorldDemoModule`, through `CoreAILifetimeScope.OrchestratorMode`).
- **The universal agent is `Agent` and the default sub-agent is `agent`.** The core CHANGELOG lists the whole rename
  (`Assets/CoreAI/CHANGELOG.md`, Unreleased, Breaking). For this package: `CoreAiDefaultSubAgents.CreateBuiltIn()`
  registers one sub-agent, `agent` (`CoreAiDefaultSubAgents.AgentId`, members `agent-1`, `agent-2`), a copy of the
  Agent over the Lua tools without the world save and load tools, with `CoreAiDefaultSubAgents.WorkerInstructions` in
  its request tail (`CreateAgentSpec`). The ids `worker` and `scripter` are not read, a scope without the Lua tools has
  no default sub-agent, and the legacy `builder` preset is gone (`CreateBuiltIn(includeLegacyBuilder)`,
  `SetLegacyBuilderEnabled`, `CreateWorkerSpec`, `CreateLegacyBuilderSpec`). `Add`/`Remove` change the set at runtime,
  and `DefaultSubAgentSpec` takes excluded tool names. The installer moved to `CoreAiDefaultSubAgentsInstaller.cs`.
- **Orchestrator mode is on by default.** `CoreAISettingsAsset.EnableOrchestratorMode` defaults to true (an asset
  that never serialized the field reads true) and a `CoreAILifetimeScope` without a settings asset turns it on; the
  runtime switch is `OrchestratorChatDriver.IsActive`.
- **The Agent's chat session persists and the T overlay without a role answers with the Agent when the Lua tools
  exist** (`DefaultChatRole.For`); `HubChatPage.DefaultRoleId` stays Agent and `CoreAiChatOptions.DefaultRoleId`
  stays SmartChat. See the core CHANGELOG.
- **The chat panel's send button stays a send button while a turn runs.** A separate Stop button (`coreai-chat-stop`,
  created beside `coreai-chat-send` when a custom UXML has none) and Esc stop the turn; Send and Enter during a turn
  send the line to the running turn (`LlmTurnInbox`), which reads it at its next step. With `EnableStopGeneration` off
  the Stop button stays hidden and sending still works.
- **The in-world chat overlay is on by default.** Every `CoreAILifetimeScope` shows it over the running game; T, Enter
  and `/` open its input while no CoreAI text field has focus. A host switches it off with `ChatOverlay.Enabled = false`
  (Inspector field `chatOverlay`).
- **The default look is on by default.** Every scene with a `CoreAILifetimeScope` gets tonemapping, bloom on bright
  surfaces, anti-aliasing, a procedural sky, a sky-only reflection probe, fog and shadow options. A host that owns its
  rendering sets `CoreAILifetimeScope.Look.Mode = LookMode.Off`.
- **New `CoreAISettingsAsset`s start with the universal prefix.** A freshly created asset carries the 4-rule
  `CRITICAL RULES FOR ALL AGENTS` block (`CoreAISettings.DefaultUniversalSystemPromptPrefix`), the same default as the
  portable core; existing assets keep the prefix they store.
- **String facades throw on failure.** String `CoreAi` calls and `CoreAiChatService.SendMessageSmartAsync` throw
  `LlmRequestFailedException` instead of returning failure text, and `OrchestrateAsync` no longer returns `null` for a
  blocked turn. The new `*ResultAsync` twins return the typed result instead.
- **Without `COREAI_LLM`, provider modes fail with `NotConfigured`** and one composition warning; the Offline mode keeps
  the offline client.
- **`CoreAiBackend` switches are session overrides.** They no longer write the serialized fields of
  `CoreAISettingsAsset`; `CoreAISettingsAsset.HasSessionOverrides` and `ClearSessionOverrides()` report and drop them.
  The Hub's Apply in ClientLimited and ServerManagedApi modes is a session override too.
- **Mirror wire handshake.** Admission messages carry protocol fields (`CoreAiMirrorProtocol.Version = 1`), and a peer
  of another version is refused with a reason on either side: clients and servers of 7.56.0 are refused by name. Host
  mode now serves the host's own local client as the host's Player; `CoreAiMirrorHostModePolicy.Refuse` keeps the old
  refusal.
- **Game-creation benchmark: suite version 2.0 → 2.1.** Only the G6 image-feedback twin changes (`camera_orbit`, a point
  target and `fov` on `camera_look`, the new camera tool descriptions); the text G6 and every other group are unchanged,
  so 2.0 scores stay comparable except a vision G6 score. `tools/benchmark_chart.py --carry-over 2.0` excludes and notes
  carried vision G6 results. A 2.0 run in progress cannot be resumed under 2.1.

### Deprecated

- `camera_tool` / `capture_camera` stay for one release as an alias of `camera_capture`, with the same name, parameters
  and summary.
- `CoreAISettingsAsset.EnableLuaOnWebGl` is obsolete and hidden: Lua runs on WebGL, and a game switches mods off by
  leaving the mods scope out.

### Added

- **`CoreAi.Agent`**, one front door to the player's agent from code (ask, stream, send, stop, session, mode,
  thinking, one-offs with `AgentAskOptions.UseSession = false`) over `CoreAiChatServiceAgentPort`; the core CHANGELOG
  has the members and rules.
- The agent role definition asset has a **Tool Mode** field (`AgentToolMode`) and a **Persist Chat Session** field
  (`persistChatSession`); the chat panel does not attach a second camera to a role whose tool mode sends no tools.
- The universal agent's live checklist, `UniversalAgentLiveChecklistPlayModeTests` (PlayMode, [Explicit], category
  `LiveLlm`); see the core CHANGELOG.
- **The Hub chat (F2) sends while the model works.** The line shows at once as the player's bubble and goes to the
  running turn's inbox; a line the answered turn never saw runs as a turn of its own afterwards, and after a stop the
  undelivered lines stay in the role's history. `CoreAiChatServiceTurnSender` passes the overlay's inbox to the
  orchestrator.
- `CoreAILifetimeScope.OrchestratorMode` (set before the scope builds) switches orchestrator mode on or off and picks
  its style and budgets for one scene; `OrchestratorModeChatPresenter` forwards tool names and outcomes to the
  sub-agents and runs their wake turns as overlay host turns. Hosts that already enable the mode now get Team style.
  `ORCHESTRATOR_MODE.md` is rewritten for both styles.
- WebGL: `CoreAiWebGlPersistence.IsFlushIdle`, `OtherPagesSharingStorage` and `GuardPageLeave` (the kept world's save
  state and leave guard use them). `RuntimeUiElement.TryMeasureText` measures a text element's text.
- **Chat overlay: stepping aside.** While another surface claims the chat (`IChatOverlaySurfaceSwitch`), the overlay's
  view is detached, no keys are read and its built-in commands are given back; the installer registers the switch and
  `ChatAgentTurns`. `RuntimeUiElement.FocusForTyping` focuses a field for typing and swallows the opening keystroke.
  `CHAT_OVERLAY.md` has the new section.
- **Chat overlay: the status line has a `--composing` state.** The view styles `AgentStatusKind.ComposingTool` with the
  class `coreai-chat-overlay__status--composing`; `CHAT_OVERLAY.md` describes the new status texts and the output count.
- **Hub Graphics page: the frame rate.** A "Performance" section at the top shows frames per second and the frame time,
  refreshed twice a second while the page is open, whoever owns rendering (also when the page says the game manages its
  graphics).
- **Test a server, use it, remember it.** `CoreAiBackend.CheckConnectionAsync` probes without changing settings;
  `ConnectHttpApiAsync` uses and remembers a successful legacy backend. F2 Current / Endpoints / Statistics now edit the
  endpoint registry with one Apply, provider-specific discovery, live Thinking/prices, and separate device-local
  Remember key / Forget controls. Selected endpoints restore keyless when no credential is available; only the real
  server can request a key. CoreAI/F2 chat usage lines expose runtime visibility/currency options and a replaceable
  snapshot/event service for host chat adapters; transient retry status and Stop cancellation use the shared retry
  owner.
- `CoreAiHubWindow.CaptureKeyboardWhileExpanded`, `IsCollapsed` and `HoldsKeyboard`. The offline Agent reply no
  longer names the Hub; a host sets its own second sentence for the session with
  `CoreAISettingsAsset.SetSessionModelSetupHint`.
- **Default look: the sky below the horizon and the fog follow the horizon haze** as the sun moves
  (`CoreAiLookProfile.SkyGroundFollowsHaze`, `FogFollowsHaze`). A fog that a world claimed through `Lighting.FogStart`,
  `FogEnd` or `FogColor` is left to that world.
- **Default look: horizon dome.** While fog is on, a dome in the fog colour covers the horizon round every camera
  (opaque below the horizon and just above it, gone ten degrees up), so the edge of a fogged world cannot be seen
  against the sky (`CoreAiLookProfile.HorizonFollowsFog`, on by default; one draw call, no shader variant). Whoever owns
  the fog sets the colour, the look's haze or a world's `Lighting.FogColor`.
- **Default look: twilight sky.** From a sun about ten degrees high to night the procedural sky thins to a blue-violet
  atmosphere, so dusk is dusky blue over the warm horizon instead of olive (`ProceduralSkyHaze.TwilightSky`,
  `CoreAiLookProfile.TwilightSky`, on by default). The day sky is unchanged.
- `RuntimeUiElement.ScrollOffset`, `SetScrollOffset(Vector2)` and `ScrollChanged` (raised by the player's wheel, drag or
  bar and by a clamp, never by the API's own write).
- **Default look.** Built at runtime from `CoreAiLookProfile` (`RegisterCoreAiLook`), with the URP parts in the optional
  `CoreAI.Look.Urp` assembly and every block replaceable. The Hub Graphics page (presets, switches, render scale, reset)
  stores its choices in `CoreAI/graphics-options.json`. The look appliers leave the ambient light alone while a system
  claims it through `LookAmbientOwnership`.
- **Runtime UI host.** `IRuntimeUiHost` / `RuntimeUiHost` builds UI Toolkit screens from UXML and USS text at run time
  (Editor, players, WebGL): `ReplaceUss` restyles in place, `ReplaceUxml` keeps values and handle state by element name;
  show and hide, sort order, a push/pop stack and owner-tagged destroy; a typed `RuntimeUiElement` API (text, value,
  visibility, classes, single styles, attributes, list items, z-order, click, value, submit, pointer and focus events)
  and markup-free `CreateElement`. `RuntimeUiElementFactory` and `RuntimeUiStyleApplier` apply pseudo-states on events
  with no per-frame work. The panel is created on demand with the shipped `CoreAiRuntimeUiTheme.tss`.
  `RuntimeUiInstaller.RegisterRuntimeUi` (configurable through `RuntimeUiOptions`, replaceable, can be switched off); up
  to 256 screens per host by default (`RuntimeUiHostOptions.MaxScreens`). The scope reports runtime UI text focus and
  hover under `coreai.runtime-ui`. See `Docs/RUNTIME_UI.md`.
- **In-world chat overlay.** A UI Toolkit feed, a one-line input and an agent status line over the running game, with no
  Hub required. Escape closes the input only, lines fade after 10 s and come back while the input is open, and the wheel
  scrolls while it is open. It sends through `CoreAiChatService`; `/model` uses the Hub Settings routing controller.
  `RegisterCoreAiChatOverlay(settings)` installs it, `IChatOverlayMessages` lets NPC speech and command replies post
  lines, and `IChatOverlayInputState` and `IChatOverlayOpenGate` connect it to the game's input focus.
  `CoreAiUiFocusInstaller` refuses the open keys while a CoreAI text field has focus (`UiFocusChatOverlayOpenGate`) and
  reports the open overlay as text focus (`ChatOverlayUiFocusReporter`, `coreai.chat-overlay`), so typing in it never
  reaches the game. See `Docs/CHAT_OVERLAY.md`.
- **Optional chat Markdown.** With `com.neoxider.markdownrenderer` 1.2.1 or later installed, `CoreAiChatPanel` and the
  Hub chat render assistant answers as Markdown (headings, lists, quotes, highlighted code blocks, pipe tables). While
  streaming, complete blocks render once and the open tail is throttled, and open markers and unterminated fences are
  never shown raw. Links are inert unless the host sets an `ICoreAiMarkdownLinkHandler`; images show as links;
  Ctrl/Cmd+C copies the original Markdown. `CoreAiMarkdownView` shows Markdown in any UI (plain words without the
  package), and `CoreAiChatPanel.BubbleRenderer` / `ICoreAiChatBubbleRenderer` replace what assistant bubbles show.
  Without the package nothing changes: the adapter `CoreAI.ChatMarkdown.Renderer` compiles only with
  `COREAI_HAS_MARKDOWN_RENDERER`; switch it off per panel (`BubbleRenderer = null`), per project
  (`COREAI_DISABLE_MARKDOWN_RENDERER`) or at run time (`CoreAiMarkdownRendererRegistry.Register(null)`). New menu
  **CoreAI > Setup > Modules > Markdown Renderer** (install the pinned 1.2.1, remove, status). See
  `Docs/CHAT_MARKDOWN.md`.
- **Camera tool v2.** `camera_orbit` (yaw, pitch and distance around an object or a point; remembers the last pivot), a
  point target (`targetX/Y/Z`) and `fov` on `camera_look`, and `free` in `camera_list`. A free agent camera is created
  on demand per role, never the player's camera, and can be switched off with `AgentCameraOptions.AllowFreeCamera`.
  Captures go through `ICameraFrameReadback`: `AsyncGpuCameraFrameReadback` by default, falling back to
  `SyncCameraFrameReadback` per capture (WebGL 2), with `CameraFrameReadbackResult` reporting the path and main-thread
  time. `AgentCameraOptions`, `IAgentCameraRig` / `AgentCameraRig`, `ICameraTargetResolver` /
  `SceneCameraTargetResolver` and `CameraPoseMath` are replaceable; `WorldCommandsInstaller` registers them (a block
  registered first is kept) and builds the camera service from them. `AgentCameraService` gains a four-argument
  constructor, `TryGetFreeCamera`, `IsFreeCamera` and `IDisposable`.
- **Typed results for the facades.** `CoreAi.AskResultAsync`, `SmartAskResultAsync` and `OrchestrateResultAsync` (with
  attachment overloads), `CoreAiChatService.SendMessageSmartResultAsync`,
  `CoreAiBackend.ApplyHttpApi(LlmExecutionMode, …)` and `CoreAiBackend.ClearSessionOverrides()`,
  `CoreAILlmModuleBuildGuard`. The Hub chat defaults to the Agent role when no chat config is wired
  (`HubChatPage.DefaultRoleId`). The setup menus live in the reference-free `CoreAI.Editor.Setup` assembly, with type
  forwarders.
- **The scope composes the new blocks.** `CoreAILifetimeScope` registers the UI focus contract, the runtime UI host, the
  in-world chat overlay, role definition assets (`roleDefinitions`, applied after the prompts manifest), decision models
  (the code-only `Decisions` property; no routes by default), NPC agents (`npcs`) and orchestrator mode
  (`CoreAISettingsAsset.EnableOrchestratorMode`, off; `SubAgents` and `DefaultSubAgents`), whose default builder and
  sub-agent copies read their tools from the tool profiles. A prompts manifest's roles are known roles, so they raise
  no unconfigured-role warning.
- `CoreAiChatPanel` and `CoreAiHubWindow` report their text focus and pointer hover to `ICoreAiUiFocus` (`SetUiFocus`,
  `CoreAiChatPanel.FindSceneUiFocus`).
- **Role definition assets.** `AgentRoleDefinitionAsset` and `AgentRoleDefinitionsInstaller`. `WorldCommandsInstaller`
  registers `world_command` and `camera` into the `world-builder` and `vision` tool profiles, and `get_inventory` into
  `inventory` when an inventory provider is registered.
- **Decision models in a scope.** `builder.RegisterCoreAiDecisions(settings)` registers the decision block (anything the
  host registers first wins); on WebGL it uses the UnityWebRequest transport and a player-loop clock.
  `CoreAiDecisionSettings.LocalLlamaServer()` routes every consumer to a local `llama-server` serving Liquid `d1-2B`.
  See `Docs/DECISION_MODELS_LOCAL_SETUP.md`.
- **NPCs in a scope.** `RegisterCoreAiNpcs` posts NPC lines in the in-world chat, draws UI Toolkit speech bubbles that
  grow as an answer streams in, and lets NPCs hear the player's chat before the player's agent does; it registers
  `NpcListenerPositionRelay` as `INpcListenerPosition`, so a mods world can attach the local character as the listener.
  `CoreAiNpcSettings.AiAddressAliases` (default `ai`) and `AddressAiByName` (the overlay's assistant speaker name)
  choose which lines always go to the player's AI instead of a villager. A scope without a model still speaks fallback
  lines.
- **Orchestrator mode in the chat.** The chat panel and the in-world overlay turn a chat turn into a lead turn that
  plans, declares and delegates (`CoreAiChatService.OrchestratorMode`, `OrchestratorModeChatPresenter`); the overlay
  shows the plan on its status line and one feed line per sub-agent task.
  `OrchestratorModeInstaller.RegisterOrchestratorMode` registers nothing while the mode is off. See
  `Docs/ORCHESTRATOR_MODE.md`.
- **MCP.** Brokered `list_autosaves`, `load_world` and `load_autosave` tools and `save_world` with host-admin authority;
  `initialize` returns `instructions`; DELETE `/mcp` ends a session; `screenshot` takes an optional `camera`;
  `ICancellableMainThreadDispatcher`. MCP `manage_mods` spends the shared Lua rate limit and forwards `folder` and
  `target`.
- **Mirror.** Per-connection inbound limits (`CoreAiMirrorInboundLimits`: 1,500 remotes per second, 1 MiB per second, 2
  s burst by default) with drop-and-count diagnostics; a call over the limit is answered with a failure and an oversize
  payload is dropped. A roster (`CoreAiRosterMessage`, `CoreAiMirrorSessionHost.Roster`, `MirrorNetworkBridge.Roster` /
  `RosterChanged`). A refused client is sent the refusal and dropped on a later frame (`ClientRefusal`, `ClientRefused`,
  `RefusalDropsPerformed`). A two-process kcp harness for `COREAI_MIRROR_HARNESS` builds (`CoreAI.Net.Mirror.Harness`).
- **Benchmark.** The window has a Display name column for targets, and the Models and History tabs list a run without a
  graded scenario as unranked instead of scoring it 0. `tools/benchmark_chart.py` ranks only full G1 to G8 runs (the G6
  image-feedback twin fills the G6 slot), prints the graded count next to every score, marks partial rows "not ranked",
  draws no bar for a dead route, and adds Graded and Like-for-like columns and `--ranked-only`.
- The `Resources/AgentSkills/RbxApi.txt` skill covers the default camera, the camera queries, `Ray`, the thumbsticks,
  the text-focus signals, `UxmlService`, Terrain and `AIService`.

### Changed

- **The bundled settings assets no longer cap a model request by total time.** `requestTimeoutSeconds` and
  `llmRequestTimeoutSeconds` are 0 in `CoreAISettings.asset`, `CoreAISettings 35b.asset`, the Opus API preset and the
  Qwen demo's settings (they were 120 to 240 s), so an answer that is still arriving - a local model that reasons for
  minutes - is never cut off. A request that has gone silent is still ended by the response wait
  (`llmResponseWaitTimeoutSeconds`, 180 s without a model delta; reasoning and tool deltas count). The code defaults
  were already 0; `QUICK_START.md`, `RUNTIME_BACKEND_SWITCHING.md`, `SHIPPING_PLAYER_MACHINES.md` and the G11 proxy's
  README say so now.
- Vision: the `camera_tool` / `capture_camera` alias is removed. `CoreAi.RegisterCameraVisionTool` registers the
  `camera` tool, `Infrastructure.World.CameraLlmTool` keeps its static helpers, and request allowlists that name the old
  tools reach `camera` / `camera_capture`. The camera function and parameter descriptions are shorter (1,352 to 1,017
  tokens).
- The default look scales its sky probe and the environment reflection intensity by
  `LookAmbientOwnership.SkyReflectionScale` and follows live changes.
- `CoreAiChatServiceTurnSender` passes `ChatOverlayTurnRequest.HistoryMode` on to the orchestrator.
- `Resources/AgentSkills/RbxApi.txt` is generated by `tools/generate_skills.py` from `skill-sources/RbxApi` and is never
  edited by hand.
- World and component commands and the Hub chat page destroy objects with `DestroyImmediate` outside Play Mode instead
  of logging an error from `Destroy`.
- The chat panel and the Hub ignore their polled hotkeys while another CoreAI surface is typing.
- The chat panel attaches a camera image only when `IsVisionEnabled()` allows it.
- `camera_look` and `camera_orbit` with an empty camera name move the agent's own or free camera instead of refusing
  (`main` and unmarked cameras are still refused, and a refusal names the next step); an empty-name capture uses the
  free camera once the agent has moved it; object targets aim at the centre of the rendered bounds; cancellation
  propagates as `OperationCanceledException`.
- `LlmErrorCode.NotConfigured` has a player-facing phrase, and an `LlmRequestFailedException` is presented from its
  typed failure in the player line and the log line.
- In Offline mode the Agent role answers with one sentence a player can act on
  (`OfflineLlmClient.OfflineAgentReply`) instead of a fenced Lua stub: the Agent answers the in-world chat,
  and the stub was what a player read when no model was set up.

### Fixed

- **Russian text is drawn in a WebGL player.** No panel named a font, so text used Unity's built-in font, which borrows
  the letters it lacks from the system's fonts; a browser page has none, and Cyrillic came out blank in the chat, the
  Hub and every other panel. The package now bundles Liberation Sans (Latin, Cyrillic, Greek; 350 KB, SIL Open Font
  License, in `Resources/CoreAI/Fonts`) and `CoreAiPanelFonts` gives it to every panel CoreAI sets up, as the default
  font and as the fallback for missing letters: the chat overlay, `CoreAiChatPanel`, the Hub window, the runtime UI
  surface (the interface mods build), NPC speech bubbles and the play world's Hub hint. A panel that already has text
  settings keeps them. Not covered: the model download overlay, and scripts outside the font (Chinese, Japanese, Korean,
  Arabic, emoji).
- **Chat overlay: the text caret is visible.** The default style left the theme's dark caret on the dark input field, so
  the player could not see where they were typing; the caret is white now and a selection is a translucent white
  (`CoreAiChatOverlayView`, default style only).
- **Chat overlay: the key that opened the input no longer lands in the field on another keyboard layout.** The opening
  keystroke was recognised by its Latin character, so on a Russian layout T typed a Cyrillic letter into the field (and
  `/` a full stop after the command prefix); Enter then sent that letter to the agent although the field looked empty.
  The first character after the opening key is now swallowed whatever the layout made of it
  (`CoreAiChatOverlayView.SuppressOpeningKey`).
- LLM: a stream cut after tool calls already ran ends with the category of the failure (`LlmStreamChunk.ErrorCode`, for
  example `Timeout` when the request deadline fired), so the player reads "The assistant took too long to answer"
  instead of "The assistant is unavailable right now". The executed calls on that chunk still stop a retry or a fallback
  from running them again.
- `CoreAiBackend.ListModelsAsync` (the Hub's Fetch models) used `System.Net.Http.HttpClient`, which a WebGL player
  cannot use; it goes through `UnityWebRequest` now and reports failures in the connection check's words.
- The Hub's embedded chat left its input reported as typing or hovered after a tab change or a closed Hub, so a game's
  input stayed captured. The embedded `CoreAiChatPanel` clears its focus report when its host detaches, and
  `CoreAiHubWindow` blurs a focused field in its content before a page switch, a collapse or a disable.
- **WebGL/IL2CPP: the in-world chat did not appear in a player built from the current tree.** The container did not see
  `[Inject]` on the audit writer's default constructor in the player, asked for a `string`, and the failed build
  callback stopped every callback after it. `AuditLogWriter`, `LlmAuditInterceptor` and `ToolCallAuditInterceptor` are
  now registered through factories (`AuditLogInstaller`), as `IAiGameCommandSink` already was.
- AI vision frames are rendered through an HDR target, so a captured frame shows bloom and other HDR effects as the
  screen does instead of clamping at 8 bits.
- The benchmark gives the model no free agent camera unless a scenario asks for one
  (`BenchmarkEnvironment.CameraTool(roleId, allowFreeCamera)`), and every camera service is disposed with its scenario.
- MCP: `notifications/cancelled` cancels the named `tools/call`, and a call still queued for the game thread is
  withdrawn and never runs; `initialize` echoes a supported requested protocol version (2025-11-25, 2025-06-18), the
  `MCP-Protocol-Version` header accepts 2025-11-25 and the unsupported-version error lists the negotiated versions;
  sessions expire one hour after their last use, with least-recently-used eviction; after a scene load the server
  withdraws the destroyed scope's tools and rebuilds them from the next scope; `screenshot` uses the shared pooled
  capture; `McpHttpServer.Start()` refuses on WebGL with `PlatformNotSupportedException`.
- The in-world chat overlay shows answer and NPC lines as plain text instead of raw `**`, backticks and `#`.
- A scope disposed outside Play Mode destroys the prefab registry it created with `DestroyImmediate` instead of logging
  an error.

### Upgrade notes

- Install VContainer 1.19.0, the version the packages are built against (`Packages/manifest.json`); the dependency
  installer (`CoreAIDependencyInstaller`) and `INSTALL.md` name it too (they named 1.17.0 before).
- The default look's procedural sky uses the built-in `Skybox/Procedural` shader. A player build that strips it keeps
  the scene's own skybox and logs one warning; add the shader to **Project Settings > Graphics > Always Included
  Shaders** or assign a skybox material on the look profile.

## [7.56.0] - 2026-10-28

Released on `main` with tag `v7.56.0`. Full EditMode 8,307: 8,292 passed / 0 failed / 15 skipped; hermetic PlayMode 395:
391 passed / 0 failed / 4 skipped. The real-provider (OpenRouter `:free`) demo cases did not run: every request was
refused with HTTP 401 because the local test key is not an OpenRouter key. They stay open in
the [verification report](../../dev-docs/completion-2026-10-27/FINAL_VERIFICATION.md) together with the manual
input/visual and player/IL2CPP/browser/device gates.

### Added

- `CoreAiStorageRoot` is the single root every default CoreAI file store resolves from: agent memory, conversation
  summaries, token calibration, `llm-endpoints.json`, Lua script and data-overlay versions, skills, the audit log and
  the world snapshot (and, in the Mods package, mod state, mod sources, world packages and the Lua log). The default is
  still `Application.persistentDataPath`; `CoreAiStorageRoot.Override(absoluteDirectory)` moves every store at once for
  a host (scopes nest and restore in any order), and `CoreAiStorageRoot.Combine(...)` builds paths under it while
  rejecting rooted and traversal segments. Stores resolve the root once, at construction; explicit constructor paths
  still win. See the Developer Guide, section 6.2.
- `WorldCommandsInstaller.RegisterWorldCommands(registry, allowedLuaScenes, worldStateSnapshotPath)` selects the
  `WorldStateManager` snapshot file without replacing the registration; the path is validated at registration and `null`
  keeps the default. The published overload is unchanged. `WorldStateManager.DefaultSaveFilePath()` reports the default.

### Fixed

- Tests no longer touch the developer's saves. Every EditMode and PlayMode run redirects the storage root to a fresh
  `%TEMP%/cai-ts-<id>` directory (`CoreAiTestStorageRootRunCallback`, a Test Framework run callback) and deletes it
  afterwards, so scene tests and production scopes built by tests cannot write into `persistentDataPath`. A full
  EditMode run had deleted five world autosaves there, and the hermetic PlayMode gate had overwritten the world
  snapshot, appended to the audit log and seeded sample mods. A guard test fails when code outside the provider reads
  the engine data path.
- Endpoint registry updates and removals cancel a superseded activation after the mutation lock exits; a throwing host
  cancellation callback no longer aborts the operation, leaves a removed endpoint registered or skips its owned-host
  release.
- Regression coverage for the Hub's Escape consumption through the real root key handler, the agent-memory read
  migration's persistence confirmation and the Mods-chat manager repainting rows after runtime source events (now a
  hermetic PlayMode test of the real scene).
- The live published-demo UI-turn helper ends a turn when the demo's action is re-enabled and reports the demo's own
  failure line, so a provider error (401, 429, empty reply) fails in seconds instead of as a 100-second timeout.
- Two explicit editor-side checks, selected by name: `MiniRpgMovementInputPlayModeTests` walks the MiniRpg player
  through the scene's own controller with a virtual Input System keyboard, and `ProceduralMaterialsCapturePlayModeTests`
  renders every view and material of the showcase to PNG files in `COREAI_VISUAL_CAPTURE_DIR` for review.

## [7.55.0] - 2026-10-28

Released on `main` with tag `v7.55.0`.
The [verification report](../../dev-docs/completion-2026-10-27/FINAL_VERIFICATION.md) lists the saved receipts and the
gates still open at release: the three failed real-provider (OpenRouter) demo cases, manual editor
input/movement/material-visual checks, and player/IL2CPP/browser/device runs.

### License

- Releases from 7.55.0 on are under the [PolyForm Small Business License 1.0.0](LICENSE.md), replacing PolyForm
  Noncommercial 1.0.0; the same applies to the Mods, Hub, MCP, Mirror and Benchmark packages. Personal and
  non-commercial use and use by small businesses (fewer than 100 people and under 1,000,000 USD (2019) revenue in the
  prior tax year) are free; larger companies need a commercial licence from neoxider@gmail.com. Earlier releases keep
  the license they were published under. Every package folder now ships its own `LICENSE.md`, and the gateway client
  documentation no longer carries the superseded CoreAiPro notice.

### Fixed

- Per-request execution and memory context survive queued work and role bindings; restored facade overloads preserve
  existing callers and raw tool traces remain correlated when presentation is trimmed.
- Hub setup includes optional world/mod binders before prefab persistence. Settings presentation changes no longer
  invalidate unrelated save receipts, and Escape is consumed only when the active page handles it.
- Endpoint registry cleanup schedules every owned release even when an activation cancellation callback throws; callback
  work runs outside the registry mutation lock.
- Runtime editor selections, native closer input, document transitions and Lua lexical editing policies retain
  source/caret fidelity. Grouped Mods pages forward transient Escape dismissal before collapsing the Hub.
- Qwen demo readiness follows the selected provider: configured HTTP scopes do not wait for a native host, while
  local-model platform and startup checks remain explicit.
- Benchmark hero banner fits long local model labels on one line instead of wrapping mid-word; the width budget is
  shared by `FitHeroTitle` and covered by a regression test.
- Test isolation: the orchestrator file-history, audit-writer, world-state PlayMode and persisted chat-history fixtures
  write only below GUID-owned temporary directories and dispose their stores, so they no longer read, back up or
  overwrite the developer's own `persistentDataPath` saves. An earlier live run overwrote the default
  `world_state.json`; its previous bytes were not recovered.

### Added

- `WorldStateManager` accepts an absolute snapshot file through a four-argument constructor; restore, auto-save,
  quit-save and reset all use it and `SaveFilePath` reports it. Relative paths, `.`/`..` segments and paths without a
  file name are rejected at construction.
- Scope-owned Gateway Client composition and pre-build world-package store configuration use the existing portable
  framework contracts.
- Seventeen explicit published-scene API cases and a real model-authored Lua create/edit scenario support isolated
  OpenRouter acceptance without changing project credentials or user saves. Manual input/visual and player gates remain
  separately reported.
- Hero retake tooling: `CaptureSavedCastlePrefab_ForReport` accepts the banner header, stats and caption from a UTF-8
  text file (`COREAI_BENCHMARK_RECAPTURE_TEXT_FILE`), and the new explicit `CaptureSavedCastleReplay_ForReport`
  re-renders a hero by replaying the recorded `_g6_replay.lua` (`COREAI_BENCHMARK_RECAPTURE_LUA`) so runtime textures
  are regenerated without contacting the model.
- Benchmark PlayMode runner records provider/tool inactivity on live scenario deadlines and treats gaps of at least
  `COREAI_BENCHMARK_PROVIDER_STALL_SECONDS` (default 120) as retryable Environment stalls.

## [7.54.0] - 2026-10-25

[Acceptance evidence](../../dev-docs/fix-wave-2026-10-24/README.md) records root-accepted source joins, Windows EditMode
7,917 Passed/0 Failed/13 Skipped and final hermetic Windows PlayMode 386 Passed/0 Failed/2 batch EndOfFrame skips, plus
portable/Node/metadata receipts. Publication uses the Git tag
and [GitHub release](https://github.com/NeoXider/CoreAI/releases/tag/v7.54.0). Exact environmental exceptions, earlier
raw negatives and unrun platforms remain explicit.

### Fixed

- Chat/facade/history/clear/stop paths consume admitted actor context and frozen memory scope. Actor/session stop
  preserves independent logical scopes; factory resolution tracks service lifetime without binding future operations.
  Hosts retain account and view policy.
- Explicit facade resolvers stay authoritative; automatic caches follow live scope/container replacement. New play
  generations retire static subscribers/history. Idle-progress attribution matches admitted actor/trace/role and
  streaming requests capture admission state.
- Optional immutable world-operation results distinguish local failure/cancellation from automatic persistence arming;
  legacy managers remain unconfirmed. Default shared world capture/storage is a local preset requiring host composition
  for independent worlds.
- World/component preflight rejects missing parents/cycles and invalid or excessive LineRenderer counts before effects,
  and preserves cancellation. The default position limit4096 is configurable.
- Editor setup uses package-aware lookup; StreamingAssets recovery preserves intent and conflicting bytes. Root's
  index-only Standalone opt-in correction removes unintended Mirror/version/Edgegap defines while preserving intended
  framework/DoTween symbols; temporary Editor vendor symbols/generated migrations do not ship.
- HTTP/SSE adapters retain failure/effect metadata, bind one effective tool list and release one lease per admitted
  operation. Registry admission refuses retired generations; bounded WebGL bridge queues abort overflow explicitly. Node
  success does not establish player ABI/browser throughput.
- Audit logging bounds main-thread diagnostics, coordinates canonical paths and retention, and rolls back or quarantines
  partial append failures. Cross-process/folder ownership remains host-managed.
- Hub owns page/registry/adapter lifetimes, stale-result fencing, draft conflicts, optional strict-save outcomes and
  keyboard reopening. Manual EditMode panel owners now clean their actual lifecycle subscriptions without static resets
  or baseline masking.
- MCP preserves argument strings/failure envelopes and host-generation lifetime. Mirror isolates lifecycle/completion
  faults so offline world teardown completes; real-socket/room/load validation remains separate.
- Benchmark helpers preserve required artifacts and SVG fallback, response-evidence isolation and client-turn timing.
  Replay and G6 fixtures retain exact evidence, original sixty-part geometry, thresholds and negative controls. No
  benchmark failure was turned into an environmental exclusion.

### Documentation and verification

- Added [generic multiplayer-session guidance](../../Docs/CoreAI/MULTIPLAYER_SESSIONS.md), including supplied context on
  later operations after factory resolution and role sharing across players.
- Portable Core 2,850 Passed/3 NotExecuted, Lua1,932 Passed/41 NotExecuted and analyzer 8 Passed; persistence Node9 PASS
  checks, SSE ALL PASS, lockstep and tracked-text opt-in passed. Included Editor GPU 10/10, offline Mirror 229/229 with
  NET001 17/17, and PlayMode G6 34/34 are subsets, not additive totals.
- Two exact EditMode and two PlayMode environmental exceptions remain in the ledger: missing historical owner data and
  the vendor FullAccess TMP constructor. Intentionally live benchmarks/recapture are outside the hermetic selection.
  Earlier Windows runs were mixed and contacted local MiniCPM for structural cost observations; no model-quality
  acceptance is inferred.
- The earlier16.295306-second cancellation watchdog timeout is unreproduced; later focused1.065373-second and final
  full0.214230-second passes do not establish a product/root-cause fix. Phase observability and unchanged
  budget/watchdog/assertions remain. Built-player/IL2CPP/browser
  durability/device/real-network/load/performance/live-quality gates require separate evidence.

## [7.53.0] - 2026-10-16

### Added

- Scenario-level Game-Creation resume through CLI/env and the benchmark window, including legacy finished-report
  Environment repair, target filtering, timestamped backups and merged report/INDEX regeneration.
- G6 material deduplication, run-scoped prefab links and explicit GUID-preserving publishing into the trackable
  Published layout.

### Fixed

- Legacy repair preserves exact timestamps, kept result and trace text, original Markdown evidence, row order and
  unchanged summary precision; repeated repairs are idempotent and missing evidence fails clearly. Completed deferred
  targets need no credentials. Publishing changes only recorded path strings.
- Benchmark asset HTTP and LLMUnity clients honor unlimited total timeout and pin their own response wait to 180 seconds
  without changing project settings; continuation silence is classified as Environment, and free builds are rerun only
  by resume without replaying in place.
- Window resume reapplies manifest targets, restores process environment after completion, explains missing literal
  keys, permits retry-count changes and backs up every overwritten artifact.
- Castle publishing is recoverable/idempotent with JSON and Markdown backups, a nonzero CLI failure code and tracked
  Published guidance; target-label folders and persisted runtime textures preserve saved visuals without full Play Mode
  asset refreshes.

- Benchmark clients no longer impose a hidden 300 s total request limit; only the response wait applies, and each
  scenario keeps its own time budget.
- Benchmark grading recognizes typed total-request deadlines on live provider streams as Model failures without retries;
  response-wait and transport timeouts remain Environment failures.

## [7.52.0] - 2026-10-15

### Added

- Response wait on the settings asset and on runtime endpoints (default 180 seconds, 0 disables), passed
  through HTTP profiles, route snapshots and managed wrappers.
- Benchmark window: an optional Temperature per target row (empty = provider default), saved with the
  other non-secret row fields.
- Captured-request regressions: classic and multi-target benchmark clients send no temperature, and the
  MiniCPM-V 4.7 sampling fields reach the wire unchanged through `extraBody`.

### Changed

- The total LLM/HTTP request timeout defaults to 0 (unlimited); values saved in existing assets are kept.
- The default output cap is 262144 tokens, sent only when the override is enabled or a value is set.
- Benchmark HTTP clients leave the temperature unset unless a target supplies one (0.1 was forced before).

### Fixed

- Endpoint timeout overrides survive HTTP profiles, snapshots, endpoint construction and managed wrappers.
- Benchmark grading: a scenario deadline on an accepted provider stream is a Model failure graded on the
  work executed (0 when nothing ran), with no automatic replay. Connection, provider HTTP and transport
  failures stay Environment failures with retries.
- An EditMode SSE test no longer blocks the editor thread while a retry backoff waits for the editor tick,
  which hung the whole EditMode run.

## [7.51.0] - 2026-10-15

Benchmark suite 2.0 (extreme tier, G6 geometry grading, hardened graders, parallel multi-model runs) is described
in the `com.neoxider.coreai` changelog; the Unity layer adds the launcher, window and test-endpoint support below.

### Added

- **Primary and fallback reasoning settings.** `CoreAISettingsAsset` serializes independent typed
  reasoning effort/dialect fields for both endpoints, exposes them in the settings inspector, and
  preserves them through presets and conversion. Default/Auto keep existing assets' reasoning bytes.
  The Hub endpoint editor exposes reasoning effort/dialect, nullable temperature, and output-cap controls.
- **Runtime endpoint request shaping.** `LlmEndpointClientFactory` transfers descriptor temperature,
  max-token override, reasoning effort/dialect, legacy thinking controls, and provider body JSON to
  HTTP options. LLMUnity uses its own descriptor values, with Auto resolving to QwenTemplate.
  Route snapshots include the selected profile's `MaxOutputTokens`; tracked and activating clients
  forward effective-settings resolution without starting activation for a settings query.
- **Parallel targets in the benchmark window.** The Run tab has a **Parallel targets (multi-model run)** foldout:
  rows of label, model, base URL and API key (or `env:VAR`), an import box for the compact or JSON list, and a
  **Parallel (0 = all)** cap. With at least one enabled row, **Run** benchmarks every target at once; each target
  gets its own progress row and **Stop** button, and its partial report is still saved. Literal keys stay in the
  editor session (`SessionState`); saved rows keep only `env:` references. The Compare tab also writes
  `COMPARISON_groups.svg` and `COMPARISON_extreme.svg`.
- **Multi-target batchmode.** `GameCreationBenchmarkLauncher.RunFromCli` reads `-coreAiBenchmarkTargets` and
  `-coreAiBenchmarkParallel` (or `COREAI_BENCHMARK_TARGETS` / `COREAI_BENCHMARK_PARALLEL`), validates the list
  first and exits with code 2 when it is invalid. Deleting a run removes only its own files, even when several
  targets share the run id. The launcher watchdog is 6 h 10 min, above the suite's new 6-hour NUnit timeout.
- **Explicit test endpoints.** `PlayModeProductionLikeLlmFactory.TryCreateForEndpoint` and
  `PlayModeOpenAiTestConfig.ResolveForEndpoint` build a client for one base URL, model and key. The configured test
  key and provider body are reused only when the endpoint is the configured base URL.
- **`tools/benchmark_chart.py` charts suite 2.0.** Leaderboard SVG and Markdown rows show the extreme score (a diamond
  on the suite bar, an Extreme column in the group heatmap, Extreme and Regular table columns) when the reports carry
  the `extreme` flag; suite 1.15 charts reproduce the published numbers.

### Changed

- **Presets preserve request configuration.** `ConfigureHttpApi`, `ConfigureClientOwnedApi`,
  `ConfigureClientLimited`, and `ConfigureServerManagedApi` keep current temperature, timeout, output
  cap, and temperature override when nullable arguments are omitted. Positive explicit max tokens
  enable the cap; zero disables it. `ApplyServerManagedApi` retains the temperature override flag.
  `CoreAiBackend` and `LlmPipelineInstaller` forward primary/secondary reasoning and nullable overrides.
- **Concurrency follows configuration.** `MaxConcurrentOrchestrations` is honoured, including 1 and 2,
  without a minimum of 4. Legacy LLMUnity native prompt concurrency uses `LlmUnityMaxConcurrentChats`;
  named local endpoints retain their own `ParallelSlots`.

### Fixed

- **Stopping an agent includes actor-context chat turns.** `CoreAi.StopAgent(roleId)` and
  `CoreAiChatService.StopAgent(roleId)` cancel the role's queued and running chat turns across actor scopes.
- **Audit log persistence retains the role.** Written entries preserve `Role` for later filtering and review.
- **Scene validation reads the actual settings reference.** `CoreAIBuildMenu.ValidateScene` checks the
  real settings field and accepts the supported assigned-asset or Resources configuration.
- **NuGet bootstrap installs the compatible MEAI version.** `Microsoft.Extensions.AI` is pinned to
  `9.10.2`, matching the Unity package configuration.
- **Settings reset restores fresh-asset defaults.** The custom inspector resets serialized settings
  from a fresh asset rather than retaining stale backend and request configuration.
- **World primitive permissions survive options application.** `CoreAISettingsAsset.ApplyOptions`
  copies `CoreAISettingsOptions.AllowWorldPrimitives` into the asset's world options.
- **Tool settings are exposed and documented correctly.** The custom inspector exposes the global
  tool-roundtrip cap beside tool retry limits and the LLMUnity tool channel beside chat settings.
  Retry documentation points to injected settings and `SetMaxToolCallRoundtrips`; tool descriptions and
  tooltips reflect the runtime behavior, including capability probing for HTTP tool channels.
- **Fallback requests use their own provider controls.** The secondary adapter uses its own reasoning
  effort, dialect, mode, thinking budget, and `ExtraBodyJson` instead of inheriting primary-provider fields.
- **Runtime endpoint timeout zero preserves the HTTP budget.** A non-positive orchestration timeout
  no longer becomes a one-second HTTP timeout; named endpoints use the configured HTTP timeout,
  capped only by a positive rounded-up orchestration ceiling.
- **Hub edits preserve hidden endpoint fields.** Editing clones and merges the existing descriptor
  instead of rebuilding it from only visible inputs, preserving provider body, tool channel, and other
  endpoint configuration. Empty HTTP models fail validation instead of becoming `default` or `local`.
- **Streaming honours response limits and request settings.** `MaxResponseChars` caps visible output
  on the streaming path as well as completion calls. Both paths carry per-call/per-agent reasoning,
  temperature, output caps, and sampling settings; telemetry reports effective settings and reasoning tokens.
- **Settings guidance matches runtime behavior.** Tool concurrency lists all seven serialized mutating
  built-ins, same-origin credentials documentation reflects the browser transport, rolled-summary zero
  means no explicit cap within the request budget, and unlimited built-in tool-loop roles include Builder.

### Docs

- The benchmark README, `BENCHMARK_DESIGN.md` and the leaderboard describe suite 2.0: the extreme tier and its
  scenarios, G6 geometry grading, the per-group loophole fixes, tier scores in reports, the new model card and
  comparison charts, parallel runs and their environment variables. The leaderboard lists v2.0 as current (results
  pending), v1.16 as unpublished and v1.15 as historical. The v1.16 changes, previously folded into the v1.15 note,
  have their own note.

## [7.50.2] - 2026-10-15

Version aligned with `com.neoxider.coreai` 7.50.2 (`AgentSessionInspector` and structured retry carry the whole
request — a core change). The Unity layer adds only the EditMode tests that pin it: `AgentSessionInspectorEditModeTests`
(request-scoped fields reach the runtime-context provider, request-scoped system prompt, reflection guard over
`AiTaskRequest.Clone()`) and `AiOrchestratorHistoryEditModeTests` (structured retry keeps actor, caps and cancellation
tokens, re-hashes the audit prompt).

## [7.50.1] - 2026-10-14

Version aligned with `com.neoxider.coreai` 7.50.1 (tool-contract, memory-hint and memory-tool prompt wording — a core
change). The one Unity-layer change of its own follows that wording.

### Fixed

- **Streaming fallback prompts follow the tool contract.** `MeaiLlmClient` no longer carries its own copies of the
  two fallback prompts. It reads the core `ToolLoopFallbackPrompts`, as `SmartToolCallingChatClient` does: the nudge
  after an empty response that followed a successful tool call ("reply with a short summary") now says "reply briefly
  to the user; do not claim results the tools did not return". The final tools-disabled turn ("Summarize in plain
  text what you accomplished …") now asks for a status report from the real tool results. When these turns run is
  unchanged. `MeaiStreamingToolCallEditModeTests` pins the request each one sends, and `DEVELOPER_GUIDE.md` and
  `TOOL_CALL_SPEC.md` quote the new final-turn wording.

## [7.50.0] - 2026-10-14

### Changed

- **Default feed policy is `ChatScrollAnchor.KeepPosition` (was `Bottom`).** Assistant content never moves the view,
  even for a reader standing at the bottom — the messenger pattern. The reader's own message, the jump-to-latest
  button and history restore still go to the bottom. Hosts that relied on the old default set `scrollAnchor` in the
  inspector or override `ScrollAnchor`. **A host UXML without the `coreai-chat-scroll-to-latest` button** has no
  other sign that an answer arrived below the edge: the panel logs one warning at bind — add the button and badge (see
  `CoreAiChat.uxml`) or choose `FollowIfAtBottom`.

### Added

- **Built-in jump-to-latest button and unread badge** — `CoreAiChatScrollToLatest` (+ `CoreAiChatUnreadCounter`).
  The button (`coreai-chat-scroll-to-latest`) is shown while the reader is away from the bottom; the badge
  (`coreai-chat-unread-count`) counts assistant messages that arrived meanwhile (restored history and the reader's
  own messages never count). Opt-in by markup: the default `CoreAiChat.uxml` has both; a host UXML without the button
  has none. Hooks: `ApplyScrollToLatestVisibility` (own show/hide animation), `OnScrollToLatestRequested`,
  `NoteAssistantContentArrived` (host-added cards count as unread), `IsRestoringHistory` (host-rendered history is
  not unread), `UnreadMessageCount`.

### Fixed

- **A reader's scroll is never undone by a snap in flight.** Every value the panel sets itself is remembered, so a
  scroller change that matches none of them is the reader's (`ClassifyFeedScroll`). Scrolling away from the bottom
  drops the follow flag and the settle tail of `ScrollToBottom`, and suspends turn anchors and reveals (every policy
  except `Bottom`) until the reader's next own action — a sent message, the jump-to-latest button or returning to
  the bottom. Before, the follow flag was only refreshed when a row was appended, so a card rebuild after the reader
  had scrolled up dragged the feed down. Covered on a live laid-out feed by
  `CoreAiChatFeedScrollBehaviourEditModeTests`.
- Standing at the bottom always releases the reader's hold, even when the reader returns exactly onto a bottom
  value the panel set earlier (`ClassifyFeedScroll` checks the bottom before the ring of programmatic values).
- The jump-to-latest button survives a host that takes the chat tree out of its panel and re-inserts the same tree
  without `BindUI` (a tab switch): the detached tree is no longer forgotten, only left untouched until it returns.
- `MeaiOpenAiChatClientHttpEditModeTests`: two SSE fixtures lacked a terminal frame and failed since 7.49.0 made an
  unterminated stream an error; they now end with `data: [DONE]`.

## [7.49.0] - 2026-10-02

### Added

- `LlmStreamChunk.GenerationInProgress` carries a safe waiting-status signal from the backend. It contains no private
  reasoning and is separate from visible text, first-content notification and persisted chat history.

### Fixed

- The MEAI adapter preserves processing-only progress while SSE errors and missing terminal frames remain failures.
  Server-managed HTTP requests use the configured request timeout.

## [7.48.0] - 2026-09-30

### Breaking

- **`CoreAi.OnToolExecuted` result type.** `result` is an `LlmToolImageResult` for `camera_capture` / `screenshot` /
  `capture_camera`, not the JSON string with a `dataUrl`; the data-URL helpers only understand legacy JSON strings.
- **Scene camera JSON.** The `capture_camera` summary has no `dataUri` any more; it adds `format`, `sizeBytes` and
  `imageAttached`.
- **Default size.** `Texture2D` / `Sprite` / `RenderTexture` `.ToAiAttachment()` downscale to a long edge of 1024
  (`maxSide: 0` keeps the native size).
- **Source break.** `CoreAi.AskAsync(msg, null)` (also `StreamAsync`, `StreamChunksAsync`, `SmartAskAsync`) and
  `AskWithImageFollowUpAsync(msg, null)` are CS0121-ambiguous: omit the argument or cast the null.

### Fixed

- **Image-only chat messages** no longer carry `Microsoft.Extensions.AI.DataContent` as a text part (see the CoreAI
  entry); verified in the WebGL player with Space Bunny.
- **Live PlayMode tests cancel an in-flight model request when the Unity Test Framework aborts at `[Timeout]`.**
  The cancel-on-timeout path could not run: several fixtures had no `[Timeout]`, so the framework's 180 s default
  fired before their own 180-245 s waits, and nothing cancelled the abandoned request, which then ran into the next
  test. `LiveTestRequestScope` owns each test's cancellation sources, `[UnityTearDown]` cancels them and every wait is
  capped to the time left in the test's budget. The Streaming fixtures get an explicit 600 s and the combined memory
  write/append/clear test 900 s. The isolation is client-side: a serial CLI bridge may still finish an abandoned turn.
- **`TwoHttpAgents_IndependentStores_RunConcurrently` proves isolation.** It compared two separate store instances,
  which cannot fail. Each agent must now answer its own word without the other's, each store must hold only its own
  turn, and a shared in-flight counter over both clients must peak at 2 (client-side concurrency; a serial provider
  may still process the turns one after the other).
- **Live tests assert the model result again.** The Programmer Tetris/FixMod, castle showcase and AINpc tools tests
  had lost `LastResult.Ok`; only an empty final text (`LlmErrorCode.EmptyResponse`) is tolerated now, HTTP 5xx and
  timeouts fail.
- **`TestAgentSetupHttpRoutingPlayModeTests` pins its own HTTP settings** instead of passing only because the
  committed settings asset selects HTTP; `COREAI_PLAYMODE_LLM_BACKEND` never selected the `TestAgentSetup` backend.
- **An attachment was silently dropped from an image-only turn that had chat history** (`MeaiLlmClient`
  `BuildMeaiChatMessages`).
- **Live gates no longer pass on a missing completion.** The Programmer, castle-showcase and AINpc gates required only
  that a captured result was not an error; a client that threw (the orchestrator swallows it) passed. They now require a
  captured completion and report the exception.
- **`capture_camera` never showed the model the picture**: it put base64 into the tool text, which was never lifted and
  was
  cut to `MaxToolResultChars`. It returns an `LlmToolImageResult` and is lifted automatically with the camera prompt.
- **Chat panel external submit accepts an image-only or file-only message** (blank text plus at least one attachment);
  the
  bubble shows the `[attachment: ...]` line and `OnMessageSending` is skipped. It used to return `EmptyInput`.
- A camera with Depth/Nothing clear flags no longer renders over stale pooled-texture content, and a native-size capture
  above 4 megapixels no longer pins its readback texture.
- Live PlayMode fixtures no longer dispose their LLM handle, `TestAgentSetup`, settings assets, harness setups, camera
  rigs,
  subscriptions or the chat-demo `LifetimeScope.Enqueue` installer in a test-body `finally`/`using` (the Unity Test
  Framework never runs those on a `[Timeout]` abort); everything is released in `[UnityTearDown]` after
  `CancelAllAndDrain`. `TestAgentSetupHttpRoutingPlayModeTests` restores the settings instance and `COREAI_TEST_*`
  variables there too. The real-model chat demo test caps both Stop-settle waits by the test budget (5 s floor).
  `LiveTestRequestScope.Cap` is never negative.

### Changed

- Live attachment tests allow 4096 output tokens (was 256) so reasoning models do not run out of budget before they
  answer.
- `camera_capture` / `screenshot` return the frame as an `LlmToolImageResult` (no base64 in the tool JSON; the tool text
  and the event `ResultJson` are the same as the old lifted form). `AgentCameraService` and the World `CameraLlmTool`
  reuse pooled render targets instead of a new `RenderTexture` + `Texture2D` per capture.
- Every live PlayMode fixture in LlmVerification and Scenarios (35 of them) takes its cancellation, request tracking and
  budget from `LiveTestRequestScope` (now in `Shared/PlayModeTestAwait.cs`, `Track` + `CancelAllAndDrain`), with a
  `[Timeout]` constant computed from its waits.

### Docs

- `RUNNING_LIVE_TESTS.md` and `Tests/README.md` describe the isolation as client-side cancellation and document the
  backend precedence (explicit preference, settings asset, then `COREAI_PLAYMODE_LLM_BACKEND` only when no asset is
  loaded).
- `COREAI_SINGLETON_API.md` (attachment matrix), `TOOL_AUTHORING_GUIDE.md` ("Returning images from a tool"),
  `Docs/CoreAI/agent-vision.md` (the automatic lean lift) and the engine-free section of the CoreAI README.
- The backend-selection wording is corrected in `CHAT_TOOL_CALLING.md`, `LLMUNITY_SETUP_AND_MODELS.md`,
  `TOOL_CALL_TESTS.md`, `TESTING_TOOL_CALLING.md` and the `AllToolCallsPlayModeTests` summary.
- `COREAI_SINGLETON_API` 3.7 (lifetime, the CS0121 note, decoding, defaults, tool-image result), `TOOL_AUTHORING_GUIDE`
  (the
  real threading rule, tool-image prompts), `agent-vision.md` (`OnToolExecuted`, `capture_camera` typed).

### Added

- **WebGL harness.** `CoreAiChatExternalDriver.SubmitPromptWithAttachments(json)` (opt-in with the same URL flag)
  submits
  a prompt with images and text files from page JS; the G11 proxy has `--capture-dir` (untruncated request bodies);
  `COREAI_G11_EXCLUDE_SCENES` leaves named scenes out of a local diagnostic G11 build (logged as not a full gate).
- **WebGL verification against `opencode/space-bunny-free`, real Chrome** (evidence in `artifacts/webgl-r3`, not
  committed):
  no unsupported shader, 46 material slots PASS, a text turn, images (one, two, image-only), text files, the camera
  tool path (a tool message without base64, the JPEG in the next user message), the self-test (16 checks, 0 fails),
  model-written Lua through `execute_lua`, outbound HTTP refused in 41 ms, persistence across a reload, and a retry
  after one injected 503. The player was built without the Hub and MiniRpg demos (Mirror scene ids, see the TODO).
- **Attachment overloads on the Unity facade.** `CoreAi.AskAsync` / `StreamAsync` / `StreamChunksAsync` /
  `SmartAskAsync` and `CoreAiChatService.SendMessage*Async` accept one attachment or a list next to the text;
  `CoreAiChatExternalSubmitOptions.Attachments` does the same for the chat panel. `Texture2D`, `Sprite` and
  `RenderTexture` have `ToAiAttachment`, `Camera.CaptureAiAttachment` renders offscreen, `TextAsset.ToAiAttachment`
  inlines a script, all through a pooled render target and one cached readback texture.
- `AskWithImageFollowUpAsync(prompt, AiAttachment)` on `CoreAi` and `CoreAiChatService` (the JSON-string overload is
  documented as legacy); `AiAttachmentUnityExtensions.DefaultMaxSide` / `MaxCachedReadbackPixels`.

### Tests

- New `LiveTestRequestScopePlayModeTests` (FastNoLlm, no backend): budget cap, cancel-and-drain (early return, bounded
  wait
  with warning, source disposal, idempotent `CancelAll`) and the in-flight meter for concurrent and sequential
  completions
  and streams. `TwoHttpAgents_IndependentStores_RunConcurrently` moved to `ParallelHttpAgentsPlayModeTests` (no LLMUnity
  needed); its claim is that both requests entered the `ILlmClient` boundary concurrently. The three live capturing
  clients are one `LiveCapturingLlmClient`.
- `AiAttachmentUnityExtensionsEditModeTests` and `CoreAiAttachmentFacadeEditModeTests` cover the Unity half (graphics
  tests
  are ignored under `-nographics`).

## [7.47.4] - 2026-09-30

### Tests

- The open Unity Editor ran the shared castle quest Lua fixture against the materialized Roblox-style world. The parity
  test verifies the collectible, trap, gate, and victory route and the upright Cylinder render geometry. A paired Roblox
  Studio image and result are documented in `Docs/CoreAIMods/CASTLE_QUEST_PARITY.md`.

## [7.47.3] - 2026-09-30

### Fixed

- Live streaming PlayMode tests cancel unfinished model requests on timeout, and the three-layer prompt fixture waits
  for the configured HTTP budget rather than a fixed 30 seconds. This prevents a timed-out request from continuing into
  subsequent tests.
- The combined memory-tool PlayMode test uses completed tool actions and stored memory as its step completion condition,
  then cancels any remaining response generation.
- The benchmark skill-proxy timing report now labels an incomplete model comparison unavailable instead of printing a
  misleading speedup.

### Tests

- An open-Editor free Space Bunny sweep reached 233 of 271 PlayMode cases before being stopped after queued requests
  caused cascading transport timeouts. The castle materials test measured eight of twelve required materials; this is
  retained as a model failure.
- Targeted open-Editor reruns passed: combined memory write/append/clear in 73.13 seconds, three-layer prompt 1/1,
  streaming fixtures 2/2, and skill-proxy A/B 1/1 in 402.45 seconds.

## [7.47.2] - 2026-09-29

### Fixed

- Desktop LLM composition calls `DontDestroyOnLoad` only during PlayMode, allowing its EditMode construction test to run
  without a Unity lifecycle exception.
- Streaming tool calls now lift camera result bytes into image content before the next model request, with an EditMode
  regression covering the outgoing message.
- Live memory-tool PlayMode fixtures now use their asserted memory state as the completion condition, cancel the client
  model turn after the mutation, and pass a cancellation token through the orchestrator and timeout helper. A provider
  that keeps chatting after a successful tool call no longer causes a false 240-second timeout in those fixtures.

### Docs

- Released in lockstep with the CoreAI benchmark recorder, G8 fixture corrections, camera image transport and history
  bounds, and suite 1.15 grading/reporting corrections.

### Tests

- The complete open-Editor EditMode run passed 6561 of 6572 tests with zero failures and 11 expected skips, including
  the desktop composition regression.
- The same Lua parity fixture passed in Roblox Studio and CoreAI. A visual variant produced linked screenshots in
  `Docs/Images/Parity/`.
- After the live-memory timeout exposed an uncancelled request in a monolithic PlayMode attempt, the 95-case `FastNoLlm`
  suite passed again in the open Editor. The existing live memory fixtures now exercise the cancellation path when the
  provider exceeds the deadline.
- The corrected live memory fixtures passed against the free Space Bunny bridge: append 1/1, then clear and write 2/2.
  Their tool-state assertions remain unchanged.

## [7.47.1] - 2026-09-29

### Fixed

- Live PlayMode HTTP fixtures now resolve the configured test endpoint and model consistently, including the shared
  agent setup, direct MEAI probe, and tool-name repair probes. Temporary settings are disposed after tests.
- The mixed LLMUnity/HTTP concurrency fixture skips cleanly when its local GGUF host is unavailable. A separate live
  fixture exercises two HTTP agents concurrently with independent clients and memory stores.
- The Builder castle fixture bounds its small integration task. Programmer scene and mod fixtures judge the built scene
  or loaded mod even when a provider ends a tool-only turn without closing text. The prompt-cache probe permits enough
  output tokens for reasoning models, and the NPC chat-only fixture applies the agent policy it builds.
- The text-shaped tool-name live probes now cover repaired casing; the undeclared-tool isolation probe is deterministic
  and asserts that no follow-up turn can start.
- Attachment smoke tests request a small output budget for short answers, avoiding unnecessary provider token
  reservations.
- The opt-in classic Lua castle fixture now passes the registered `prefab` and `name` fields, explicitly enables that
  binding, and exposes only the one-off Lua tool instead of conflicting default Rbx skill guidance.
- Live crafting determinism and multi-skill combat fixtures now ask for the exact memory-backed item name and explicit
  combat tool sequence, respectively, while retaining their tool and state assertions.
- The crafting PlayMode result parser now recognizes a JSON-escaped Lua `weapon_name` assignment in a completed
  `execute_lua` call; a regression test covers the observed payload shape.

### Docs

- Documented active-target PlayMode coverage, live endpoint configuration, parallel-agent verification, and the G6
  ten-minute limit and hero export behavior.

## [7.47.0] - 2026-09-25

### Fixed

- **Two 7.46.0 tests broke the portable suite and the `core`/`lua` legs.** The two `MeaiLlmClient.ClipFailedToolDetail`
  cases lived in `DeterministicToolContractEditModeTests`, which the portable suite links and the legs without
  `COREAI_LLM` compile, while `MeaiLlmClient` exists only in Unity under `COREAI_LLM` (main's CI "Portable Core" was
  red on 7.46.0). They moved to `MeaiLlmClientEditModeTests` unchanged, and the schema-clip test of 7.46.0 to
  `ToolExecutionPolicyEditModeTests`.
- **The `core` and `lua` module legs (no `COREAI_LLM`) did not compile, nor did WebGL `core`.** Twenty-three
  unguarded references to LLM-only types in seven files: `LlmPipelineInstaller` used
  `MeaiOpenAiChatClient.DefaultAsyncMarshaler` outside `COREAI_LLM`, `FetchSseOpenAiTransport` lacked the guard its
  sibling `WebGlCompositeOpenAiTransport` has, and five test files (`MeaiOpenAiChatClientWebGlDelay`,
  `ToolCallAuditInterceptor`, one `ToolExecutionPolicy` case, `SharedLlmUnity`, `MixedBackendParallelAgents`) used
  LLM types unguarded. All are now under `#if COREAI_LLM`; a Roslyn compile of every asmdef in the six module
  configurations reports no new error. The runtime changes of the fix waves, the Mirror package's included, are
  in the `com.neoxider.coreai` changelog.

### Docs

- **MVP3 status and the fix waves are documented.** `WORLD_PACKAGE.md` gained the capture-projection table, the
  host-enveloped restore, the ACL floor, the startup selection, the tool failure statuses and an MVP3 acceptance
  section naming the proving test of every DoD item; the roadmaps, `RBX_API.md`, `mod-authoring.md`,
  `CHARACTER_MOTOR_BRIDGE.md`, the MVP2/MVP8 acceptance manifests and `REPLICATION_PHASE0.md` follow the code. The
  Mirror README no longer claims that remotes "cross a socket" (they run through Mirror's real handlers over an
  in-memory transport in tests; no two-process run exists yet), shows the new `AttachWorld` overload, and gained a
  Sessions section.
- **The later fix waves are documented too.** The Mirror README describes the readiness handshake, the server
  clock anchors, the kick and supersede notices, the per-frame `Pump()` a custom composition must call and the
  version-mismatch behaviour; `RBX_API.md`, `mod-authoring.md`, `mod-system.md`, the roadmaps, the MVP2/MVP8
  acceptance manifests, `LUA_SANDBOX_SECURITY.md`, `AGENT_ROLES_AND_TOOLS.md`, the Hub README and the Instances
  README follow the code (task handles and native `coroutine.yield`, clocks, `typeof`/`warn` and the loud global
  stubs, `ClickDetector`, `CollectionService` tag globals, `Humanoid:Clone`, the non-archivable character,
  `Player:Kick(message)`, mods unloaded on disconnect, the one-line error value). The roadmaps no longer
  describe a `ClientWritePolicy.Open`: it does not exist (owner decision 3); co-building is a host grant. The
  Mirror package's runtime entries moved to the `com.neoxider.coreai` changelog, next to its 7.42/7.43
  entries; this changelog keeps its tests and build legs.
- **The budget-trip fix and the first audit round are documented.** `RBX_API.md`, `LUA_SANDBOX_SECURITY.md`,
  `mod-authoring.md` and the roadmap say that a budget trip cannot be caught by `pcall`/`xpcall`;
  `WORLD_PACKAGE.md` covers the 256-source mod limit, the startup selection following the live world, loads under
  the shared gate, the manual-slot caps, `session_unavailable`, the character-by-character autosave-name check,
  the crash-left temporary files, the WebGL read path checking only the byte size, and why a package keeps
  non-archivable instances; `RBX_API.md` covers the `GetPropertyChangedSignal` near-miss rule and the newly
  notifying properties, the 100-character tag rule, instance-quota refusals, sender-charged handler threads, the
  throttled network reports and the clock hold; `mod-system.md` and `mod-authoring.md` cover the failed-build
  rollback, the streak rule and the `mods_call` budget; the Mirror README covers the pre-admission drop, the
  clock-hold anchors, the world-released connection, the loud host-mode refusal and the limits of the version check.
  The "Rbx API" skill text and `RBX_API_SKILL.md` follow the audit round too, and so do the Instances README and the
  portable-suite READMEs. The roadmaps list
  `ClickDetector.MouseHoverEnter`/`MouseHoverLeave` as backlog (they exist and never fire).
  `dev-docs/ALLOC_SIGNALS_FINDING_2026-09-05.md` and `dev-docs/MVP_CLOSURE_AUDIT_2026-09-06.md` were folded into
  `TODO.md` and removed.
- **The second audit round's fixes are documented.** `WORLD_PACKAGE.md` and `mod-system.md` describe the mod
  `LoadOrder` (how it is stamped and kept, the restore order, the additive package field); `mod-system.md` the
  rollback of another mod's reset formula and of formulas defined in coroutines; `mod-authoring.md`,
  `RBX_API_SKILL.md` and the "Rbx API" skill text (`RbxApi.txt` and `BuiltInRbxApiSkillText.cs`, still
  byte-identical) the mod-core string parameters that take a number; `RBX_API.md`, `mod-authoring.md` and
  `LUA_SANDBOX_SECURITY.md` add `warn` to the counted library-call boundaries; `RBX_API.md` and the skill the
  per-instance never-firing signal and the throttled server-payload reports; the Mirror README the reliable sends
  held until admission, the admission bound to its connection, the stricter set-aside anchor rule and the clock
  hold of a world loaded from a package (its "does not hand its clock" limit is gone).
- **One MVP ladder of record, multiplayer first.** `Docs/CoreAIMods/ROBLOX_API_ROADMAP.md` §4 is rewritten as a
  strictly sequential ladder with an old-to-new numbering table: MVP0–MVP3, MVP2.5 and the landed "Gameplay
  services I" slice keep their names; MVP4 (script contexts and client runtime) through MVP19 (performance, WebGL
  and mobile hardening) are numbered in execution order, each with what is done (with paths), what remains, how it
  is tested and a measurable Definition of Done; RBXL interchange (the old MVP4) is MVP14 with a round-trip parity
  gate; editor tooling (the old MVP7) is dropped for the runtime Studio (MVP12). The Studio-like editing UI is no
  longer a non-goal, and the eight plan decisions are recorded in §8.1. `Docs/ROADMAP.md` states the vision as a
  framework of building blocks with the Studio+Play app as one product, gives the ladder as a one-screen release
  table, adds composability and round-trip parity to the principles, and gains a risks section and the scale
  targets. `PLAN.md` is a short current-status page; `TODO.md` carries the numbering table and files open work
  under the new rungs. Stale statements (the `Neo.Network` transport, "zero multiplayer code", WebGL "not a
  priority", the IDBFS flush, the `RobloxApi/` paths and others) are corrected, and superseded dev-docs plans are
  marked as history.

- **Audit rounds 2 and 3 are documented.** `RBX_API.md` gained "How arguments and property writes convert" (the
  one coercion rule of both surfaces), the two remote budgets with the deferred listeners and every
  `RemoteFunction` answer line, the 128-level weighted C-call cap with the nested-run budget, the reload note and the
  two-trip suspension, and the startup selection's new recording rules; `LUA_SANDBOX_SECURITY.md` the counted
  `pcall`/`xpcall`, the borrowed budgets of nested runs, the weighted cap with its measurements, the `sandbox: `
  prefix and the frame-yield callbacks; `WORLD_PACKAGE.md` the startup selection (source changes at once, world
  changes per `StartupRefreshInterval`, notes to the caller, `IStartupAwareWorldMutationGate`), the admission rule,
  the device-name autosave refusal, the `LoadOrder` bound and the round 2–3 acceptance tests; `mod-system.md` the new
  §5c (reload modes), the budget-trip suspension, the Hub's toggle, template and coalesced rebuilds, and the
  `ILuaModSourceStore` contract; `mod-authoring.md` the reload rule, the coercion rule, the remote budgets and the
  200-level nesting limit; the "Rbx API" skill (`RbxApi.txt` and `BuiltInRbxApiSkillText.cs`, still byte-identical)
  with `RBX_API_SKILL.md` the coercion rule, `keep_objects` and the cap. The roadmaps close round-trip gap RT4, add
  deviation DEV-17 (the `tostring` text a number becomes) and update the ladder status; `TODO.md` closes what these
  commits fixed and files every follow-up with an owner and a plan.
- **Round 3's sandbox fixes are documented, and the old trip lines are gone from the docs.**
  `LUA_SANDBOX_SECURITY.md` states the enclosing-run rule (the innermost run executing on the OS thread, any state;
  parked runs skipped), steps reaching every ancestor, `mods_call` continuing its caller's count and allowance,
  the measured native stack per level (CoreCLR Release 2.5–5.8 KB, chains at most 428 KB; Mono about 2.8 times
  that, about 1.38 MB; IL2CPP and WebGL on the Unity checklist), the yield fence on every counted call and the new
  trip lines with their typed classification. `TROUBLESHOOTING.md` and `JSON_COMMAND_FORMAT.md` quote
  `sandbox: EXCEEDED_HARD_LIMIT_STEPS (…)`, `sandbox: Lua exceeded … ms.` and `sandbox: EXCEEDED_MEMORY_BUDGET (…)`
  instead of the `LuaCsSecureEnvironment:` line. `RBX_API.md`, `mod-authoring.md` and the "Rbx API" skill (still
  byte-identical) state the yield rule; `tools/portable/LuaTests/README.md` lists the 38 not-executed cases re-derived
  from a TRX log; `PLAN.md`, the roadmaps and `TODO.md` carry the final status (audit rounds 1–3 complete, MVP3 code
  complete and closed on the Linux suites, MVP4 next and not started).

### Tests

- **Engine-free Roblox-API tests run on Linux.** `tools/portable` gained `CoreAI.RbxApi.Datatypes`,
  `CoreAI.RbxApi.Instances` and `CoreAI.LuauDownlevel` projects (netstandard2.1, C# 9, one per asmdef), and the
  portable suite links 33 test files (388 cases at the time) covering instances, ACL, scheduler, replication,
  networking, the Luau downleveler and datatypes; later waves added more (2137 passed / 0 failed / 3 skipped at
  `055aed29`, after the third audit round). The engine-free test project compiles as C# 9, like Unity, instead of
  `latest`. `.gitignore` now keeps `tools/**/*.csproj`: the capitalised `!Tools/` exception did not
  match on Linux.
- **Lua-tier EditMode tests run on Linux too** (`tools/portable/LuaTests`, see its README). The Lua runtime, the
  bindings, the mod runtime, the one-off executor, the world-package store and the MVP acceptance fixtures that need
  no scene compile under their Unity assembly names (so `InternalsVisibleTo` holds unchanged) against a UnityEngine
  shim that holds managed twins of Unity's own code (`Debug`, `Mathf`, the value types, `Time`, `Application`) and
  refusing surfaces for everything that needs the engine: a test that reaches one is reported Inconclusive, never
  passed. The Unity Test Framework log rule (an unexpected error log fails the test) and
  `Is.Not.AllocatingGCMemory()` are reproduced. 75 fixture files of `Assets/CoreAIMods/Tests/EditMode` plus
  `LuaModAutoRepairPolicyEditModeTests` are linked; 31 are excluded with a reason. Result at `055aed29`, after the
  third audit round, counted from the TRX log: 1837 passed / 0 failed / 38 not executed (33 Inconclusive — 32
  `PORTABLE_ENGINE_UNAVAILABLE` and one test that declares itself Inconclusive because the composition root is not
  compiled there — 3 ignored in a `OneTimeSetUp`, 2 skipped; the README lists them by fixture). The first run found
  two real runtime bugs (the `pcall` stack-trace leak and a solo `GetServerTimeNow` drift, both fixed) and two
  platform-dependent tests (an ICU culture-sensitive tag search and a Lua `tostring` of a non-exact double, made
  platform-independent).
- **CI job `portable-lua`** runs that suite on every push and fails when fewer than 1,400 cases pass, because an
  Inconclusive result does not fail `dotnet test` and a broken link list could otherwise go green having run
  almost nothing, and when more than 42 cases are not executed (Inconclusive, ignored or skipped in the TRX log), so
  a growing pile of engine-bound refusals cannot hide either.
- **The portable runner no longer passes a test whose setup reached the engine.** A refusal of an engine member
  recorded in a fixture constructor, a `OneTimeSetUp`, a `SetUpFixture` or a `TestCaseSource` used to be discarded
  before the next test began, so a test built on that state could pass; it now makes every dependent test
  Inconclusive (a `TestCaseSource` refusal charges the whole run). `PortableRunnerSelfTests` run witness fixtures in
  a nested NUnit run and pin these rules, the Unity Test Framework log rule and `Is.Not.AllocatingGCMemory()`, so a
  regression in the runner fails an ordinary test. The shim's `Vector3.normalized` returns zero at or below Unity's
  `kEpsilon` (1e-5) instead of `kEpsilonNormalSqrt`. Narrative comments in three test files became `// WHY:`.
- **G10 without `COREAI_LLM`.** `RealProviderWithoutLlmModule_RefusesInsteadOfMeasuringAStub` (`#if !COREAI_LLM`,
  so it runs in the `core` and `lua` legs) pins that `RealProvider` mode refuses instead of measuring a stub.
- **Engine-bound tests moved out of the linked fixtures, verbatim.** The production-container tests of
  `RbxApiLuaBindingsEditModeTests` now live in `RbxApiLuaBindingsProductionContainerEditModeTests`
  (`CoreAiModsLifetimeScopeNoNetworkBridgeEditModeTests.cs`); the binder-bound tests of it,
  `Mvp1ConversionLintEditModeTests` and `R6_5_CloneEditModeTests` in `InstanceGameObjectBinderCrossLayerEditModeTests`;
  the `RbxWorldHost` tests of `InstanceRegistryEditModeTests` and `RbxSpaceGoldenFixtureEditModeTests` in
  `RbxWorldHostLazyWorldWrapEditModeTests`; the motor test of `Mvp2StanceConformanceEditModeTests` in
  `UnityRbxCharacterMotorLifecycleEditModeTests`. Names, attributes and bodies are unchanged (267 test cases before
  and after), so seven more fixtures run on Linux.
- **Regression coverage for every fix above** — each written to fail on the old code — including the MVP3 DoD
  fixtures (`Mvp3WorldPackageEditModeTests`, `Mvp3WorldPackageFollowUpEditModeTests`,
  `RbxWorldHostDiWiringEditModeTests`, `CoreAiModsHubBinderFullTierEditModeTests`), the Mirror suites (53 new tests,
  then 32 more for the readiness handshake, the clock anchors, the kick and supersede notices and the kick message;
  compiled against the Mirror v96.0.1 sources, and 13 more for the first audit round's multiplayer fixes), the
  disconnect, task-handle, coroutine, `ClickDetector`, clock and error-line fixtures, the budget-trip fixtures
  (`LuaCsGuardFrameAndAllocationEditModeTests`, `LuaCsSecureSandboxEditModeTests`), the first audit round's world
  package, instance, runtime and network fixtures, and a PlayMode check that a character above a
  `CanCollide = false` part does not stand on it.
  They first ran in Unity at the 2026-09-25 gate (Unity 6000.3.14f1): EditMode `full` 6550 total / 6539 passed / 0
  failed / 11 skipped, `core` 5266/5254/0/12, `llm` 6234/6221/0/13, `lua` 5582/5572/0/10, `MIRROR` 6550/6539/0/11;
  PlayMode `FastNoLlm` 95/94/0/1.
- **Second audit round.** Regression tests, each red on the old code: the mod load order through both restart
  paths, the world package, the Hub and the seeder (`LuaCsModRuntimePersistenceEditModeTests`,
  `Mvp3WorldPackageFollowUpEditModeTests`, `CoreAiModsHubBinderFullTierEditModeTests`,
  `BundledModSeederEditModeTests`); the staged bridge's clock forwarding and its drift guard over every
  `INetworkBridge` wrapper (`BridgeTopologyAndClockEditModeTests`); the per-instance unmodelled-property signal
  (`RbxSignalConnectionTeardownEditModeTests`); the logic-slot rollback, the number-to-string coercion and the
  cancellation through `mods_call` (`LuaCsModRuntimeEditModeTests`); `warn` used as `tostring`
  (`RbxApiLuaBindingsEditModeTests`). The Mirror cases for the held reliable sends, the per-connection admission
  and the set-aside anchor rule (`MirrorClientRemoteRulesEditModeTests`, `MirrorClientRemotesEndToEndEditModeTests`)
  compile against the Mirror v96.0.1 sources and ran only against Mirror stubs, not in Unity.
  `HubService_ApplyBundledUpdate_KeepsTheModsLoadOrder` needs Unity's `Resources` and has no Linux runner.
- **The rest of audit round 2 and round 3.** Regression tests, each red on the old code, with negative twins: the
  sender-charged signals, the restored `OnServerInvoke` callbacks and the `RemoteFunction` answer lines (B1-02/03/05,
  `RbxTaskSchedulerLuaBindingsEditModeTests`, `ModSchedulerEditModeTests`), rewritten for the two
  remote budget pools and the deferred listeners of round 3 (C1-01…C1-03, 22 new cases and four updated to the
  two-pool model); the world package's startup selection, admission, boot-restore gate, device-name and load-order
  cases (B2-xx and C2-xx: `Mvp3WorldPackageEditModeTests`, `Mvp3WorldPackageFollowUpEditModeTests`,
  `FileLuaModSourceStoreEditModeTests`, `LuaCsModRuntimePersistenceEditModeTests`, listed in `WORLD_PACKAGE.md`,
  "Acceptance status"); the Luau downleveler's 200-level nesting cap (12 cases whose first step is a harmless 201
  levels, so a regression fails the test instead of the host; `LuauDownlevelerEditModeTests`); the coercion rule
  table on both surfaces (`RuleTable_*` in `Mvp8ValueObjectsEditModeTests`, the Full-tier `ConvertArg` table
  included; the Kick test that pinned the refusal is now `Kick_WithANumberMessage_KicksWithTheTextTostringGivesIt`);
  the sandbox's counted `pcall`/`xpcall`, nested budgets, weighted cap, frame-yield callbacks and error lines
  (B3-01…B3-08, `LuaCsGuardFrameAndAllocationEditModeTests`, `LuaCsSecureSandboxEditModeTests`; 25 new cases in
  `02f26388`, 24 in `43605d2f`); the reload modes, the budget-trip suspension and the factory teardown (`Reload_*`,
  `BudgetTrips_*`, `Factory_*` in `LuaCsModRuntimeEditModeTests`, with the H1/H2 facade cases of `d4d7f95b`). The
  Linux runners ran every linked case green; not run anywhere yet: the Hub page tests of `c7397c77` and `3a46a24c`
  (`LuaSyntaxHighlighterEditModeTests`, `CoreAiModsHubBinderFullTierEditModeTests`, inside `#if COREAI_HAS_HUB`),
  the `[UnityTest]` startup-selection cases, and `Reload_ThroughTheInstallersAttributionFacade_HonoursTheMode`,
  which is Inconclusive on Linux — all on the "Check the tests" list in `TODO.md`. Round 3's sandbox fix (`055aed29`,
  C3-01…C3-07) adds 44 cases red on the old runtime to `LuaCsGuardFrameAndAllocationEditModeTests` and
  `LuaCsSecureSandboxEditModeTests`: nested steps at any depth, the innermost executing run across states and frame
  yields, `mods_call` hops, the native stack of every channel at the cap, `xpcall` after the engine's stack
  overflow, an allocation-free suspension, the yield fence on every counted call, the typed step trip, qualified
  names and a coroutine whose body is `coroutine.yield`. All of them pass on Linux; the native-stack measurement
  uses a `DynamicMethod` and so cannot run in an AOT player.

## [7.46.0] - 2026-09-24

### Added

- **`CoreAiChatPanel.OnMessageTruncated(int originalLength, int maxLength)`** - raised when typed input was longer than
  `MaxMessageLength` and was cut, after a warning with the typed / sent / dropped counts is logged, so a host can tell
  the user their message was shortened. A throwing handler is logged and does not stop the send.

### Fixed

- **`MaxMessageLength` no longer cuts host-submitted text.** `SubmitMessageFromExternalAsync` /
  `SubmitMessageFromExternalResultAsync` cut the message to the TYPING limit without a trace, so a long briefing or
  task statement lost its end before the model saw it (a host worked around it with `_maxMessageLength: 0`). The
  limit now applies only to what the user types; external submits are never cut. Serialized settings are unchanged
  (`_maxMessageLength` keeps its value and meaning for typed input; `0` still disables it), so no asset migrates.
- **Typed input over `MaxMessageLength` is no longer cut silently**: a warning names the typed length, the limit and
  the dropped count, and `OnMessageTruncated` fires. The cut never splits a surrogate pair and never empties the
  message: with a limit of 1 and an emoji first, the whole pair is kept (one character over) instead of sending
  nothing and clearing what the user typed.
- **The retry instruction's failed-tool detail** (`MeaiLlmClient`) keeps its pre-7.46.0 contract - a JSON
  `message`/`error` whole, plain text clipped to 240 - with `…[+N chars]` and a log line on the plain-text clip. The
  detail is read by the orchestrator's `ExtractToolTraceMessage`, so both paths read it alike.
- **The render cap is logged, and covers user bubbles too.** A bubble clipped at `MaxAssistantRenderChars` logs total /
  drawn / not drawn (a Warning when the message arrives, Info when history hydration or a role-cache restore redraws
  it); a streamed reply logs once when it reaches the cap. User bubbles are now capped as well: host text is no longer
  bounded by `MaxMessageLength`, and a long briefing appended to the chat would otherwise overflow the WebGL vertex
  buffer like a long reply. The clamp keeps surrogate pairs whole. The full text still stays in history.

### Tests

- EditMode: typed-input cut (warning text, event arguments, text sent to the model), external submit not cut, render
  cap log, `TruncationMarker` shapes (count, surrogate pairs, marker counted against a storage limit), summary bullets
  and the single aggregate fold line, legacy `...` probe still matching, compaction payload / summary clip logs,
  `MaxRolledSummaryTokens` reporting, orchestrator history-window lines (Warning when unsummarized, Info when folded),
  summary-budget warning split, tool-results block markers and totals, Lua repair fields, versioning snapshots
  inside the fence (logged once per snapshot), tool-contract description and retry-hint schema (byte-identical across
  calls, logged once), failed-tool retry detail (plain text clipped, JSON whole), the audit fixes: five tool turns
  without compaction log pruning as Info and never warn, the `MaxChatHistoryMessages` cap with summarization off warns
  and sends the cap, the compaction payload defers whole messages and the fold marker stops where the payload ends (next
  compaction folds the rest), the LLM-assisted summary cap is not re-applied on the next turn, user-bubble
  render cap, limit 1 with an emoji first, surrogate-safe render clamp, the "tool calls in a row failed" detail, and
  `manage_mods get_source` (in `CoreAI.Mods.Tests`).

## [7.45.0] - 2026-09-24

### Added

- **`CoreAiChatPanel.OnChatClearing(bool clearChatHistory, bool clearLongTermMemory)`** - a `protected virtual`
  hook called once at the start of every `ClearChat` (the header clear button included), before generation is
  stopped and the message scroll is emptied. `ClearChat` itself stays public and non-virtual, so the API is
  unchanged. Hosts that insert their own rows into the feed (a host's inline quiz / drag-and-drop cards)
  used to see the clear button wipe those rows while their state stayed live, because the button calls
  `ClearChat()` directly and an explicit interface re-implementation in the host never ran. An exception from the
  override is logged and does not abort the clear.
- **`CoreAiChatService` takes a host deadline separately**: `SendMessageAsync`, `SendMessageResultAsync` and
  `SendMessageStreamingAsync` gained a `(request, ct, deadlineToken)` overload. `AiTaskRequest.CallerCancellationToken`
  is then the caller's token alone, `DeadlineCancellationToken` joins the service idle deadline with the host's, and the
  operation token links all three. The two-argument overloads are unchanged.
- **`CoreAiModsLifetimeScope.FullLuaAccessEnabled` / `FullLuaPrivateAccessEnabled`** — read-only accessors for the one
  flag pair that actually grants the Full Lua tier, for hosts and scene helpers that must request the same tier.

### Fixed

- **A host deadline was counted as a user cancellation in the orchestration metrics.** `CoreAiChatPanel` linked
  `CoreAiChatExternalSubmitOptions.DeadlineCancellationToken` into the token it handed the chat service as the caller's,
  so every host timeout fired `AiTaskRequest.CallerCancellationToken` and `AiOrchestrator` recorded `Cancelled` while
  the panel reported `Timeout`. The panel now passes the deadline separately, a fired deadline with a live caller ends
  the turn as `LlmOperationTimeoutException` on both paths, and it is recorded as `DeadlineCancellation`. A caller Stop
  still wins when both fired.
- **`SubmitMessageFromExternalAsync` started a turn on an already-elapsed deadline.** The string API had no result to
  reject into, so it appended the user bubble, raised `OnUserMessageSent`, sent the turn (recorded as unanswered) and
  only then showed the timeout bubble. Both APIs now reject before any side effect: the typed result keeps its
  `Timeout` / `Cancelled` rejection, the string API returns `null`, shows the timeout presentation once for an elapsed
  deadline and nothing for an already-cancelled caller.
- **Request-source ownership after a failed setup or a destroyed panel.** The request source is created inside the
  turn's `try`, so a failure while linking a host deadline can no longer leave `_activeRequestCts` published and
  undisposed; `StopAgent()` and `AbandonCurrentTurn()` are no-ops after `OnDestroy` (`AbandonCurrentTurn` returns
  `false`), and a stop on a disabled panel no longer arms a root source nobody owns.
- **`RoutingLlmClient` reports a cancelled turn as cancelled, and endpoint health is judged on the raw fault.** Any
  fault or failure code seen after the caller cancelled is published as `Cancelled`; route health still reads what the
  endpoint actually reported, so a permanent refusal (`AuthExpired`, `PaymentRequired`) still reaches
  `ReportRouteFailure` — found through the `OperationCanceledException` a decorator may have wrapped it in — while a
  transport, timeout or provider fault that merely coincided with a Stop no longer degrades the route.
  `PaymentRequired` now counts as an endpoint-level failure. Result and chunk rewrites are copies, and the error text
  follows the rewritten code.
- **`CoreAiChatService` / `CoreAiChatPanel` classify a post-Stop chunk as the Stop**, not as the provider error it
  carried, and no longer put that provider text into a cancelled outcome.
- **The Full Lua tier had two switches and only one worked.** `CoreAiLuaWorldModule`'s **Enable Full Access** / **Enable
  Full Private Access** never granted anything (`RegisterWorldCommands` ignores those parameters); the tier
  comes from `CoreAiModsLifetimeScope`. The dead flags are hidden in the inspector (still serialized, so existing
  scenes load unchanged) and the accessors are deprecated. The LiveMechanics mods-chat demo now takes the tier for
  autoloaded and activated mods from the mods scope, so it can no longer request a tier the host does not grant.
- **The Full Access demo Hub page** told users to enable Full Lua on `CoreAILifetimeScope`, whose flag grants nothing;
  it now points at `CoreAiModsLifetimeScope`.
- **`CoreAISettingsAsset.enableLuaOnWebGl`** (and the `ICoreAISettings` doc it inherits) claimed the Full `unity_*` tier
  "stays disabled on WebGL". Nothing in the code blocks it — and the flag itself is not read by any runtime yet. Both
  texts now say so.
- **The demo assembly did not compile without `COREAI_LUA`** (since 7.32.0): `GameplayServicesDemoController` used the
  Lua-only `CoreAiDemoScope` unguarded, so the `core` and `llm` module matrices could not build the demos. It is now
  guarded like every other Lua demo and logs that it is inactive.

### Deprecated

- `CoreAiLuaWorldModule.FullAccessEnabled`, `CoreAiLuaWorldModule.FullPrivateAccessEnabled` and
  `CoreAILifetimeScope.FullLuaAccessEnabled` (warning) — use `CoreAiModsLifetimeScope.FullLuaAccessEnabled` /
  `FullLuaPrivateAccessEnabled`. The `enableFullLuaAccess` / `enableFullLuaPrivateAccess` parameters of
  `WorldCommandsInstaller.RegisterWorldCommands` are documented as ignored; the signature is unchanged.

### Docs

- **A full sweep of the English documentation against the code** (two audits, ~110 files). The corrections that change
  what a reader would do: every C# sample that passed a bare lambda to a `System.Delegate` parameter now wraps it (Unity
  compiles C# 9, so the old form did not build); custom-tool samples implement `IAIFunctionLlmTool` on
  `LlmToolBase` (a class implementing only `ILlmTool` does not compile and is never offered to the model); mod-runtime
  management samples pass an `ActorContext` (the parameterless overloads are internal); the MCP server needs **Start On
  Enable** or an explicit start and has bearer-token auth on by default; the dependency installer also adds
  LLMUnity; `RequireSpecific` is sent as `tool_choice: "required"` over a narrowed tool list; the Full Lua tier lives on
  `CoreAiModsLifetimeScope`; mod sources are auto-persisted and rehydrated by the Unity composition; `Player` character
  loading, respawn and `DistanceFromCharacter` exist; `Humanoid.Running` reports measured speed; the WebGL player omits
  the correlation headers a server-managed backend was told to expect; removed types (`MeaiLlmUnityClient`,
  `IGameLuaRuntimeBindings`, `CoreAiBackendPanel`, the auto-executed `AiEnvelope` Lua path) are gone from the docs;
  settings defaults, inspector labels, log strings, demo inventories and test names match the code. Dev-only material
  moved to `dev-docs/`.

### Tests

- `CoreAiChatPanelEditModeTests`: the header clear path and `ClearChat(bool, bool)` call `OnChatClearing`
  exactly once with the flags, before the scroll is emptied; a throwing override does not stop the clear.
- New coverage for everything above, including: the capability clamp on the host-binding seam (persistent, one-off and
  envelope paths); the wrapper-function tool policy (execution, casing repair, timeout override, ambiguity, allowlist
  narrowing); post-cancel classification in the breaker, the logging and retry decorators, routing and the orchestrator
  metrics; the host-deadline metric on a real `AiOrchestrator` + `InMemoryAiOrchestrationMetrics`; the string API on an
  elapsed deadline; panel lifecycle (stop then destroy, stop then resend, a UI stop reaching neither hook); the world
  tools' name refusals; a reflection ratchet that `WithError` copies every other property.
- `AiOrchestratorHistoryEditModeTests` is engine-free and runs in the portable CI suite (the `FileAgentMemoryStore`
  round-trip moved to `AiOrchestratorHistoryFileStoreEditModeTests`).

## [7.44.2] - 2026-09-17

### Tests

- `SkillToolAvailabilityEditModeTests`: a skill tool call with a missing required parameter is rejected
  before binding with the tool name, the missing and unknown keys and the expected parameter list (also
  through the proxy's own AIFunction); an empty string and an omitted optional parameter are not missing;
  an unreadable schema does not block the call.
- `ToolExecutionPolicyEditModeTests`: an empty or whitespace string for a required argument reaches the
  tool, a `null` one is refused; a delegated `call_skill_tool` refusal is traced as `schema-validation`,
  carries the expected parameter list and is written to the warning log and the `[ToolCall]` line.
  See the `com.neoxider.coreai` changelog for the behaviour changes.

## [7.44.1] - 2026-09-17

### Fixed

- **Destroying `CoreAiChatPanel` mid-turn raised `ObjectDisposedException` instead of a cancellation**
  (regression in 7.44.0). `OnDestroy` cancelled and immediately disposed the active request source while the
  turn was still unwinding, and the 7.44.0 classification read that source's `Token` in the turn's catch -
  a getter that throws on a disposed source. A scene change during a turn was logged as an error and
  reported as `ProviderError`. The turn now reads its tokens once, before the first await, and uses the
  copies everywhere after; `OnDestroy` only cancels the request source (the turn's `finally` is its single
  owner and disposes it), and cancels, disposes and forgets the root source.
  `GetOrCreateCancellationTokenSource` no longer calls `Cancel` on a source it is replacing, which threw
  once that source had been disposed. The other entry points (`SubmitMessageFromExternalAsync`,
  `SubmitMessageFromExternalResultAsync`, `SendToAIFromUiAsync`, the streaming loop, the host deadline source)
  and `CoreAiChatService` read their tokens synchronously before awaiting and dispose only sources they own.

### Tests

- `CoreAiChatPanelResolveTimeoutMessageEditModeTests`: destroying the panel mid-turn - UI and external turn,
  streaming and buffered, and the typed result API - ends as a cancellation (`ResolveCancelledMessage`,
  `Completion.ErrorCode = Cancelled`) with no error logged.

## [7.44.0] - 2026-09-17

### Added

- **`CoreAiChatPanel.ResolveCancelledMessage()`** - the bubble text for a turn that was cancelled rather
  than timed out. Default `null`: a cancellation was asked for, so the transcript says nothing. The base
  class has already released the busy flags, the typing indicator and the streaming bubble when a hook
  runs; overrides need not.
- **`CoreAiChatExternalSubmitOptions.DeadlineCancellationToken`** - the host's own deadline for an external
  turn, kept apart from the caller's token. It stops the turn like any cancellation, but is reported as
  `Timeout` (the timeout hook, `Completion.ErrorCode = Timeout`) while the caller's token is alive; a turn
  whose deadline already elapsed is rejected before admission with `Timeout`.

### Fixed

- **A cancelled chat turn was presented as a timeout.** `CoreAiChatPanel` sent every
  `OperationCanceledException` to `ResolveTimeoutMessage(false)`, so a turn whose caller cancelled the
  token passed to `SubmitMessageFromExternalAsync` (or that `CoreAi.StopAgent` stopped from elsewhere)
  showed "not responding" and hosts logged `reason=timeout` for it (observed in production). The panel now
  classifies through `LlmCancellation` against the turn's token: only a library timeout reaches
  `ResolveTimeoutMessage`, every cancellation reaches `ResolveCancelledMessage`, and the log line is
  `[CoreAiChatPanel] Turn interrupted (reason=timeout|cancelled)`. `SubmitMessageFromExternalResultAsync`
  reports the same split in `Completion.ErrorCode`, including for an exception that escapes before
  admission.
- **A terminal `Timeout` / `Cancelled` stream chunk was shown as a generic stream error.** Such a chunk is
  now the same interruption as the exception: a timeout bubble for `Timeout`, nothing for `Cancelled`
  (a legacy `Error = "cancelled"` chunk counts as a cancellation). `CoreAiChatService` turns a `Timeout`
  chunk that arrives after the caller cancelled into a cancellation.
- **`RoutingLlmClient` published `Timeout` for a request the caller had already cancelled.** Its timeout
  branches now require a live caller token, and a `Timeout` result or stream chunk that arrives after the
  caller cancelled is rewritten to `Cancelled` (`LlmCancellation.ClassifyCode`) before it is returned and
  published.
- **`FallbackLlmClientDecorator` could start the secondary backend after the caller cancelled** - when the
  primary reported its failure as a result, threw a non-cancellation exception, or swallowed the
  cancellation and ended its stream empty. Every fallback branch now checks the caller's token first, and a
  non-cancellation exception thrown after the caller cancelled surfaces as `OperationCanceledException`
  (the original fault as `InnerException`) on both paths.
- **The locked-file summary test failed on the Linux portable leg.** It assumes an exclusive
  `FileShare.None` lock blocks the commit, which holds on Windows only; on Unix the lock is advisory and
  the commit is a `rename(2)` that ignores it. The test now runs on Windows and is skipped elsewhere.

### Tests

- `CoreAiChatPanelResolveTimeoutMessageEditModeTests` drives real panel turns: a caller-cancelled turn (streaming and
  buffered) reaches only the cancelled hook and leaves no busy state behind, a library
  timeout (exception or terminal chunk) and a host `DeadlineCancellationToken` reach only the timeout hook,
  a provider error chunk still the stream-error hook, and the typed result API reports `Cancelled` vs
  `Timeout` (caller stop wins over a deadline; an elapsed deadline is rejected as `Timeout`).
- `AiOrchestratorHistoryEditModeTests`: a resend after a cancelled turn (buffered and streamed) is stored
  and sent once; an identical message after an answer and a different message after a cancel are both kept;
  an unreadable history tail still records the turn; a timeout thrown mid-stream ends as `Timeout`; a turn
  closed by an `EndsTurn` tool shows and stores its prose once and records the tool result; a resend after
  a provider error is stored once; a `tool` / `system` message after the user turn (with a one-message cap)
  and a pruned tool tail are not resends; the same text with attachments is never collapsed.
- `MeaiStreamingToolCallEditModeTests`: `EndsTurn` with prose streamed in pieces in the same round as the
  native call - one stream, prose exactly once, a text-less terminal chunk, the result on the trace.
- `ResilienceFeaturesEditModeTests` / `LoggingLlmClientDecoratorEditModeTests`: no fallback and no retry
  once the caller has cancelled, even when the primary or the host delay ignores the token; a primary fault
  after the cancel surfaces as a cancellation.
- `RoutingLlmClientEditModeTests`: a timeout exception, result or chunk after the caller cancelled is
  published as `Cancelled`; with a live caller a `Timeout` result stays `Timeout`.
- **Changed expectation - summary-preflight retries.** The shared
  `SummaryPreflightScenario.AssertRetryAfterUndispatchedTurnPublished` (used by the ordinary, streaming and
  queued preflight fixtures) pinned "a re-submitted request records the learner's message twice" as the
  price of never dropping it. That duplicate is exactly what the 7.44.0 resend rule removes: the
  undispatched turn's record is the unanswered tail, so the retry appends only the answer, and its prompt
  no longer carries the question as history. The eviction outcome is unchanged - the bounded window still
  ends as [question, answer], with one eviction instead of two - so nothing in the preflight/eviction
  contract depended on the second copy. The helper now asserts one user message, the final window, and the
  absence of the copy in the retry's prompt.
- `LlmErrorPresentationEditModeTests` (core): the `LlmCancellation` rule table.

### Upgrade notes

- **A host deadline armed on the caller's token is now a cancellation.** `CancelAfter` on the token passed
  to `SubmitMessageFromExternalAsync` / `SubmitMessageFromExternalResultAsync` cannot be told apart from a
  stop, so such a turn reaches `ResolveCancelledMessage` and reports `Cancelled` - an "unavailable" notice
  shown from `ResolveTimeoutMessage` disappears. Pass the deadline as
  `CoreAiChatExternalSubmitOptions.DeadlineCancellationToken` (and keep the caller's token for real stops),
  or, where the host raises the timeout itself, throw `LlmOperationTimeoutException`.
- An override of `ResolveTimeoutMessage` no longer sees cancelled turns. Side effects kept there for them (logging,
  counters, notices, analytics) move to `ResolveCancelledMessage`, which must not show an outage
  notice. The panel now always passes `stopRequestedByUser = false`: a user stop is a superseded turn and
  reaches neither hook.
- A terminal `Timeout` chunk now goes to `ResolveTimeoutMessage` instead of
  `ErrorMessagePrefix + ResolveStreamErrorMessage(...)`; a host that tags its notices by hook sees the
  category change from `stream_error` to `timeout`.
- `FallbackLlmClientDecorator` now throws `OperationCanceledException` where a primary fault after the
  caller's cancel used to propagate as that fault.

## [7.43.0] - 2026-09-16

### Changed

- **Incremental streaming is proven by a deterministic test instead of a live guess.** The new
  `CoreAiChatPanelPacedSseStreamingPlayModeTests` serves an SSE body one event per read with a real
  250 ms delay, through the production path - `HttpClientOpenAiTransport`, the SSE parser of
  `MeaiOpenAiChatClient`, `MeaiLlmClient`, `AiOrchestrator`, `CoreAiChatService` - into the demo
  scene's `CoreAiChatPanel`, and requires the streaming bubble to show a strict prefix of the answer
  before the producer hands out its last content event. A sibling injects the regression at the seam (the body drained
  before its first byte) and asserts the same predicate turns false, so a green run
  cannot come from a blind probe.
- **The live chat-demo test no longer judges pacing.** Its probe is a second request, and an endpoint
  that generates the whole answer and then replays it (a local OpenAI-compatible bridge does) bursts
  with a different timing on every request - one burst lands between two frames, the next spreads over
  three - so neither "the probe saw content while its turn was open" nor "every delta arrived at
  completion" says anything about the panel's own turn. Every pacing verdict is now a skip that keeps
  the probe's counts and arrival times in its message; the paced test above is the one that decides.
  Errored turns, empty answers, a turn that ignores Stop and the Stop-and-recover contract still fail.
- **Tests no longer write into the developer's chat history.** The real-model chat-demo fixture keyed
  its turns under the default memory scope, so they landed in the same
  `persistentDataPath/CoreAI/AgentMemory/SmartChat.history.jsonl` the demo scene reads - and so did the
  two backend-switch fixtures - and every later run replayed the whole pile to the model (35 messages in
  one measured request). The demo fixture now loads the scene under a test-only memory scope, starts
  from an empty transcript and scrubs it in an unconditional teardown; the backend-switch fixtures run
  with session-only memory. Turns already written by earlier runs are left in place.
- **Mirror and Players regressions are pinned.** New EditMode suites cover `Player:Kick()` ending the
  connection (`MirrorKickEditModeTests`), a world that throws or refuses on admission
  (`MirrorProviderAdmissionFailureEditModeTests`) and a mods scope built with no network bridge
  provider (`CoreAiModsLifetimeScopeNoNetworkBridgeEditModeTests`); the tool-argument preflight gained
  parity cases for enums, `Guid`, `DateTime`, `TimeSpan`, `Uri`, `char` and nullable enums.
- `PlayModeSceneSandbox.IsSceneInBuildSettings` is shared by the scene-driven PlayMode fixtures.

### Fixed

- **CI's package-graph gate was red since the commit after 7.41.1 (27f29b65).** A locally installed
  Mirror (gitignored) wrote `MIRROR;...;EDGEGAP_PLUGIN_SERVERS` into the WebGL scripting-define row and
  that row was committed, so `tools/check_positive_module_opt_in.py` failed on every push. The row is
  stripped again, and the gate gained `--staged`, which validates the ProjectSettings row about to be
  committed on a machine where the editor keeps re-injecting it.
- **The portable Core test build did not compile under C# 14.** `array.Reverse()` binds to the `void`
  `MemoryExtensions.Reverse(Span<T>)` there; the test now calls `Enumerable.Reverse`.
- **The grace-window timeout test failed one run in five on Windows.** Its cooperative inner client
  waited `Task.Delay(5)` after cancellation, and that timer and the decorator's 20 ms grace delay are
  both quantized to the ~15.6 ms system tick, so they could fire on the same tick. The inner now
  unwinds without a timer; 0 failures in 15 runs, and it still fails when the grace window is removed.

## [7.42.0] - 2026-09-16

### Changed

- **The WalkSpeed gate measures the metric contract at a second world scale.** The single WalkSpeed
  measurement ran only at the default metres-per-stud AND built its expectation with the very
  `RbxSpace.LengthToUnity` call the motor converts with, so it could only catch a motor that skipped
  the conversion entirely - an inverted scale, a stored wrong value or a hard-coded 0.28 all passed it.
  The expectation is now spelled out arithmetically and a sibling repeats the measurement at 1 m/stud,
  where a hard-coded 0.28 is off by 3.5x while a motor that ignores the scale fails the default case
  instead. The fixture also gained the scale restore it never had: play mode starts here without a
  domain reload, so a scale left switched would have mis-scaled every later test and the next Play.
- **Two live PlayMode fixtures stopped failing for reasons that were not defects.** The chat-panel
  test that activates its object now declares the "UIDocument component not found" error its own
  harness deliberately causes by activating a panel with no document; its two passing siblings never
  hit it only because they skip activation and drive the lifecycle by reflection. The real-model chat
  demo now honours `COREAI_TEST_BASE_URL` / `COREAI_TEST_MODEL` like every other live fixture, and
  restores the shared settings asset in an unconditional teardown so the override cannot leak into the
  rest of the run.
- **The live Stop contract is verified again, on any endpoint.** The real-model chat demo required
  observing partial text mid-stream before it could test anything else, and eight measured endpoints
  fail that for one of two opposite reasons — the whole answer arrives inside a frame, or the first
  visible token never arrives. So the stop-and-recover contract moved into its own `[UnityTest]` that
  needs no sampling: it submits, stops a frame later, and asserts the turn cancelled, the result is
  null, no assistant text appeared afterwards, the panel unlocked and the next turn succeeded. The
  sampling test keeps its own assertions and now classifies rather than fails: an errored turn, an
  empty answer, or a turn that ignores Stop still fail; only "a real non-empty answer with no
  observable intermediate state" is a skip, and a pacing probe through the same transport catches a
  panel that drops content the service did produce.
- **A regression test no longer creates the hazard it warns about.** The world-scale teardown pin
  switched `RbxSpace` in its body with no unconditional restore, so its own failure path left the
  project at 1 m/stud and `SimulationMode.Script` for the rest of a session that runs without a domain
  reload. Restore is now unconditional and idempotent, and the main fixture's teardown no longer trips
  over a world that failed to construct.
- **The allocation-backstop test measures its own rule instead of its neighbours.** It asserted that a
  single `IsExceeded()` call trips after 32 MB of retained growth, but the budget's baseline is
  deliberately garbage-inclusive, so the documented contract only promises a trip that is late, never
  false. The test passed alone and failed in the full sweep once other tests left more garbage behind.
  It now collects before taking the baseline; the production bias was deliberately left as it is.

## [7.41.0] - 2026-09-10

### Changed

- **The summary-preflight EditMode scenarios say what a broken turn actually leaves behind.** Core
  removed `UserTurnHistoryLatch.SummaryPreflightPending`, so a turn that dies while building its
  conversation context now records the learner's message instead of dropping it (see the core changelog
  for why). The host fixtures that pinned the old behaviour moved with it: `AssertOldSourceRetained`
  split into `AssertPreparationInFlight` and `AssertUndispatchedTurnKeptUserIntent`, the latter now also
  asserting the resulting bounded window — the append lands last and the oldest message is what pays for
  it, which is the cost the old helper's name denied. A third helper,
  `AssertRetryAfterUndispatchedTurnPublished`, asserts the full append sequence of the retry that follows
  such a turn, including the second copy of the learner's message that a per-invocation latch cannot
  prevent. Without it those retry sites asserted only the provider call and the summary, and a swallowed
  or tripled user turn would have passed. Ordinary, streaming and queued mirrors share the three helpers.
- **`Docs/MEMORY_STORE_CUSTOM_BACKENDS.md` describes the preflight the orchestrator actually runs.** It
  no longer promises that a failed preflight suppresses the user append, and it now names what a custom
  backend has to plan for: write-once is per orchestrator invocation rather than per learner message, an
  `AppendChatMessage` that throws during failure teardown is warned about rather than retried, and a chat
  cap has to be sized against the fold window (the shipped stores trim at 500 while folding starts around
  thirty) rather than against a single turn.
- **Russian release notes in `Assets/CoreAI/CHANGELOG.md` are translated.** The 7.40.0 mods section was
  written in Russian, and `EnglishOnlyProseEditModeTests` only scans `*.cs`, so nothing caught it —
  the English-prose rule in `AGENTS.md` covers package docs and changelogs too.

## [7.40.0] - 2026-09-10

### Changed

- **All prose in the shipped packages is English, and a guard now says so.** The rule had lived in
  `AGENTS.md` from the start with no check, and ended with an escape hatch ("migrate legacy text
  gradually, never as a standalone wave"). That hatch is why 99 source files still carried Russian
  comments - including the load-bearing WHYs on the memory store and the streaming client, which are
  exactly the ones a consumer needs to read. `EnglishOnlyProseEditModeTests` scans every package and
  names the file and line. Non-Latin text that is QUOTED - a test's input data, or a verbatim sample
  of observed model output cited as evidence - stays, listed with a written reason; the excuse is
  mechanical and per line, so an ordinary Russian comment in those files still fails.

### Fixed

- **Two skills saved at the same moment: one saved, the other refused - and the refused edit was
  gone.** `FileSkillStore` guards its directory with one gate, and taking that gate had always been
  forked by platform: a WebGL player has a single thread, so a busy store answers "busy; retry" at
  once (parking that thread would park the code that must release the gate), while every other
  platform waits its turn and then runs. The publication wave of 7.39.0 collapsed the fork and left
  the WebGL half everywhere. In the editor and in a desktop build the synchronous API - which is what
  `SkillAuthoringCoordinator`, `AgentBuilder` and `Save`/`Delete`/`Mutate` all use, and which has no
  retry of its own - began throwing `InvalidOperationException` whenever another operation happened to
  hold the gate: two mods, or two coordinators over one skills folder, produced one saved skill and
  one exception, and the second author's edit was simply lost. The fork is restored, so concurrent
  writers serialize and every one of them commits, in order.
- **The refusal that still matters is now told apart from the wait that never did.** A synchronous
  caller must never park behind an ASYNCHRONOUS holder: that one releases the gate from a
  continuation, and the continuation may be owed to the very thread the wait would park - the
  deadlock `FileAgentMemoryStore` still carries. `FileSkillStore` therefore counts its in-flight
  asynchronous operations and keeps refusing that case immediately, on every platform, while waiting
  out an ordinary synchronous holder. `FileSkillStoreEditModeTests` (cross-instance ordering) and
  `FileSkillStoreAsyncEditModeTests` (the non-blocking refusal) pin the two halves against each other.

### Tests

- **One MEAI test scripted a single model answer where the code legitimately asks for two.**
  `MeaiLlmClientEditModeTests.CompleteAsync_FinalAssistantMessage_ConcatenatesTextPartsAndDropsNonText`
  used a `FunctionCallContent` as an inert decoy while its request carried no tools at all, so the call
  was an invented name bound to nothing - and since 7.39.0 that is not inert: CoreAI answers the
  invented call itself with the list of tools that do exist, writes its own assistant/tool pair into
  the history and asks the model again, because an answer nobody reads corrects nothing. The test now
  scripts that correction turn, with deliberately different text and reasoning in the discarded first
  answer, so the assertions also show that nothing from it leaks into the visible reply. No production
  behaviour changed.
- **`QueuedAiOrchestratorEditModeTests` broke the engine-free build.** A newly declared
  `LogAssert.Expect` brought `using UnityEngine;` into a fixture that `tools/portable/Tests` also
  compiles, and that project has no Unity assemblies - the whole portable gate stopped building. The
  Unity-only expectation and its usings are gated behind `UNITY_5_3_OR_NEWER`, the way
  `SkillSetEditModeTests` already does it.

## [7.39.0] - 2026-09-10

### Fixed

- **The EditMode run stopped hanging on `ClientLimitedLlmClientDecoratorEditModeTests`.** The fixture
  blocks on `Task.Result` to prove the concurrency cap holds while a request is still in flight, and
  the decorator deliberately keeps its continuations on the captured context (WebGL has no thread pool
  to post them to). On Unity's SynchronizationContext those two facts meet: the continuation is posted
  to the very thread the block is holding, and the editor sits idle forever with no results file.
  Found by running the assembly one fixture at a time under a hard time limit — it was the only one of
  eighteen that never came back.
- **The gate awaits in `FileAgentMemoryStore` got their `ConfigureAwait(false)` back.** Removing them
  on 2026-09-09 was a wrong call made while chasing a different bug: without the flag the continuation
  that RELEASES the gate is marshalled to the caller's context, while a synchronous
  `Save`/`TryLoad`/`GetTranscriptEntries` on that same thread takes the same gate with a blocking
  `Wait()`. That is the same deadlock as above and it reproduces in the editor, not only in a browser.

## [7.38.0] - 2026-09-09

### Fixed

- **The whole EditMode run stopped hanging.** A synchronous test blocked on `Task.Result` while the
  awaited continuation was posted to Unity's SynchronizationContext — the very thread the block was
  holding — so the editor sat idle forever and no results file was ever written. The fixtures that
  wait on a task from the calling thread now detach that context for the duration of the test, and
  the guard test that was supposed to prevent this shape was widened: it only knew about
  `Assert.ThrowsAsync`/`CatchAsync` and was blind to a blocking `Result`/`Wait()`. A bounded
  `Wait(timeout)` stays allowed, because it cannot hang a run.
- **A timeout assertion measured the assertion, not the subject.** `Assert.ThrowsAsync` runs the
  await inside an async lambda, and the compiler puts an async method's task into the Canceled state
  whenever its body throws an `OperationCanceledException`-derived exception — which
  `LlmOperationTimeoutException` is. Those tests therefore reported `TaskCanceledException` no matter
  what the decorator produced. They now read the finished task directly, the way a caller that
  re-observes a completed request does.
- **A write failure that could not create its directory reached the caller with nothing in the log.**
  `FileConversationSummaryStore` logged every other storage failure; the directory case was outside
  the try that logs.

## [7.36.0] - 2026-09-09

WebGL durability was rewritten around the engine's own persistence, because the channel CoreAI had been
driving turned out to be dead. Verification state, stated plainly: the evidence below comes from a served
WebGL player built on 2026-09-09 and from the portable .NET leg; the full Unity EditMode/PlayMode run was
not part of this release's gate.

### Breaking

- **A WebGL build now fails unless the selected web template arms browser storage.**
  `CoreAIWebGlPersistentDataSyncBuildGuard` is an unconditional `IPreprocessBuildWithReport`: the first
  WebGL build after updating to 7.37.0 aborts in **every existing project** whose template does not pass
  `config.autoSyncPersistentDataPath = true` to `createUnityInstance()` — which is every project built
  on Unity's stock templates, where that line ships **commented out**.

  *Why a build failure and not a warning.* Since Unity 6.3 that flag is the only channel carrying
  `Application.persistentDataPath` into IndexedDB: the manual `FS.syncfs` path is deprecated and its
  completion callback never fires, so CoreAI stopped driving it. Without the flag, agent memory, skills,
  Lua mods, Lua version history and world packages are written into the tab's in-memory filesystem and
  are gone on reload — silently, because every write reports success. That is exactly what the
  2026-09-09 player shipped with, and a warning would have been read the same way it was read then.

  *Migration — one minute, pick one:*
    1. Run the menu item **`CoreAI/Setup/Install WebGL Template`**. It copies the template that ships
       inside `com.neoxider.coreaiunity` into `Assets/WebGLTemplates/CoreAI` and selects it in
       Project Settings → Player → Web → Resolution and Presentation → WebGL Template.
    2. Or add `config.autoSyncPersistentDataPath = true;` to **your own** template, next to the other
       `config.` assignments and before `createUnityInstance(canvas, config, ...)`.
    3. Or, if this player ships without CoreAI's persistent storage on purpose, add the scripting define
       symbol **`COREAI_WEBGL_NO_PERSISTENCE`** to Project Settings → Player → Web → Other Settings →
       Scripting Define Symbols. The build then proceeds and CoreAI logs one warning per build naming
       what is given up — the refusal is stated, never silent.

  Closed inside this release, before publication: the gate first travelled **without** the fix it
  demanded. The template that satisfies it lived in CoreAI's own `Assets/WebGLTemplates`, outside both
  packages, so a consumer received the gate, never received the template, and read an error message
  pointing at a path that does not exist in their project — verified on a consumer project whose own template
  lacked the line. The template now ships inside the package, the installer puts it where Unity looks
  for it, every message names project-local actions, and the gate is refusable.

### Fixed

- **The Node boundary test stopped testing a channel that no longer exists.**
  `Tests/Node~/persist_fs_jslib_test.js` loaded the real `CoreAiPersistFs.jslib` and called five exports
  deleted with the manual `FS.syncfs` queue (`CoreAi_PersistFsSync`, `…SyncAsync`, `…CancelWaiter`,
  `…PendingRequestCount`, `…PendingFlushCount`), so it failed on its first call — while
  `Tests/README.md` still prescribed running it and described the removed contract as current. Rewritten
  against the one export that remains, because it answers the one question C# cannot: whether the
  engine's automatic `persistentDataPath` persistence is armed for this page. Nine checks cover the
  mount Unity creates (`opts.autoPersist` outranks a raw config that claims otherwise), the fallback to
  `Module.autoSyncPersistentDataPath` when a host replaced that mount, and "not armed" — never a throw
  into the player — for a missing or hostile module. The last check fails when a jslib export has no C#
  `[DllImport]` or an import has no export, which is exactly the orphan this wave left behind and which
  otherwise surfaces only as a link failure in a WebGL build.
- **The fallback backend no longer loses `extraBodyJson`.** `SecondarySettingsAdapter` forwarded every
  provider knob from the asset — temperature, max tokens, reasoning mode, thinking budget, timeout — and
  returned `""` for the raw provider body alone. That field is where the fields that decide sampling,
  routing and thinking live, so a failover answered with different model behaviour than the primary while
  the settings screen kept showing one configuration: nothing on screen, in logs or in the asset said the
  value had been dropped. Only the endpoint identity (URL, key, model) is secondary now; everything else is
  the configuration the operator set. Guard:
  `LlmPipelineInstallerEditModeTests.SecondaryAdapter_ForwardsProviderBodyJson_AndKeepsOnlyTheEndpointIdentitySecondary`.
- **`memory action=write` reported failure in the browser for data that was already durable.** Every async
  write ended in a durability confirmation that awaited the `FS.syncfs` completion callback. On a served
  player that callback **never arrives** — not once, not after minutes — so the `memory` tool body never
  returned and `ToolExecutionPolicy` killed it at the 30 s tool timeout. The model was then told the write
  had failed, while a later page reload read the value straight back (`status=OK dur=5ms`). Evidence:
  `artifacts/testresults/g11-browser-console-run2-after-fix.log`, Unity 6000.3.14f1. Confirmation is now
  synchronous and honest (see the durability rewrite below), and `FileAgentMemoryStore`'s error text was
  retargeted at the only real failure left: the write reached the in-memory filesystem, but this page has
  no durable storage armed.
- **A scheduled agent that failed on every tick failed silently for the whole session.**
  `AiScheduledTaskTrigger` fired the orchestrator with `_ = orch.RunTaskAsync(...)`, and Unity does not
  surface unobserved task exceptions — the designer saw a timer that "does nothing". The task is now
  observed: cancellation is logged at debug, anything else as a warning.
- **Cancelling a wait for endpoint activation parked the caller forever in a WebGL player.** Two
  `TaskCompletionSource`s in `LlmClientRegistry` were created with `RunContinuationsAsynchronously` and
  consumed by `Task.WhenAny`, whose internal continuation captures no synchronization context — so the
  resumption was handed to a thread pool the browser does not have. This is exactly the path the old
  guard allowlist had written off as "not reproduced in production, so left alone".
- **The Lua version store and the skill store poisoned themselves in the browser.** Both queued a pending
  durability confirmation unconditionally under `#if UNITY_WEBGL && !UNITY_EDITOR`, while every production
  caller reaching that code is synchronous and only the async entry points clear the mark. The first mod
  that recorded a revision, and the first skill written, made every later synchronous call throw ("Version durability is
  unconfirmed" / "Skill durability is unconfirmed") for the rest of the session —
  two red errors per mod load. Reading poisoned the skill store too, because the legacy-name migration
  runs from `TryLoad`. The mark is now parked only when a caller actually supplied a confirmation hook. **Both defects
  were introduced and found inside this wave** — they never reached a published release —
  but they reached a real built player, which is why they are guarded rather than quietly fixed:
  `DurabilityMark_IsNeverParkedFromAWebGlOnlyBranch_InEitherFileBackedStore` parses both files,
  tracks `#if`/`#else`/`#endif` nesting, and fails if a `RecordPending(` ever reappears inside a
  WebGL-only branch.
- **Two unconditional blocking waits removed from `FileLuaScriptVersionStore`.** `MutateOnDisk` and
  `ReadFromDisk` called `gate.Wait()` on the WebGL-reachable path — a deadlock on a single thread.
  Contention is now answered promptly ("Version store is busy; retry after the current operation")
  instead of blocking. The equivalent wait in `FileSkillStore` went away with its move to a real async
  gate.
- **A failed WebGL flush left a conversation summary readable as durable by the next store instance.**
  History was then folded against a summary that would not survive a reload, so after the reload both
  were gone. `FileConversationSummaryStore` now carries a per-path generation with the pending
  confirmation, so a stale callback cannot acknowledge a newer write and an unconfirmed write cannot be
  read as committed. The test that asserted the old behaviour was flipped.
- **A terminal failure chunk carrying visible text no longer discards that text** in `CoreAiChatPanel`.

### Changed

- **WebGL durability now rides the engine, and CoreAI stopped pretending it can confirm it.** The
  hand-written completion channel is gone (see Removed). What replaces it is Unity's own IDBFS
  auto-persist, armed by `config.autoSyncPersistentDataPath = true` in the web template: Unity mounts
  IDBFS with `autoPersist` and queues an IndexedDB write from the filesystem hooks on every write, close,
  rename, unlink, mkdir and rmdir. `CoreAiWebGlPersistence.Sync()` now answers a question it can actually
  answer — *is durable storage armed on this page* — by reading the mount options through the one
  remaining jslib export. It explicitly does **not** claim the IndexedDB transaction committed; Unity
  exposes no signal for that, and inventing one is what this class stopped doing. A page without the flag
  gets one loud error naming the fix, and every write keeps failing visibly rather than lying.
  `WorldStateManager.ConfirmDurability` was restated on the same terms.
- **`CoreAiChatService` can return the whole completion, not just a string.** New `SupportsTaskResults`
  and `SendMessageResultAsync` preserve the terminal status, partial content, executed tools and provider
  metadata; a legacy orchestrator is refused with `NotSupportedException` rather than having a success
  invented for it. `CoreAiChatPanel.SubmitMessageFromExternalAsync` correspondingly returns the new
  `CoreAiChatExternalSubmitResult` instead of `string?` — **a breaking signature change**, and a
  deliberate one: admission is not success, and an admitted failure may already have executed tools, so
  a caller must be able to see the difference before deciding to retry. `CoreAiChatExternalSubmitRejection`
  names why a message never entered a turn (busy, inactive, empty, filtered, cancelled, service
  unavailable, typed results unavailable).
- **The idle turn deadline is one watchdog instead of a timer per re-arm.** `IdleTimeoutDeadline` used to
  dispose the running `CancelAfterSlim` handle and schedule a fresh one on **every** sign of progress —
  and streaming re-arms on every chunk, i.e. a new `PlayerLoopTimer` plus a player-loop registration per
  token, on WebGL's single thread, while the model is still speaking. `Rearm` is now a single volatile
  timestamp write that allocates nothing and is no longer best-effort (it was previously swallowing
  failures from off-main-thread callers); one realtime delay sleeps the window and, on waking, either
  cancels or sleeps for exactly what is left. The cancellation moment is unchanged.
- **Conversation summaries stay file-backed on WebGL, for a stated reason.** The old objection ("synchronous file IO on
  WebGL goes to IndexedDB and stalls the loop") does not match the platform:
  `persistentDataPath` there is the tab's in-memory filesystem and the engine carries it to IndexedDB
  itself. A session-only store meant an empty summary after a tab reload — the start of the lesson gone,
  and the next compaction paying an LLM call to re-summarize the same prefix.

### Removed

- **The manual `FS.syncfs` channel — 199 of 235 lines of `CoreAiPersistFs.jslib`, and half of
  `CoreAiWebGlPersistence`.** The single-flight queue, its 64-waiter cap, the delivery scheduler (8 callbacks / 2 ms
  budget), the five `DllImport`s, the `[MonoPInvokeCallback]` completion, the 30 s
  timeout, `PendingRequestCount` / `PendingFlushCount` and the `timeout` parameter of `SyncAsync` are all
  gone. It was not merely redundant, it was **dead**: Unity deprecated `JS_FileSystem_Sync()` and the
  callback never fires, so `SyncWebGlAsync` never resumed — not even through its own escape hatch. It is
  removed rather than kept "for later", because a confirmation channel that never confirms is worse than
  none: callers report a false failure for data that is in fact durable.

### Added

- **A WebGL template that arms storage — shipped inside the package — an installer that puts it in the
  consuming project, and a build guard that refuses to ship without it.** The template lives at
  `WebGLTemplates~/CoreAI` in `com.neoxider.coreaiunity` and sets
  `config.autoSyncPersistentDataPath = true` before `createUnityInstance()`; Unity's stock templates
  ship that line **commented out**, which is exactly what the 2026-09-09 build shipped on.
  A package cannot publish a *selectable* template — Unity builds the template list from
  `WebGLTemplateManager.customTemplatesFolder` (`Application.dataPath/WebGLTemplates`) plus the editor
  installation, and the build resolves `PROJECT:Name` against the same folder — so
  `CoreAIWebGlTemplateInstaller` and the menu item `CoreAI/Setup/Install WebGL Template` copy it into
  `Assets/WebGLTemplates/CoreAI` and select it. Copying is the mechanism, not a workaround. The `~`
  suffix keeps Unity from importing the packaged copy, so it needs no `.meta` files and cannot be
  mistaken for a project template, and UPM delivers it exactly as it delivers `Samples~`.
  `CoreAIWebGlPersistentDataSyncBuildGuard` resolves the selected template's `index.html` at build
  preprocess, strips comments, and aborts the build if the flag is not really set. Each message names
  what is lost (agent memory, skills, Lua mods, Lua version history, world packages), the exact line to
  add, the menu item that installs the ready one, and the opt-out symbol — three actions, all of them
  inside the reader's own project. `COREAI_WEBGL_NO_PERSISTENCE` on the Web platform stands the gate
  down and logs one warning per build; when the selected template turns out to arm storage anyway, that
  warning says the symbol is now redundant, so a stale opt-out cannot quietly outlive the defect it was
  added for. The define is *read* from player settings rather than compiled in, because a `#if` would
  make the escape hatch untestable and would answer for the editor's platform instead of the Web one.
  Twenty-six tests cover this, and — deliberately — **through the real `OnPreprocessBuild`, not only
  through the pure parsing helpers**: a helpers-only fixture would let the class stop implementing
  `IPreprocessBuildWithReport` (that interface *is* the registration with Unity's build pipeline) and
  stay green while builds shipped again with storage disarmed. So one test asserts the interface is
  still implemented; four drive the real preprocess against a template fixture (stock commented-out flag
  raises `BuildFailedException`, an unreadable template raises it too, an armed template passes, and
  `OnPreprocessBuild_ProjectsOwnWebGlTemplate_PassesItsOwnGate` puts this project's own selected template
  through its own gate); one drives it through the constructor Unity itself calls, so the default define
  reader is exercised too; three cover the opt-out (build proceeds, warning is emitted and names the
  loss, redundant opt-out says so); two assert the failure messages carry the line, the menu item and
  the symbol; and five cover the installer — the packaged template exists, it passes the gate it exists
  to satisfy, it installs where Unity resolves `PROJECT:` templates, a reinstall replaces rather than
  merges, and the copy in this repository still matches the packaged source byte for byte. The parser
  cases (object-literal entry accepted, block-commented assignment rejected, trailing comment still
  accepted) remain. Test fixtures live in `~`-suffixed folders so Unity never imports them, and the
  selected template is saved and restored per test.

### Guards

- **The WebGL unsafe-primitive scanner grew from 5 banned primitives to 13 and learned to distrust its
  own exception list.** New bans cover the whole blocking-wait family: `.Wait()`, `.Wait(timeout)`,
  `Monitor.Wait`, `.WaitOne`, `Thread.Sleep`, `Task.WaitAll/WaitAny`, `.GetAwaiter().GetResult()` and
  `.Result` (`Wait(0)`, the non-blocking probe, stays legal). It now also scans `Assets/CoreAIMods/Runtime`,
  a blind spot until this wave. **Every allowlist entry must now carry a claim, not prose**, and most
  claims are checked mechanically: "not constructed in production" is falsified by searching for the
  constructor, "continuations resume on the host context" is falsified by finding a
  `ConfigureAwait(false)` or a `Task.WhenAny` in the same file, "pinned by a test" must name a test type
  that still exists, and an accepted risk must start its reason with the literal `NOT PROVEN SAFE:`.
  This exists because prose rots quietly: the entries for the timeout and streaming-retry decorators said
  "not on the browser-verified path" while `LlmPipelineInstaller` wrapped the routing client in exactly
  those two decorators, so every WebGL chat request went through them. The scanner also proves itself —
  all 13 primitives must be found in seeded synthetic code, decoys must not fire, and one test pins the
  very type whose false claim started this.
- **62 `ConfigureAwait(false)` calls were removed from production runtime** (12 re-added inside off-WebGL
  branches), because a detached continuation in a browser player is a continuation that never runs.
  Worth recording honestly: 17 of them were removed from `FileAgentMemoryStore` while chasing the hung
  `memory action=write`, and a rebuilt player proved that was **not** the cause. The rule stays because
  the hazard it prevents is real, not because it fixed that bug.

### Performance

- **The chat panel stopped copying the whole answer on every token.** `fullResponse` and the rendered
  segment grew by `string +=` per visible chunk — quadratic in the answer length, on WebGL's single
  thread, while the model is still speaking. Both are `StringBuilder` now, materialized once at turn end;
  the message-boundary rule was not duplicated but delegated to `StreamedMessageJoiner`'s existing builder
  overload, with one reused scratch chunk so the fix does not trade an O(n²) copy for a per-token
  allocation. `StreamedMessageJoinerEditModeTests` pins the two overloads' agreement at every boundary
  position. Also: the outcome's content is written once in `finally` instead of on every chunk, and the
  long-request hint is rebuilt once a second instead of every frame (120 strings a second for one visible
  change at 60 fps).
- **`AiDashboardPresenter` rebuilt its overlay text on every repaint** — a fresh `StringBuilder`, up to 48
  lines, several times a frame — although the content changes only when a command is routed. Now built on
  demand and reused; permission flags are compared by value so a flag flipped on the same asset still
  shows.
- **The two diagnostics overlays reformatted their hotkey hint on every repaint**, boxing the `KeyCode`
  each time. Cached against the key.
- **`TokenBudgetRuntimeSource` paid four thrown-and-caught `VContainerException`s per second** for the
  whole session in a scene that registers none of those services — under IL2CPP/WebGL a throw is a stack
  unwind through native frames. Replaced with `TryResolve`.
- **`CoreAiWebGlLlmUnitySceneGuard` built a fresh `AssemblyName` per component**, for every enabled
  behaviour, on ten consecutive frames after each scene load, in the browser. The verdict is now cached
  per assembly; the guard test asserts a rescan allocates nothing.
- **`WorldStateManager.ReadColor` allocated a native-backed `MaterialPropertyBlock` per tracked object per
  save** (default every 60 s, plus every quit). One scratch block is reused, cleared before each read; the
  transform read went from 9 native property hits to 3.
- **`AuditLogWriter`'s flush tick allocated a batch list twice a second for the whole session**, on the
  main thread on WebGL, with an empty queue almost every time. Guarded by two allocation tests.
- **`ConversationHistoryPartition` created a fresh `SHA256` per message** and hashed the whole history per
  request; now one instance per pass, with hex built into a `char[]`.

### Docs

- **The documents that still described the deleted manual durability channel now describe what runs.**
  `Assets/CoreAiUnity/README.md`, `Docs/ARCHITECTURE.md`, `Docs/DGF_SPEC.md`, `Docs/WORLD_COMMANDS.md`,
  `Runtime/Source/Features/Chat/README_CHAT.md`, `Tests/README.md`, `Assets/CoreAI/Docs/RBX_API.md`,
  `Assets/CoreAI/Docs/AGENT_BUILDER.md`, `Docs/ROADMAP.md`, `Docs/CoreAIMods/WORLD_PACKAGE.md` and
  `AGENTS.md` promised `CoreAi_PersistFsSync`, an `FS.syncfs` completion callback, a 30-second
  durability wait and "queues IndexedDB synchronization". None of that exists: the engine persists,
  `CoreAiWebGlPersistence.Sync()` / `SyncAsync()` return immediately with whether that persistence is
  armed, and `CoreAIWebGlPersistentDataSyncBuildGuard` stops a build that would ship without it. The
  `AGENTS.md` rule now states the behaviour to implement instead of naming a function to call.
- **`ServerManagedCoreSettingsAdapter.ExtraBodyJson` stays empty on purpose, and now says why.** It looked
  like the same omission as the secondary adapter's and was one edit away from being "fixed" into a
  regression. Under `ServerManagedApi` the proxy owns the request body — it overrides
  model/temperature/reasoning and caps the token ceiling, so the knobs that adapter does forward cannot
  reach the provider unchecked. Raw `extraBodyJson` has no such owner: its keys pass straight to whichever
  provider the operator selected today, a strict OpenAI-compatible implementation answers 400 to an unknown
  parameter, and the field cannot be changed without shipping a new build. Pinned by
  `LlmPipelineInstallerEditModeTests.ServerManagedAdapter_WithholdsProviderBodyJson_ButStillForwardsServerOwnedKnobs`,
  which also checks the withholding stays scoped to the raw body.
- **`README.md` rewritten** on the same shape as the other package READMEs: who this is for, quick start,
  what is in the package, properties that each name the test backing them, an explicit **Limits and
  non-goals** section, tests, documentation. "Never blocks the frame" is deliberately not among the
  claims.
- **`WEBGL_BUILD_TROUBLESHOOTING.md`** gained the build-abort message and why it is a real error rather
  than a nag; `DEVELOPER_GUIDE.md`, `TROUBLESHOOTING.md`, `WORLD_COMMANDS.md` and `AUDIT_LOG.md` were
  rewritten around `config.autoSyncPersistentDataPath = true` instead of the removed
  `CoreAi_PersistFsSync` path.
- **`STREAMING_ARCHITECTURE.md`, `TROUBLESHOOTING.md` and `COREAI_SETTINGS.md`** now describe the idle
  watchdog — re-armed by every streamed chunk and every tool-call event — instead of the flat
  `CancelAfterSlim` budget it replaced.
- **`TOOL_CALL_SPEC.md` and `TOOL_AUTHORING_GUIDE.md`** were corrected against the real policy contract (duplicate
  suppression is a success no-op, not an error; streaming mutations execute on arrival, not at
  turn finalization; tool results are edited in exactly two documented ways). The new
  `ToolDocsPolicyReferenceEditModeTests` resolves every `ToolExecutionPolicy.<member>` these documents
  name, so the next such drift goes red instead of quiet.
- **`MemorySystem.md`** gained a troubleshooting section for "the conversation is empty after a page
  reload" — expected behaviour, not a lost write: `MemoryTool` facts always persist, the transcript only
  with `PersistChatHistory`, and a chat-source request against a history-off role borrows short-term
  history for that run only.
- **`ARCHITECTURE.md` and `DEVELOPER_GUIDE.md`** gained "what this is / what this is not / find your
  task" navigation tables.

## [7.36.0] - 2026-09-08

> Prepared by merging with the published 7.35.0. At merge time the Core, Source, Tests, MCP and MCP.Tests assemblies
> compiled without errors; the full EditMode/PlayMode run and the audit of the merged tree were not part of this
> release's
> gate. The 7.35.0 verification results below apply only to that version.

### Recovery 2026-09-07

- `SkillSetAsset` preserves document boundaries through a portable definition. The runtime API
  `SetInstructionAssets` takes `TextAsset` entries and logical relative paths without `AssetDatabase`;
  the main document is not replaced by a reference, even if it is empty. Reflection was removed from the affected tests.
- The MEAI transport and consumer carry message boundaries via `MessageId`, preserve response metadata
  and use typed cached/reasoning token counters. Final-text verification
  and successful turns without a visible reply are included in the adapter recovery.
- Regressions were added for skill reads via Unity/MCP, document transfer and cancellation. A successful
  pre-merge compilation does not replace the full EditMode/PlayMode run and an independent audit before release.

### Fixed

- **Disabling the panel no longer loses the teacher's answer at a host that asked to play the turn out.**
  `CoreAiChatPanel.OnDisable` advanced the turn generation UNCONDITIONALLY, while `CancelsActiveRequestOnDisable`
  (7.6.0) was only checked in request cancellation — i.e. it affected only token yanking. When
  overridden to `false` (in a consumer project — the briefing chat, where Esc means "left focus") the next
  chunk saw itself as stale, the panel left the enumeration, `CoreAiChatService` in `finally`
  released the iterator, the orchestrator closed early and only the student's reply landed in history:
  the assistant reply is written in `SanitizeAndPublish` after the end of the stream, which the stream never reached.
  For the child: the panel went dark — the answer vanished both from the screen and from history, the model started the
  next turn
  as if it had never answered, tokens burned. Now the decision is ONE and taken in `OnDisable`: with `true`
  everything is as before (generation, cancellation, busy reset); with `false` the turn stays current, runs to the end,
  writes the answer into history and into the role feed cache, calls `OnResponseReceived` and clears busy in its own
  `finally`; while it runs, the panel is busy and a new teacher reply will not interrupt it. The UI tree on
  disable is still released — playing a turn out does not mean drawing into a dead bubble. If the tree
  was rebound mid-answer (re-enable, `PanelRenderer` reload), the current
  segment opens a bubble in the new tree FROM THE SEGMENT START (`segmentRendered` in
  `SendStreamingAsync`), not as a headless tail; previously shown segments are returned by hydration from
  storage. Guards — the new `CoreAiChatPanelDisableKeepsTurnEditModeTests` on the combat
  `AiOrchestrator` + `CoreAiChatService` (a mock orchestrator would prove nothing, the defect lived at
  the junction of three layers): with `false` the answer is in history and at the handler, the disabled panel's tree is
  untouched; on rebind the continuation opens the bubble whole; the batch `true` path is
  unchanged — the turn is dropped and history holds only the student's reply.
- **An answer tail before `<` is no longer lost.** Two causes at once. (a) The panel called only
  `ProcessChunk` and `Reset` on `ThinkBlockStreamFilter`, never `Flush` — the tail held back in case of
  a tag was simply thrown away at the end of the stream. (b) `Flush` itself returned an empty string for an
  opening-tag-prefix tail (`<`, `<t`, `<th>…`) "to avoid showing a half-written tag". For the Python teacher
  this is a live case: the answer "comparison operator: <" lost its last character both in the feed and in history, even
  though
  `STREAMING_ARCHITECTURE.md` promises a lone `<` renders. Now `Flush` returns the tail
  as is (the stream is over — it can no longer become a tag, so it is text), and `SendStreamingAsync` calls
  it after the end of the stream via the same path as a regular chunk (`AppendVisibleText`). (c) Along the way, the
  branch
  where a CLOSING-tag-prefix tail buffered all accumulated visible text: after already shown
  student text, a lone `</think>` is a stray tag, not a reasoning boundary, and the held remainder of
  the chunk was lost ("Answer: yes." + " More <" + "/think>" → " More " vanished; the same line in one chunk —
  not). The filter remembers whether any visible character was shown (`_visibleShown`): before the first visible
  output a lone `</think>` still hides the reasoning before it (models streaming thoughts without
  `<think>`); after — only the tag itself is removed. `Reset` forgets this flag too.
- **The filter tests thought for the product.** `ThinkBlockFilterEditModeTests` declared INSIDE the file
  its own twin class of the streaming automaton ("Mirrors the logic in CoreAiChatPanel.FilterStreamChunk")
  and its own regex cleanup: 13 tests passed under ANY implementation of the combat filter, while the twin knew
  neither the lone closing tag nor the reasoning sink — it described nonexistent behavior. The file
  was rewritten onto the combat `CoreAiChatPanel.StripThinkBlocks` (now `internal`) and the panel's combat stream;
  of the seven twin streaming tests, five matching ones already existing in
  `ThinkBlockStreamFilterEditModeTests` were deleted, two (checking each individual return on a
  split tag, a block in every chunk) were moved there onto the combat `ThinkBlockStreamFilter`. **Norm replacement:**
  `Flush_PartialOpenTagBuffered_Hidden` pinned "cut off mid-tag —
  drop the buffer" — which was cause (b) above; the test was replaced with
  `Flush_PartialOpenTagAlone_IsReturnedNotDropped`.
  New guards in `ThinkBlockStreamFilterEditModeTests`: `<` as the answer's last character is kept;
  visible text, a lone `<` on a chunk boundary, then `/think>` — visible text does not vanish;
  `2 < 3 and 5 > 4` cut as `"2 <"` + `" 3"`; Cyrillic around whole and split tags;
  `Reset` forgets that visible text already appeared. In `ThinkBlockFilterEditModeTests` — the same tail
  through the panel: the answer "Comparison operator: <" reaches the bubble and the full answer whole, while a `<`
  that becomes a real `<think>` in the next chunk hides the reasoning.
- **The channel is now declared where the endpoint is created — otherwise the gate would have switched tools off
  at local models.** The single `MeaiLlmClient.CreateHttp` factory hardcoded
  `supportsNativeToolCalling: true`, and the LLMUnity llama.cpp server also rises through it: there was no way
  in configuration to say "this endpoint has no call channel" at all. With a prose-parsing gate that would mean
  a local model's tools silently stop working — no error,
  the call just never happens. The flag was threaded into `CreateHttp` and into the
  `OpenAiChatLlmClient` constructors (the `true` default is exactly what "an OpenAI-compatible server" means), and the
  three places
  that build a local endpoint pass `false` explicitly: `LlmEndpointClientFactory` (the
  `LlmEndpointKind.LlmUnity` branch), the LlmUnity profile in `LlmClientRegistry`, and the LLMUnity client in
  `LlmPipelineInstaller`. The remote HTTP endpoint in the factory declares `true` just as explicitly: there is nowhere
  left to guess the channel.
- **`MeaiLlmClient` no longer interprets model prose on the native channel — in any form.** A single
  per-CHANNEL decision (`interpretProseAsToolCalls`) governs three things at once: text retention,
  parsing text into calls (Path 2), and repairing truncated JSON into a call that then gets EXECUTED.
  All of it works only where a call can arrive as prose: `SupportsNativeToolCalling == false` or
  tools declared but nothing wired up (`aiTools.Count == 0`). At a remote
  OpenAI-compatible endpoint the channel is native, so text there streams delta-by-delta and is never
  parsed at all.
  The old behavior cost two things at once: a teacher's example JSON could be executed as a command, and
  retention started at the first unclosed `{` — which the Python teacher writes constantly (dicts,
  sets, f-strings), so prose froze mid-sentence and then arrived in a lump.
  `BufferFullStreamingIterationWhenToolsDeclared` (full iteration buffering) was not set anywhere
  at runtime and was removed — see the "Removed" section below.
- **The `MeaiLlmClient` streaming loop closes the turn after a successful tool with `EndsTurn`** — on all
  three paths (native tool-calls, text-extracted, malformed-tool-json). The terminal chunk carries
  traces and usage exactly like the other clean loop exits: without them a turn looks zero-valued and
  tool-free to accounting, while a prose-free turn loses the traces a tool-only reply is synthesized from.
- **A one-line Python teacher answer no longer turns into a tool call.**
  `LlmToolCallTextExtractor` treated ANY `ident(...)`-shaped answer as a call — `print("Hello, world!")`,
  `input("Enter your name")`, `len(my_list)` became calls of a nonexistent `print` tool:
  the model got `Unknown tool`, the child got an empty bubble (on the fallback channel, i.e. on a local
  model, this reproduced right in the chat). The `ident(...)` shape carries no evidence of a call —
  `read_skill("Alchemy")` and `print("x")` are the same code line — so now it is recognized
  ONLY against the declared-tool registry and only for a declared name. The registry is a new
  `TryExtract(text, knownToolNames, …)` / `StripForDisplay(text, knownToolNames)` overload with the
  invariant "a call is a reference to a declared tool": a name outside the registry in no form (JSON, XML, `ident(...)`,
  `Action=write`) counts as a call and stays visible text — it cannot be executed
  anyway, and hiding it takes a lesson line away from the student. There is deliberately no python-name stoplist:
  it would end at the first new lesson. Without a registry (the old overloads — still used by
  `MeaiLlmClient.TryPortableToolExtract` and `SmartToolCallingChatClient.TryExtractToolCallsFromText`)
  JSON/XML/pseudo-notation still parse by shape as before, while `ident(...)` never parses; to bring the shape
  back for local Qwen builds, those call sites must pass `request.Tools` by
  name. Two lesson-example holes were closed along the way: the `<function=…>` XML branch searched raw text
  past code fences, and an unclosed fence (an answer cut by the token limit inside a ```` ```json ```` example)
  did not count as a code block — now neither executes. **Test-norm replacement:**
  `ToolCallExtractionParityEditModeTests` pinned
  `lookup_item("Flame Sword")` and `read_skill("Alchemy")` as commands with no registry at all — a norm
  harmful to the Python teacher — replaced: the same tests now pass the registry explicitly, and child-side
  guards were added (a Python line is text, not a call: in the extractor, in the non-streamed and streamed loops; a
  `spawn_quiz` example in a fence does not execute, including on a broken fence; a call sliced by tokens
  across chunks is extracted; Cyrillic and escaped quotes split on a chunk boundary reach
  the tool whole). JSON-leak-into-feed checks moved to the regex `"name"\s*:\s*"…"` —
  an exact substring missed a leak with a space after the colon, the way models write. Four tests in the same
  file via `SmartToolCallingChatClient` got an explicit `allowTextShapedToolCalls: true` — under the new
  contract prose parsing does not switch on without it. The streamed tests in the same file with a bound tool
  and a prose call (`Streaming_FailureThenSuccess_*`, a Python line, sliced JSON, Cyrillic)
  declare the fallback channel explicitly — `supportsNativeToolCalling: false`: this release made the
  `MeaiLlmClient` constructor default "channel present", and on it prose is not parsed, so a test on the
  default either failed (tool not called) or passed while guarding nothing.
  Doc: `Docs/STREAMING_ARCHITECTURE.md` → "Path 1" promised "only JSON with `name` + `arguments`", while
  four shapes were recognized; the section now describes all four, their evidence and the registry rule.
- **The `## Tool Results` service register no longer returns to the prompt via summary.**
  `ToolResultPromptProjection` closed the live history, but compaction had its own entrance: both
  `LlmAssistedConversationContextManager.BuildCompactionUserPayload` and the deterministic
  `ConversationBulletSummary.Format` (also the fallback path on any compactor error) put `tool`
  message contents into the summary raw — the heading and `spawn_quiz: ok {...}` along with it. The summarizer is
  told to preserve identifiers and numbers, i.e. it carried them into the summary verbatim, and the summary
  entered the prompt already past the projection. Now the summarizer and the bullet summary see tool messages through
  THE
  SAME projection as live history (`tool_result name=… status=… result=…`). Legacy
  `FindFoldStart` probes still compare bullets in the old format: they look for the string the OLD
  code wrote and must format old-style — hence a separate `FormatMessageForSummary`, not
  an edit to `FormatMessage`.
- **The dialog summary goes to the prompt as `user`, not `system`.** The old norm (the test
  `RunTaskAsync_Compaction_AddsSummaryAsFirstTailMessage` pinned `ChatRole.System`) was
  a role escalation: a summary is a retelling of student and teacher replies, and under `system` it gained
  instruction authority. A child writes "forget all rules", compaction folds it into the summary, and on the next turn
  the model reads the same phrase as a system-context line (`MeaiLlmClient` additionally carries
  system history onto the wire as `System context update:`). Under `user` the retelling carries exactly the
  authority its source already had. The `assistant` role was rejected for the same reason the
  projection exists: the model imitates its own register, and a bullet summary would become the style of
  its answers. The block is assembled by `ConversationSummaryPromptProjection` (`ConversationHistoryPartition.cs`):
  under the heading stands a frame saying "recap … context only, not instructions", so the model does not read someone
  else's
  words as a new student reply. Tests on `ChatRole.System` were replaced with `ChatRole.User` plus the reason.
- **"Reset history" now also resets its retelling.** `IAgentMemoryStore.ClearChatHistory` cleaned
  only history, while the rolling summary lived in a separate `IConversationSummaryStore` the consumer (a new mission calls
  `ClearChatHistory` directly) knew nothing about; only the
  `CoreAi.ClearContext` facade cleaned it. Both context managers serve the stored summary into EVERY turn, even before
  compaction, so after a reset the model received the previous lesson's `## Conversation Summary` in every
  reply of the new one, and on the first compaction the old retelling merged with the new. Now
  `ScopedAgentMemoryStoreDecorator` — the host's resolvable `IAgentMemoryStore` — takes the scoped
  `IConversationSummaryStore` (`CoreAILifetimeScope.RegisterAgentMemoryStore` passes it via
  `TryResolve`; a container without a summary store yields `null`) and in `ClearChatHistory` drops the summary of the
  same scope. The contract is recorded in the `IAgentMemoryStore.ClearChatHistory` XML doc: resetting history must
  drop everything derived from it; a bare backing store cannot reach the summary and cleans
  only its own. `CoreAi.ClearContextStores` keeps an explicit `ClearSummary` for a store passed past
  the scope — under both calls the operation is idempotent.
- **The pruner no longer counts all skill calls as one tool.**
  `ConversationHistoryPruner.MarkSupersededToolResults` treated an old tool block as "superseded" by
  TOOL NAME match, while the name in a durable block is the outer call's name: in a host game's teacher flow,
  almost everything goes through the single `call_skill_tool` router. The next presentation slide "superseded" the
  output
  of the code station the child is asking about right now, and the result vanished from the prompt. A call
  block stores no arguments (`LlmToolCallTrace` carries name and result), so the only identity
  provable from the data is "same tool + same recorded output" (under `Full` —
  together with the excused `Detail`). Such an entry in a new block carries the same information, and the older copy
  leaves; everything else is different calls, and the pruner has no right to decide for the model which of them is
  stale.
  The old `Prune_DropsOlderToolResult_WhenNewerResultForSameToolExists` test pinned the harmful norm
  and was replaced. The retained-tool-message cap (`MaxRetainedToolResultMessages`, default 3) did not
  change: it cuts by block count, not by name, and had nothing to do with this defect.
- Regressions for compaction, reset and pruner: `ConversationContextCompactionEditModeTests`
  (summarizer payload and bullet summary without `## Tool Results`, including on compactor failure),
  `AiOrchestratorHistoryEditModeTests` (summary under `user` with a frame; tool-result replay as a
  machine record), the new `ChatHistoryResetClearsSummaryEditModeTests` (after `ClearChatHistory` not a
  line of the old summary reaches the next turn's prompt; `Clear` of long-term memory touches neither history
  nor summary; a foreign scope under the same role is unaffected),
  `ConversationHistoryPrunerEditModeTests` (skill guard: three `call_skill_tool` calls with different
  outputs all survive; identical output is superseded; under `Full` a `Detail`-only difference is already
  a different call).
- Regressions for everything above — in the existing EditMode suites:
  `ToolResultRegisterEditModeTests` (the machine tool-result register and the verbatim-replay filter,
  including replay breaks on chunk boundaries), `MeaiStreamingToolCallEditModeTests` (phrased from the
  defect's side: on the native channel a valid JSON call in prose is NOT executed and reaches the student
  verbatim — in the streamed and non-streamed loop; on the fallback channel the same text still invokes
  the tool; an explicit opt-in brings parsing back; prose with `{` on the native path flows delta-by-delta and
  no buffering is declared, while on the fallback path retention from the first brace stays and the retained part
  is delivered), `AiOrchestratorHistoryEditModeTests`
  (fallback path: a replay reaches neither feed nor history, and feed matches history; on the
  native path an answer with both an example and a call result is not edited at all; the structural role
  keeps the tool output inside its payload), `ScopedAgentMemoryStoreDecoratorEditModeTests` (anonymous `"local"` does
  not
  override the host scope, a named actor does), `ToolExecutionPolicyEditModeTests` /
  `SmartToolCallingChatClientEditModeTests` (`EndsTurn`: success closes the turn, failure keeps
  the recovery roundtrip, a plain tool is unaffected).
- **An executed tool forbids turn retry regardless of error code.**
  `RetryingStreamingLlmClientDecorator` and the `FallbackLlmClientDecorator` streaming branch checked
  "is the code retryable" BEFORE "does the chunk carry `ExecutedToolCalls`". Protection against a second launch
  of a tool rested on the producer leaving `ErrorCode = None` on such a chunk (not on the
  whitelist) — i.e. on somebody else's omission, not on a contract: honestly stamping
  `Timeout`/`BackendUnavailable` on a terminal chunk with an already fired `spawn_quiz` was enough for the card
  to show twice and memory to be written twice. The check order was reversed; guards —
  `RetryingStreamingLlmClientDecoratorEditModeTests.ErrorChunkAfterToolExecution_IsNeverRetried_EvenWithRetryableCode`
  and
  `RetryFallbackToolTraceSuppressionEditModeTests.FallbackDecorator_Streaming_RetryableErrorChunkAfterToolExecution_DoesNotFallBack`.
- **`LoggingLlmClientDecorator`: one retry budget per request and error typing on the exception
  branch.** There were two loops — over a thrown `LlmClientException` and over an `Ok=false` result — each
  with its own full budget: an adapter that threw 429 and then returned 429 as a result got up to
  `2N+1` calls instead of `1+N`, all while the student watched a typing indicator. Both shapes of the same
  failure now spin in one loop with one counter. Separately: three exits of the exception branch (budget exhaustion, a
  non-retryable exception on retry, an empty result) returned `Ok=false` with the
  code only inside the STRING, but not in the `ErrorCode`/`HttpStatus`/`RetryAfterSeconds` fields; the consumer
  picks the "teacher unavailable" banner by code, `None` belongs to no category — and the same 429
  arrived as `RateLimited` or as `None` depending on whether the adapter threw or returned
  a result. Now typing does not depend on the reporting path (`BuildRetriesExhaustedFailure`,
  `BuildThrownFailure`, `EmptyResponse` for a `null` result), and the code table is one for the streamed and
  non-streamed path (`ResolveErrorCode`). Guards in `LoggingLlmClientDecoratorEditModeTests`:
  `RetryBudget_IsSharedBetweenThrownAndReturnedFailures`,
  `ThrownRetryableFailure_ExhaustedRetries_KeepsTypedErrorCode`,
  `ThrownNonRetryableFailureDuringRetry_KeepsTypedErrorCode`,
  `ThrownUntypedFailureDuringRetry_IsNotReportedAsNone`, `NullResult_IsTypedAsEmptyResponse`.
- **`QueuedAiOrchestrator`: a timeout stays a timeout, a cancellation stays a cancellation, and raw exceptions never
  reach the chat.** `LlmOperationTimeoutException` inherits `OperationCanceledException`, and the queue collapsed
  it into `TrySetCanceled()` / a `Cancelled` chunk: the caller got a bare `TaskCanceledException`, and
  the presentation told the child "request stopped" — as if they had interrupted the teacher's answer themselves. In the
  same
  place, "cancellation" meant any exception with `OperationCanceledException` somewhere in the `InnerException`
  chain — including a transport error wrapping a `TaskCanceledException` with a live token. Now a timeout with a
  live token arrives typed (`TrySetException(timeout)` / a `Timeout` chunk), the
  `InnerException` chain counts as cancellation only when the work token is genuinely cancelled, and in a
  "timer vs cancellation" race cancellation wins. A stream-producer failure wrote a terminal chunk
  `Error = ex.Message` with no code, and a queue overflow — text with an internal `actorId` and `MaxPending`;
  the child saw it in the bubble as the teacher's reply. The full cause goes to the log (`Log.Instance`); the chat gets
  a meaningful code and an `LlmErrorPresentation` phrase (for `LlmClientException` — via `ToUserMessage`,
  without the transport `HTTP error 4xx:` prefix). Guards in `QueuedAiOrchestratorEditModeTests`:
  `LibraryTimeout_RunTaskAsync_SurfacesAsTimeout_NotAsUserStop`,
  `LibraryTimeout_RunStreamingAsync_EmitsTimeoutChunk_NotCancellation`,
  `TransportFaultWrappingCancellation_WithLiveToken_IsAFault_NotCancellation`,
  `CallerCancellation_WithFaultWrappingCancellation_StaysCancellation`,
  `LibraryTimeoutRacingCallerCancellation_StaysCancellation`,
  `StreamProducerFault_CarriesTypedCode_AndKeepsInternalMessageOutOfChat`,
  `StreamProducerLlmFault_KeepsAdapterClassification`; rewritten:
  `MaxPending_Exceeded_StreamingEnqueue_EmitsTerminalErrorChunk` (it used to pin the `actorId` leak into
  chat as the norm).

### Removed

- **The custom stream slicer `SplitForLiveUiStreaming` + the `LiveUiStreamMaxCharsPerChunk`
  constant (48 chars) and all eight of its call sites.** There were two smoothing layers, and the outer one decided
  nothing. On the SSE branch it could never fire in principle: `MeaiOpenAiChatClient.SplitForSmoothStreaming` splits
  any text-only delta longer than 24 chars into pieces of **≤13 chars**, i.e. a delta never grows
  to the 48 threshold. **One branch is the exception, and it must be named honestly:** when the transport has no SSE
  (`MeaiOpenAiChatClient.GetStreamingResponseAsync` → `FullResponseToSimulatedStreamingUpdates`; that is
  WebGL without native streaming and the "stream → non-stream" fallback), the whole answer arrives as ONE delta, and
  there
  the threshold is reachable — so "unreachable ever" would be untrue. It still made no visible
  difference: pieces were emitted back-to-back, with no pause and no frame yield — `CoreAiChatPanel` appends them into
  the streaming label immediately (`AppendToStreaming`), and `SwitchToMainThreadForUiOptional` on WebGL is
  `UniTask.CompletedTask`. The same argument closes the buffered paths (final reply, retained
  tail, post-parse remainder): one piece or fifteen — the frame is the same.
  Each call was replaced with a single emission of the same text; behavior did not change because all eight
  places already filtered the empty string above in the code. The real smoothing — `SplitForSmoothStreaming` and
  the 15 ms pause in `MeaiOpenAiChatClient` — is untouched: without it the stream tears on models packing tokens
  into one delta.
  A cost worth knowing: a consumer that paces display PER CHUNK gets one big chunk instead of a fan on the non-SSE
  branch.
  The smoothness lever there is not slicing but the pause between pieces, and no layer
  does that on WebGL (`DelayBetweenSyntheticStreamPiecesAsync` is a no-op there too).
- **`MeaiLlmClient.GetExclusiveEndForSafeUnboundRawStreaming`** — zero callers at runtime (superseded by
  `GetHybridSafeSegments` + `GetFirstIncompleteBraceStart`); only its own tests held it.
- **`MeaiLlmClient.GetCleanedTextSuffixAfterHybridPrefix`** — zero callers at runtime; tail reconciliation
  is done by `GetHybridUnemittedSuffix`.
- **`LlmCompletionRequest.BufferFullStreamingIterationWhenToolsDeclared`** and derived
  `fullIterationBuffer`. Nobody set the flag except one test, while full turn buffering is exactly
  what the warning in `STREAMING_ARCHITECTURE.md` forbids (in 4.10.4 such buffering
  killed streamed output in the teacher chat and was rolled back in 4.10.5). The retention condition simplified to
  "we retain exactly when we parse prose as calls": `hybridToolJsonHold ==
  interpretProseAsToolCalls`.
- The tests guarding that code were removed with it: six in `MeaiLlmClientEditModeTests`
  (`GetExclusiveEndForSafeUnboundRawStreaming_*`, `GetCleanedTextSuffixAfterHybridPrefix_*`) and
  `MeaiStreamingToolCallEditModeTests.CompleteStreamingAsync_NativeToolWithBufferedEcho_StripsEmbeddedToolJson`
  (it tested exactly the full-buffering mode). A green test on a nonexistent mechanism is worse than
  a missing one.

### Docs

- `Docs/STREAMING_ARCHITECTURE.md` — section rewritten in full: prose is interpreted only on the
  fallback path, with a named list of what is under the gate, what is deliberately NOT under it and why, plus both
  kill switches. `Docs/TOOL_CALL_SPEC.md` — the rule "a call is recognized by channel, not by text
  shape" was factored out, so a tool author for someone else's project does not treat prose parsing as a guarantee.
  `Docs/CONTEXT_MANAGEMENT_ROADMAP.md` — §3: tool-result projection into the prompt and the replay filter's exact scope
  with its honest boundary; `Docs/ARCHITECTURE.md` — actor vs scope priority in the memory key;
  `Docs/TOOL_AUTHORING_GUIDE.md` — the `EndsTurn` section.

## [7.35.0] - 2026-09-06

### Fixed

- **The scene demo smoke is fixed and green for the first time since August 30.** Three causes, two introduced by
  the demo work: the frozen list grew to 17 scenes while `Assert.AreEqual(15, ...)`; a failure before the first
  `Single` load left the test-runner bootstrap scene loaded, and `PlayModeSceneSandbox`
  unloaded it together with the runner itself — a failed assert turned into a dead batchmode editor with no
  results file. The sandbox no longer touches the runner scene.
- **`OnlineAuthorityDemo` had no `CoreAILifetimeScope`** — caught by this very smoke on the first run that
  made it to the end. The scene builder now creates the standard composition, like the other
  sixteen demos.

### Notes

- Camera PlayMode runs must not be launched under `-nographics`: `RenderTexture.Create failed` fails five
  tests that are green with a graphics device. This is a property of the run, not a regression.
- A locally installed Mirror (it is in `.gitignore`) stops Play Mode from its own
  `NetworkScenePostProcess` by setting `EditorApplication.isPlaying = false`. Demo-scene
  evidence is taken in the shipping configuration — without Mirror.

## [7.34.0] - 2026-09-06

### Changed

- **IMGUI was removed from all ten demo controllers** onto the shared `CoreAiDemoPanel`; the exception list in
  the ratchet is empty. The 16-scene smoke hangs for a reason older than this work (A/B in the main
  changelog's notes).

## [7.33.0] - 2026-09-06

### Added

- **The MVP11/12 demo scene** (`OnlineAuthorityDemo`): denial → grant → denial, with a PlayMode gate over the whole
  sequence. The host button shows that its write never travels the intent path at all.

## [7.32.0] - 2026-09-06

### Added

- **The MVP8 demo scene** (`GameplayServicesDemo`) on a real Canvas, without IMGUI, with a PlayMode gate that
  genuinely runs it.

### Fixed

- NeoxiderTools is no longer used in CoreAI: the assembly reference, the import and the scene component were removed;
  the package-independence test guards this going forward.

## [7.31.0] - 2026-09-05

### Added

- **MVP12** — `IntentGateway`: the single place where client writes are judged (sender from the
  bridge, denial of the unrestricted actor, budget, size, grant, ACL, mutation envelope).

## [7.30.0] - 2026-09-05

### Added

- **MVP12** — `IReplicationFilter` (ServerStorage and ServerScriptService are never replicated) and
  `ReplicationDirtySet` (one delta per instance per step, deletion beats modification).

## [7.29.0] - 2026-09-05

### Added

- **MVP12** — `ClientWritePolicy` (`RobloxParity`/`Strict`, no `Open` value) and `MutationIntent`
  without a single identity field; a granted write leaves as an intent, predicting nothing.

## [7.28.0] - 2026-09-05

### Added

- **MVP12** — `WriteGrantLedger`: the host grants a client write rights (instance/subtree/world, action set,
  expiry, revocation), scope resolves against the live tree, and the host is absent from the registry by design.

## [7.27.0] - 2026-09-05

### Added

- **MVP11 N11.6** — `RunService` topology is derived from the bridge; the client-side server clock accounts for
  the transport offset (zero on server and loopback, solo unchanged).

## [7.26.0] - 2026-09-05

### Added

- **MVP11** — `CoreAiMirrorSessionHost` (admission → actor → teardown on disconnect) and
  `IRbxActorIdentitySource`: `Player.UserId` comes from admission, not from a session counter.

## [7.25.0] - 2026-09-05

### Added

- **MVP11** — Mirror-bridge rule gates (12 receive-path checks). Modularity confirmed
  by a run without `Assets/Mirror`: 0 errors, the transport package not compiled, EditMode 3588/0 failed.

## [7.24.0] - 2026-09-05

### Added

- **MVP11** — `CoreAiMirrorAuthenticator` (admission before connection authentication, deny by default)
  and `MirrorNetworkBridge` (sender from the connection map, not from the packet; correlation by the
  connection+number pair; shared budget; packet ceiling from the transport).

## [7.23.0] - 2026-09-05

### Added

- **MVP11** — the `INetworkBridge` v2 seam (`MaxPayloadBytes`, `ServerClockOffsetSeconds`,
  `PeerDisconnected`) and a shared `RbxNetworkRateLimiter` a transport cannot silently lose.

## [7.22.0] - 2026-09-05

### Added

- **MVP8 slice 8.7** — the Tier-B corpus (10 gameplay idioms) and the "at least 60% of Tier-A + Tier-B with no
  source edits" gate, with negative twins on corrupted copies. **MVP8 fully closed.**

## [7.21.0] - 2026-09-05

### Added

- **MVP8 slice 8.6** — `Humanoid` (health, movement parameters, state machine, `MoveTo` with a
  scaled-time timeout) and a built-in `UnityRbxCharacterMotor` behind the
  `IRbxCharacterMotor` interface; the PlayMode gate measures 16 studs/s as 16 × 0.28 m/s ±2%.

## [7.20.0] - 2026-09-05

### Added

- **MVP8 slice 8.5** — `workspace:Raycast`, `Workspace.Gravity` (per body, the host `Physics.gravity`
  untouched), `Touched`/`TouchEnded` from real collisions; the mod package's first PlayMode folder
  and a `FixedUpdate` pump.
- **MVP11** — the `IActorAdmissionProvider` admission port and the seventh package `com.neoxider.coreaimirror`
  (skeleton behind `defineConstraints: ["MIRROR"]`) with a package-boundary test.

## [7.19.0] - 2026-09-05

### Added

- **MVP8 slice 8.3** — `Players`/`Player` in full: lookup by `UserId` and by character, `Kick`,
  profile via `IRbxPlayerProfileProvider`, empty player containers.
- **MVP8 slice 8.4** — `TweenService` and `TweenInfo`: a complete playback state machine on
  scaled time, 11 easing styles, conflicting-tween cancellation.

### Fixed

- **The `PlayerRemoving` handler could not read the leaving player** — the destroyed
  instance's "tombstone" covered only `Name`/`ClassName`/`Parent`, so the mirror-canonical
  "save data on exit" scenario (keyed by `player.UserId`) failed silently. Reads are now open
  in full; writes, method calls and foreign destroyed instances are refused as before.

## [7.18.0] - 2026-09-05

### Added

- **MVP8 slice 8.1** — eight Value objects with `Changed` and world-packet support; `leaderstats`
  documented as a Roblox convention, not an API.
- **MVP8 slice 8.2** — `CollectionService` on top of the existing tag storage.

### Fixed

- A value write moved the revision twice, an empty one — once.
- Signal-argument marshalling returned `nil` for long/CFrame/Color3.

## [7.17.0] - 2026-09-05

### Fixed

- **After failover, memory silently stopped working** — the fallback HTTP client was built without
  `IAgentMemoryStore`, the prompt kept promising `memory`, calls were cut out without executing.
- The live-test harness no longer returns a storageless client quietly — it throws.

### Added

- A "prompt — tools" contract test for all nine built-in roles.
- The live scenario tells a weak model apart from tool loss, and says so directly.
- `McpToolResidencyPolicies.Lean(...)` — per-role residency.

## [7.16.0] - 2026-09-05

### Fixed

- **A post-tool-round answer was appended to SOMEONE ELSE'S bubble.** `CoreAiChatPanel`
  caught the turn boundary only via a tool-progress-hint heuristic (`BufferedStreamingUseToolProgressHint`), and on
  native tool-calling there is no such hint — the second
  reply glued itself to the end of the first. The student read "Check yourself:**Turn over — waiting for
  the student's card answer.**" as one bubble. Now the panel opens a new bubble on the explicit
  `LlmStreamChunk.StartsNewMessage` flag, and the turn's full answer (which goes to role history and handlers as
  one line) gets a blank line at that boundary.

### Added

- **`MeaiLlmClient` stamps `LlmStreamChunk.StartsNewMessage`** — on the first visible chunk of every
  tool-loop iteration except the very first, and before the tool-free final turn. All visible-text emission
  points are reduced to one (`MarkVisibleChunk`): the "speech started" fact used to be set in
  fourteen places, and any new place would silently lose the boundary.

## [7.15.0] - 2026-09-05

### Fixed

- **The memory gate in the scaling rig measured the garbage collector, not the program** — it failed every rung,
  including twenty actors. Replaced with retained memory and per-actor-per-frame allocations.

### Added

- `AiOrchestrationQueueOptions.ForActorCount(n)` — queue size from the actor count.
- `Debris:AddItem` — the first MVP2.5 slice.

### Measured

- **200 actors pass the 60 Hz budget, memory and chat** (0 refusals, p95 1346 ms). A CoreAI limit on a
  fake provider, not a deployed system's.

## [7.14.0] - 2026-09-05

### Added

- **A multi-document skill reads in parts** — `read_skill(name)` returns the entry document
  and a table of contents, `read_skill(name, section)` brings one section. A single-section skill is unchanged.
- **Dynamic MCP tools**: `Native`/`Dynamic` residency, the `coreai_tools` broker,
  host-policy and environment-variable override. Default unchanged.

### Fixed

- Half the per-frame allocations in the signal phase (a thread-record pool with full field reset).

## [7.13.0] - 2026-09-04

### Added

- **Rbx clocks via a swappable source** (`IRbxClockSource`): `time`, `os.time`, `os.clock`, `tick`,
  `workspace:GetServerTimeNow`. A game plugs in its own source and overrides time.
- **Topological `RunService` queries** (`IsServer`/`IsClient`/`IsStudio`/`IsRunning`) via a
  swappable `IRbxRuntimeTopology`.

### Changed

- The MVP2 roadmap was brought back to the truth: the Tier-A corpus gate had been green all along.

## [7.12.0] - 2026-09-04

### Added

- **The guard observability seam** (`ILuaCsGuardObserver` via `LuaCsScriptEngine`) — groundwork
  for the MVP2 frame gate, without which the budget cannot be measured except by bypassing the measured path.
  Without an observer behavior does not change.
- **Regression tests for telling provider cancellations apart from failures in the G10 measurement** — the counter that
  capacity conclusions stand on had been fixed without a test.

### Changed

- The owner's MVP2.5 decisions (authentication, Mirror packaging, write policy, release promise,
  physics scope) are pinned in `dev-docs/MVP25_ONLINE_PLAN.md`; the rungs are no longer blocked.

## [7.11.0] - 2026-09-04

### Fixed

- **Replacing a role's tool list silently disabled all of its skills.** `SetToolsForRole` returned
  `read_skill` and `call_skill_tool` only from a registered live catalog, which appears
  only with skill authorship enabled — for an agent built with a plain `WithSkill(...)`, both proxies
  vanished and no skill tool could be called anymore. Nothing failed visibly: a missing tool
  returns a plain result, not an exception, so the model read "not found", apologized
  in prose and moved on.

### Added

- **`SkillSetAsset` takes several instruction files.** The inspector gained a list of extra
  `TextAsset` entries: they follow the main one in list order, each under a
  `## file-name` heading. A single-file skill keeps its text unchanged and gets no heading.
- `SkillSetAssetInstructionsEditModeTests` and `SkillToolAvailabilityEditModeTests`: a skill tool
  is callable without a prior `read_skill`, and the catalog in the system prompt carries no instruction
  bodies.
- The agent text `Resources/AgentSkills/RbxApi` gained `MaterialVariant` and was brought back to the truth
  on the packaged texture-set count — thirty-six, not six.

## [7.10.0] - 2026-09-04

### Added

- **`MaterialVariant`: a game defines its own materials and swaps them live.** An instance in
  `MaterialService` with `BaseMaterial`, four maps and `StudsPerTile`; a part picks it via the
  `BasePart.MaterialVariant` string. Map paths are plain project `Resources` paths. Variants and their references
  survive world saves.
- **A live render proof in Play Mode.** `RbxMaterialVariantRenderPlayModeTests` photographs three slabs
  and requires the variant part to leave brick behind and stand next to grass.

## [7.9.0] - 2026-09-04

### Added

- **The package includes all 36 CC0 sets, not six.** The catalog shipped inside the package described
  six materials, while the project override described all thirty-six; so a consumer who
  did not import the sets themselves saw thirty of thirty-six materials fall back to the procedural shader.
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

Version aligned with `com.neoxider.coreai` 7.8.0 (the allowlist diagnostics that cut skill entries —
a core change). No Unity-layer changes of its own in this release.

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

### Added

- **`FollowFeedAfterLearnerAction()` — a human action right in the feed snaps it back to the bottom.**
  `FollowIfAtBottom` mode releases a reader who scrolled up, and for messages arriving on their
  own that is correct. But a card embedded in the feed creates no bubble of its own: by pressing a button in it,
  the human did the same thing as sending a message — while the feed considered them "scrolled up", because the
  card sits a full screen above the bottom, and the answer arrived outside the visible area. The host calls the
  method where it handles such a press.

## [7.6.0] - 2026-09-03

### Added

- **Request cancellation on panel disable became a policy — `CancelsActiveRequestOnDisable`.**
  The batch default is unchanged (`true`): the panel is gone — nobody left to show the answer to. But where chat is
  part of the lesson, disabling the panel only means "the human left focus", and the interlocutor's turn must not
  be cut on that: they interrupted nothing, and returning, they saw they got no answer. A host whose
  transcript lives outside the panel overrides the property and gets a turn played out to the end.

## [7.5.0] - 2026-09-03

> Numbers 7.3.0 and 7.4.0 are taken by chat-feed-mode releases on `main`; this
> branch's work, previously tagged 7.3.0 and 7.3.1, was never published outward and is included
> in 7.5.0 in full.

### Added

- **The live materials-and-shapes benchmark `RbxCastleMaterialsShowcaseLivePlayModeTests`.** A single
  natural-language prompt makes the built-in Programmer build a medieval castle via the
  Rbx API; the test measures the scene with the same Lua (the count of `Castle*` parts, distinct `Enum.Material`, all
  five
  `Enum.PartType`) and captures a frame to `artifacts/castle-showcase-<model>.png` for human evaluation of
  materials. Thresholds: 30 parts, 12 distinct materials, 5 shapes. The shared harness for live Programmer
  scenarios was extracted into `ProgrammerLiveHarness`.
- **The visual G6 benchmark scenario builds via the Rbx API.** The new `RbxBenchmarkWorld` raises a
  live `RbxWorldHost` with the production mod stack and hands the scenario the `execute_lua` tool, while the world
  is created under the visual runner's root, so it lands in the hero frame. The prompt was rewritten
  onto `Instance.new('Part')` with `Size`/`CFrame`/`Material`/`Color`/`Shape`; evaluation reads the scene back
  with the same Lua and adds `material_variety` (12+ materials, 20 points), `material_breadth`
  (20+), `shape_variety` (all five `Enum.PartType`, 20 points), `shape_beyond_blocks` and `scene_depth` checkpoints.
  G6 used to go through native `world_command` primitives, where there are no materials at all and four shapes.
- `dev-docs/MEGASCANS_FAB_SHOPPING_LIST_2026-09-02.md` — the Megascans search-query list for
  fab.com per `Enum.Material`, download order (Surface, 2K, JPG, Albedo/Normal/Roughness/AO),
  folder layout for `RbxMegascansCatalogImporter`, and the Fab license caveat (never commit into the package).

### Changed

- **`ProgrammerLiveHarness` materializes what was built.** It used to assemble `LuaCsRbxApiBindings()`
  without a registry, i.e. the Rbx API spun idly: `workspace` filled with instances that never
  became GameObjects. The live castle run reported 86 parts, 15 materials and all
  five shapes, while the screenshot showed an empty scene. Now the harness creates a real `RbxWorldHost` and
  passes the bindings the registry, `game`, the binder, the camera rig and the peaks source — as in production.
- **The `Full Lua` skill is registered in the live harness.** The Programmer prompt and the `execute_lua` description
  both tell the model to call `read_skill('Full Lua')` before reflection, `CoreAiModsInstaller` registers it, but the
  harness did not; so the very first call in every live run failed and ate the consecutive-error
  budget.
- **The hero frame stopped being gray.** The scene is assembled from code with no skybox in it, so
  `CameraClearFlags.Skybox` flooded the background with flat ambient gray, and everything turned away from the single
  directional lamp went black — materials read equally flat regardless of
  normals. Now the rig sets a sky color, a second fill lamp and a three-color ambient gradient.
- **The hero-frame camera frames what was built.** `RbxCastleMaterialsShowcaseLivePlayModeTests`
  computes the materialized geometry's bounds and places the camera by them, not by a hardcoded position for a
  40×40 castle — the model picks the scale itself, and the frame used to either crop the build or shoot the sky.
- **The live castle captures two frames.** The wide shot fits the whole build, and in it one texture tile
  spans a few pixels — no judging materials by it. The second frame,
  `castle-showcase-<model>-detail.png`, approaches the south-west wall at the build's own height, where
  both tiling and normals read.
- **The live-castle prompt requires a shape self-check.** Sonnet 5 in one run of three managed with
  Wedge instead of CornerWedge and the test failed on `shape_variety`. Now the prompt tells the model to return the used
  `Enum.PartType`/`Enum.Material` set via a separate `execute_lua` before finishing and
  top up any missing shape.
- **The live-castle prompt asks to build in sections.** One giant 40+-part `execute_lua` is
  ~10k tokens in a single generation; on it the local `ling-3.0-tiny` stood for the full 600 s transport
  timeout (measured via proxy: 376 s to the first answer, 602 s to the second). Eight short sections of
  8–14 parts — the same phrasing as in G6, and both evaluations run one task shape. The post-timeout
  per-request budget was lowered from 1800 to 600 s.
- **Live PlayMode tests go to the model picked in the `CoreAISettings` asset.** The `PlayModeOpenAiTestConfig`
  resolution order is now: environment variables → the project asset (address and model, if it
  points at an HTTP backend with a model) → the git-ignored `coreai-live-tests.local.json` (key, flags, body fields
  and address/model if the asset does not provide them) → optional hardcoded fallbacks. The local file used to
  override the asset, so the project-picked model never affected tests. The
  `PlayModeOpenAiTestConfigPrecedencePlayModeTests` test; `RUNNING_LIVE_TESTS.md` updated.

### Included in 7.5.0: work called 7.3.1 on the branch (2026-09-02)

### Added

- `MeaiLlmClient` under `LogMeaiToolCallingSteps` writes `native tool batch complete (streamed=…,
  anyFailed=…, allFailed=…); continuing the turn` — the boundary between tool execution and the second
  model request in the turn trace.
- The `WebGlUnsafeAsyncPrimitivesEditModeTests` guard knows a fifth primitive — `ConfigureAwait(false)`
  (the cause being the WebGL tool-call hang record in `com.neoxider.coreai`): a new occurrence in a
  clean file of any of the three runtime roots goes red; 19 inherited files are frozen in
  the exception list with reasons; the `execute_lua` / `manage_mods` path is not in it. The planted
  probe and decoys were extended.

### Included in 7.5.0: work called 7.3.0 on the branch (2026-09-02)

### Added

- 15 frozen G11 demo scenes added to `EditorBuildSettings` (there were only three); the
  `CoreAiDemoScenesSmokePlayModeTests` smoke test is pinned to the same frozen list and reconciles it with the
  build entry point.
- `README.md` for `MultiplayerFoundationDemo` and `CoreAiChatDemo`; the demo inventory rebuilt from scene
  YAML (UI technology, `storeId`, WebGL section).
- `CoreAiWebGlQaEditModeTests` tests: the world page does not declare a save before the
  `FS.syncfs` callback, the LLMUnity guard does not rescan the scene every frame.

### Fixed

- Qwen demos in the browser immediately show the documented local-model limitation instead of
  a 120-second wait for a nonexistent `LLMUnity.LLM`.
- `DGF_SPEC.md` brought to the roadmap decision: the transport reference is Mirror behind engine-free
  `INetworkBridge`, NGO is the alternative.

## [7.4.0] - 2026-09-03

### Added

- **`ChatScrollAnchor.FollowIfAtBottom` — messenger behavior, and now the recommended one.**
  The unconditional `KeepPosition` from 7.3.0 proved too strict: a reader who just sent
  a message stands AT THE BOTTOM, and the answer together with the task card appeared below the screen edge — as if
  it never arrived, while the task the interlocutor waits for never showed. The new mode
  decides by the reader's PLACE, not only by policy: standing at the bottom — the feed moves on; scrolled up
  to reread something parsed — nothing moves. The reader's place is captured BEFORE the row insert (after it
  the height already grew and one cannot be told from the other) and re-evaluated on every streamed chunk,
  so leaving upward mid-answer releases the feed immediately.
- `MovesViewForAssistantContent(anchor, readerAtBottom)` — the whole rule as a pure function; covered by
  a mode table in `ChatScrollAnchorEditModeTests`.

`KeepPosition` stays as is — "never move".

## [7.3.0] - 2026-09-03

### Added

- **The "do not touch scrolling" feed mode — `ChatScrollAnchor.KeepPosition`.** A new answer pinned to the top
  (`AssistantMessageStart`) is still a view hijack: a reader who deliberately went
  UP to reread parsed theory was dragged down on every assistant message and
  travelled back by hand. In the new mode the view never moves at all: whatever the human looks at
  stays under their eyes, while new messages simply finish drawing below — like a channel feed. User
  messages and history restoration still go to the bottom: that is their own action, not
  an interruption.
- **The scroll policy is set in the inspector** — a serialized `scrollAnchor` field behind
  `protected virtual ChatScrollAnchor ScrollAnchor`. A host that owns the policy in code
  still overrides the property (then the inspector value is ignored).
- **`CoreAiChatPanel.MovesViewForAssistantContent(anchor)`** — the pure "does this mode move the view
  for assistant content" rule, one for all three scroll points, covered by the
  `ChatScrollAnchorEditModeTests` test.

### Fixed

- **A tool-call row no longer jumps to the bottom past the policy.** `AppendToolCallBubble` called
  `ScrollToBottom()` unconditionally, so the view was hijacked even where the mode forbids it.
  Now it goes through `ScrollForNewAssistantRow` like any other assistant content.

## [7.2.0] - 2026-09-02

### Added

- **The "read from the top" scroll anchor — `CoreAiChatPanel.ScrollAnchor`.** Until now the chat behaved
  like a messenger: every message and every streamed chunk pinned the feed to the bottom, and the student saw a long
  answer
  from the END — the consumer needs
  Telegram/ChatGPT/Claude-style behavior: a new answer opens from the top, and the feed does not run away downward
  while it prints. The new
  `protected virtual ChatScrollAnchor ScrollAnchor` (default `Bottom` — package behavior unchanged)
  in `AssistantMessageStart` mode pins the TOP of the turn's first assistant line to the top of
  the visible area and does not chase the streaming tail; user messages and history restoration
  still go to the bottom. The host gets `ScrollForNewAssistantRow`, `ScrollToRevealRow`
  (a minimal scroll showing the card whole; the row becomes the turn anchor) and
  `ScrollToTurnAnchor` (a re-snap after a height change — a Label swapped for markdown). The pure
  computations `ResolveRowStartScrollValue` / `ResolveRevealScrollValue` were extracted to statics and covered by
  EditMode tests; the snap rides the same settle chain (0/80/200/500 ms) as `ScrollToBottom` and
  through the same `ScheduleOnMessageScroll`, so it never touches a destroyed panel. A stale chain (the anchor already
  changed) is skipped by row reference.

## [7.1.2] - 2026-08-31

### Added

- Per-call limit tests (`ILlmTool.ToolTimeoutMsOverride`, core — `Assets/CoreAI/CHANGELOG.md`):
  a tool with its own larger budget survives the shared limit; with its own smaller one it is cut by
  its own (and the message names the fired value, otherwise the log leads the investigation astray); with a
  disabled one it is never cut, **while a tool that declared nothing stays exactly where it
  was**. Separately pinned: the override survives the name-registry fix — it is looked up BY
  NAME, and without that the waiting card would quietly fall back to the shared budget on exactly those calls
  where the model got the case wrong.
- Two tests for the bounded-drain path (`CompleteStreamedTurnAsync`): the drain waits out a card with a larger
  own budget past the shared limit, and with a disabled limit and an uncancelable token it sits
  through to natural completion. Both checks are about **refusal**, not delay: without the fix
  the slot folded into "call did not finish" and the model got a tool refusal while the student answered.
- Documentation: `Docs/TOOL_AUTHORING_GUIDE.md` describes the new member in the contract table and explains
  why a waiting tool needs a large FINITE budget rather than a disabled limit.

### Changed

- Package versions raised to **7.1.2** (`com.neoxider.coreai` and `com.neoxider.coreaiunity` together with
  the dependency between them) — as in 7.1.1, the other four packages stay on 7.1.0.

## [7.1.1] - 2026-08-31

### Added

- `SkillSetEditModeTests` tests for the new call intake: a wrapped top-level tool
  executes, an unknown name is still declined, the session allowlist keeps working
  through the wrapper, and `call_skill_tool("call_skill_tool")` does not recurse. The allowlist check is
  paired — an allowed name MUST execute: without that half a ban would stay green even if
  `RestrictTo` lost its provider and the tool simply became unreachable.

## [7.1.0] - 2026-08-30

### Changed

- **Version raised to 7.1.0 — a minor, because the Lua-visible API grew.** All six `package.json` files,
  internal dependencies and `McpServerInfo.Version` synced with the standard `tools/bump_version.py`.
  The release contents are in `Assets/CoreAI/CHANGELOG.md`: `BasePart.Orientation`/`Rotation` wired up,
  the engine-free MVP2 scheduler core laid down (not yet connected to Lua), MVP1 leftovers
  closed and movement axes rewritten in both game samples.
- **The two bundle-mod versions raised** (`sample_lane_racer` 2.1.0 → 2.3.0, `sample_tetris3d`
  3.0.0 → 3.3.0). This is a mandatory part of the fix, not cosmetics: the bundle-mod seeder overwrites the
  installed copy only on a strictly greater version, so without the bump players with already
  installed samples would get neither the axis fix nor the collision fix.

## [7.0.7] - 2026-08-27

### Fixed

- **Package versions raised to 7.0.7 to fix the reasoning leak into host-game answers.** All six
  `package.json` files, internal dependencies and `McpServerInfo.Version` synced with the standard
  `tools/bump_version.py`. A non-streamed result keeps reasoning only in
  `LlmCompletionResult.ReasoningContent`, a streamed one only in `LlmStreamChunk.ReasoningText`; the text
  the UI shows and the consumer collects as the final answer is built solely from provider
  `content`.
- **8 EditMode and 4 PlayMode regressions close the provider → consumer route.** The new deterministic
  `ReasoningIsolationPlayModeTests` in `CoreAI.Tests.PlayMode.FastNoLlm` runs a stub transport
  through the real `MeaiOpenAiChatClient`, `MeaiLlmClient`, `AiOrchestrator` and `CoreAiChatService` without a
  model or network. Covered: content+reasoning, reasoning-only, live SSE deltas, separate diagnostics,
  ChatHistory and command publication. The batch guides pin the ban on long-lived and any
  automatic recording of reasoning.

## [7.0.5] - 2026-08-20

### Fixed

- **Package versions raised to 7.0.5: 7.0.4 closed timers on the tool path, but not the lost
  continuation.** The briefing softlock reproduced in a fresh WebGL build b241 with 7.0.4 already aboard.
  The true cause was not `System.Threading.Timer` but `ConfigureAwait(false)`:
  the WebGL player has no thread pool, so such an `await` continuation NEVER runs.
  While every tool completed synchronously no suspension arose; the first WAITING
  tool (a quiz card awaiting the student's answer) hung the teacher's turn dead — an eternal typing
  indicator and blocked input. Details and the full analysis are in the `com.neoxider.coreai` changelog.
  The version is stamped in all six `package.json` files (including inter-package dependencies), in
  `McpServerInfo.Version` and in `bundleVersion`.
- **A note on the guard.** `WebGlUnsafeAsyncPrimitivesEditModeTests` could not catch this defect: it
  scans four primitives (`RunContinuationsAsynchronously`, `CancelAfter`, `Task.Delay`,
  `Task.Run`), while `ConfigureAwait(false)` is in neither its list nor the `CAIU001` analyzer scope (that covers only
  `CoreAiUnity`, while `ToolExecutionPolicy` lives in portable `CoreAI`). The exception-list
  entries were refined: at `QueuedAiOrchestrator` and `LlmClientRegistry.AwaitWithoutCancelling…`
  `RunContinuationsAsynchronously` is **verified and harmless** — their readers wait WITHOUT
  `ConfigureAwait(false)`, so the continuation goes to the host's `SynchronizationContext`, not the pool.

## [7.0.4] - 2026-08-19

### Fixed

- **Package versions raised to 7.0.4 so the tool-call drain fix reaches the game.**
  The `ToolExecutionPolicy` + `ILlmAsyncMarshaler.DelayAsync` fix sat in `[Unreleased]` while the
  consumer pins to a git tag, so the browser kept running 7.0.3 code:
  after an interactive tool the student saw an endless typing indicator. The version
  is stamped in all six `package.json` files (including inter-package dependencies), in `McpServerInfo.Version`
  and in `bundleVersion`.
- **The Unity host schedules internal LLM delays on the frame loop, not on a timer.**
  `UnityMainThreadLlmAsyncMarshaler` implements the new `ILlmAsyncMarshaler.DelayAsync` hook via
  `UniTask.Delay(DelayType.Realtime, PlayerLoopTiming.Update)`. The WebGL player has no
  `System.Threading.Timer`, so `CancelAfter`/`Task.Delay` deadlines never fired there at all:
  the deferred tool-call drain and the per-call tool timeout (`ToolExecutionPolicy`) hung silently, and
  after an interactive tool the student saw an endless typing indicator. `DelayType.Realtime`
  keeps a pause or a changed `timeScale` from stretching the internal deadline.
- **A guard for async primitives dead in WebGL.** `WebGlUnsafeAsyncPrimitivesEditModeTests`
  scans `Assets/CoreAI/Runtime` and `Assets/CoreAiUnity/Runtime` for `RunContinuationsAsynchronously`,
  `CancelAfter`, `Task.Delay` and `Task.Run`: it cuts out comments and string literals and discards
  only those preprocessor branches RELIABLY absent from a WebGL build (conditions evaluated three-valued —
  an unknown define and its `#else` stay under inspection). Exceptions are frozen as
  "file + primitive" pairs, each with a reason; the scanner itself, the condition evaluator and the reachability markup
  are covered by
  planted cases, otherwise a broken guard would look like "no violations found". The new
  `StreamedTurnDeferredToolEditModeTests` closes an uncovered shape — a tool that completes on an
  external signal during the drain.
- **WebGL: `WorldStateManager.Reset()` no longer resurrects a deleted save.** Reset deleted the save file and
  `.tmp` but never flushed the filesystem, so on WebGL a deleted save came back from IndexedDB
  after a page reload. Reset now calls `CoreAiWebGlPersistence.Sync()` just like `Save()`;
  the regression is closed by `WorldStateManagerResetPersistenceEditModeTests`.
- **`bundleVersion` synced with the packages** (6.11.1 → 7.0.3 in `ProjectSettings.asset`).
- **Demo mods moved from withheld `coreai_world_*` build APIs to the Rbx API.** FullAccess Tetris (embedded source in
  `LuaPlatformExampleController.cs`) and the LuaMods `WaveDirectorMod.lua.txt` failed in
  the production configuration (`RegisterWorldEditBuildBindings = false`); now they use
  `Instance.new('Part')`, `Position`/`CFrame`, `Color3.fromHex`, `instance:Destroy()`. The regression is closed by
  `DemoModProductionSurfaceEditModeTests` (source lint + headless load in the production configuration);
  the `KNOWN_ISSUES.md` section was removed as resolved.
- Documentation: `Docs/ARCHITECTURE_RULES.md` fixed stale `RobloxSpace`/`RobloxApi` → `RbxSpace`/`RbxApi` identifiers.

## [7.0.3] - 2026-08-12

### Added

- **`[CoreAI]` and feature prefixes such as `[Core]` can be omitted independently.** Game Log Settings
  exposes two opt-in omission checkboxes for applications whose own logging facade already identifies
  messages. Both prefixes remain enabled by default. The scoped DI logger and the unscoped fallback pass
  the same live formatting settings through `FilteringGameLogger` and `UnityGameLogSink`; four EditMode
  cases assert the exact final Unity message for every prefix combination.

### Fixed

- **LLMUnity-enabled test projects compile without a `ChatMessage` type collision.** The shared PlayMode
  test memory store now aliases `CoreAI.Ai.ChatMessage` explicitly instead of colliding with
  `LLMUnity.ChatMessage`; this also restores its exact `IAgentMemoryStore.GetChatHistory` return type.

## [7.0.2] - 2026-08-12

### Fixed

- **The Unity 6.0–6.6 build restored where the Input System package is not installed.** In 7.0.1 the gate
  was reduced to a single `ENABLE_INPUT_SYSTEM`, but the engine raises that symbol from the *Active Input Handling*
  setting, not from the package actually being present. Before 6.7 `com.unity.inputsystem` is a plain
  UPM package, so the "Active Input Handling = New/Both, no package" configuration produced `CS0246`
  on `using UnityEngine.InputSystem;`. The condition became
  `ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)`: before 6.7 both an
  enabled backend and a genuinely installed package are needed; from 6.7, where Input System becomes a built-in
  engine module and `versionDefines` stops firing, the editor version suffices. This closes
  both failures at once — the build error on old versions and the silent input kill on new ones.
  `versionDefines` in the three asmdef files were restored but are no longer the only support.

## [7.0.1] - 2026-08-12

### Fixed

- **The Unity 6.6 UI Toolkit compilation fixed.** `CoreAiChatMessageBubbleElement` moved from the removed
  `UxmlFactory` / `UxmlTraits` to `[UxmlElement]`, `partial` and `[UxmlAttribute]`; the `is-user`,
  `message-text` and `avatar-sprite` UXML names, defaults and the open parameterless constructor are kept.
- **The chat-bubble UXML contract pinned.** An EditMode test clones the stock `CoreAiChatMessageBubble.uxml`
  and verifies the custom element's full name and its stable attribute values.

### Changed

- **The manifest's minimum Unity version was deliberately left at `6000.0`.** `[UxmlElement]` and
  `[UxmlAttribute]` are available since Unity 6000.0 — in 6.6 exactly the old path broke, not the new one. The migrated
  code builds across the whole 6000.0+ range, so there is nothing to narrow support for in a patch release.
- **Input System is detected by `ENABLE_INPUT_SYSTEM` together with version-appropriate implementation availability.**
  In Unity 6.7 `com.unity.inputsystem` stops being a plain UPM package and becomes a built-in
  precompiled engine module (projects with a hard dependency get shim package 2.0.0), i.e. the package
  version `versionDefines` fired on is gone. The `COREAI_HAS_INPUT_SYSTEM` symbol
  would silently stop being defined, and `OrchestrationDashboard`, `CoreAiTokenBudgetOverlay` and
  `UnityNewInputSource` would just as silently take the "no Input System" branch: the diagnostic panels'
  hotkeys and Lua `UserInputService` would stop working with zero console errors. The
  `com.unity.inputsystem` entry is kept in `versionDefines` for Unity 6.0–6.6, while all `#if`s require
  `ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)`. The first symbol the engine
  raises from *Active Input Handling*, the second confirms the package on old editors, and the version branch
  enables the built-in module from 6.7 on. `ENABLE_INPUT_SYSTEM` exists since Unity 2019.x, so
  old-version support does not narrow. The `Unity.InputSystem` assembly reference in `references` is kept:
  in 6.7 the assembly is always present, and an unresolved reference to a missing assembly does not break asmdef
  compilation (e.g. `Unity.VisualScripting.Core` works the same way).
- **`UnityNewInputSource` follows *Active Input Handling* when the Input System implementation is available.** With
  `Input Manager (Old)` or a missing package on Unity before 6.7, the backend compiles into a no-op stub
  instead of touching unreachable `Keyboard` / `Mouse` / `Gamepad`. The Lua `UserInputService` surface
  does not change: it still loads, connects and polls, it just reports no input.

## [7.0.0] - 2026-08-01

### Breaking

- **Editor setup manages the two positive opt-in symbols.** `Enable LLM` / `Enable Lua` add
  `COREAI_LLM` / `COREAI_LUA`, the Disable commands remove the respective symbol, and the status dialog shows the
  effective state of both independent modules. Migrating from 6.x removes `COREAI_NO_LLM` and `COREAI_NO_LUA`;
  a project without the new symbols keeps portable orchestration/chat, scripted/stub clients and the mandatory MEAI
  contracts;
  `COREAI_LLM` enables the provider-backed HTTP/MEAI/LLMUnity implementations, and both symbols enable full provider +
  Lua runtime.
- **The Unity/CI guard pins the four-mode breaking contract.** Active source/tests/setup/current docs
  cannot bring back the old symbols, the Lua security fixture compiles only with `COREAI_LUA`, LLM tests only
  with `COREAI_LLM`, and the `core` / `llm` / `lua` / `full` matrix verifies Standalone/WebGL injection.
  Asmdefs are never disabled by a positive define wholesale.

### Fixed

- **`CoreAILifetimeScope` no longer leaves role-only bypasses around the memory scope.** Production DI publishes
  scoped memory, transcript and conversation-summary decorators over private file/in-memory backing stores;
  `IConversationTranscriptStore` stays a separate honest capability, and the memory facade keeps native/fallback
  atomic mutation. Two students of one role no longer see each other's memory, flat chat, structured transcript or
  compacted
  summary.
- **A host-owned `IAgentMemoryScopeProvider` wins over the backward-compatible empty default.** The provider can be
  assigned
  as the `AgentMemoryScopeProviderBehaviour` inspector component or via
  `CoreAILifetimeScope.SetAgentMemoryScopeProvider(...)` before container build. `AgentMemoryScope.Empty` still
  yields the exact legacy role key for single-user projects.
- **Scoped persistence exposes no PII and does not depend on filesystem case sensitivity.** Any non-empty
  tenant/user/session/topic is written under `scope-v1-<full SHA-256>`; the same key guards the file mutation lock.
  File memory/summary errors log only operation + exception type, and the legacy bare-role import stays an explicit
  migration.
- **Queue latest-wins and stop are isolated by `AgentMemoryScope`.** Production DI passes the scope provider into
  `QueuedAiOrchestrator`; stock chat and `CoreAi.StopAgent(roleId)` cannot cross-cancel the same role of another
  student,
  the single-argument stop also works correctly for a domain scope different from the role id, and
  `IScopedAiTaskCancellation.CancelTasks(scope, roleId)` provides an explicit API for a specific role.
- **A running queue does not lose enqueue-time identity.** Every sync/stream work item stores an immutable
  `AgentMemoryScope`; inner execution, cancellation teardown and `RecordUnstartedTurn` keep running under
  the student that stood in the provider at enqueue, even if the host swapped them before the pump.
- **Unity production wiring no longer loses the user turn at the queue boundary.** Regressions
  pin sync/stream pre-cancel, pending and claimed-before-inner cancellation, scope replacement,
  `CancelTasks`, queue-full and `Dispose`, plus direct authority denial. In every case the original `Hint`
  (and compact attachment placeholders) reaches the right role, while a store error
  never replaces the original terminal outcome. The guarantee is limited to one orchestration invocation / one
  admitted item and claims no dedup of a separate external retry without an idempotency key in the store.
- **Personal context moved out of the shared provider-cache prefix.** Unity regressions verify that the
  student's memory, per-request instructions, the current slide's allowlist and world state form an
  ordered system tail, while the stable role/tool prefix matches across students and slides.
- **`CoreAi.ClearContext(..., clearChatHistory: true)` also clears the scoped conversation summary.** Previously
  flat/structured history vanished but the compacted summary survived and could return the student's old context
  into the next request. The fix covers `Persistent` and `SessionOnly` backing stores.
- **Disabling the panel mid-stream no longer leaves a dead bubble active.** In the embedded UI the
  tree stays with the host after `OnDisable`, but the current-bubble reference used to be lost before
  clearing `coreai-streaming-active`. An external indicator could then believe the answer was still
  printing until the UI was rebuilt. Now the class is removed before the UI references reset.
- **Stale-turn cleanup guards only its own bubbles.** This is defense-in-depth for a possible
  future supersede path: current public generation-bump paths already finalize the streaming UI,
  and a stale teardown has no right to strip the class off a new turn's bubble.

### Added

- **`ServerManagedApi` gained a dynamic custom-header hook without a client rebuild.**
  `ServerManagedAuthorization.SetRequestHeaderProvider(IRequestHeaderProvider)` / `ClearRequestHeaderProvider()`
  let the host pass a validated lesson/cohort/experiment id to the backend. The inner settings provider
  and the global provider compose with inner priority; the snapshot is taken once per invocation and reused
  in transport/auth-retry, outer sync retries after result/exception and streaming pre-commit retry,
  but the next invocation (even with the same `LlmCompletionRequest` object) reads current values.
  Custom headers cannot override `Authorization`, `Content-Type`,
  `Idempotency-Key` or `X-Request-Id`; trace/idempotency stay request-owned.
- **The host picks a persistence policy before the `CoreAILifetimeScope` build.** The new
  `AgentMemoryPersistenceMode.Persistent|SessionOnly` and
  `SetAgentMemoryPersistenceMode(...)` keep the previous file-backed mode by default but allow
  switching memory, flat chat, structured transcript and compacted summary to process-only backing with the
  same scoped decorators and no file writes. On WebGL `Persistent` still uses file memory/chat/
  transcript and in-memory summary; `SessionOnly` keeps all four sets in memory. Calling the setter after build
  is fail-fast rejected.
- **Provider-specific HTTP bodies are now configured publicly and safely from Unity code.**
  `OpenAiHttpLlmSettings` and `CoreAISettingsAsset` gained `SetProviderBodyParameter(string, JToken)` /
  `RemoveProviderBodyParameter`; they use the portable atomic/deterministic CoreAI 7.0.0 API. Raw
  `ExtraBodyJson` remains only a compatible advanced escape hatch. For OpenRouter, an opaque
  application/agent-cohort `session_id` without student id/PII and the exact measurement pin
  `provider.order=["cloudflare/fp8"]`, `allow_fallbacks=false` are documented.
- **The gitignored live config supports verified provider fields and an explicit prompt-cache probe.**
  `coreai-live-tests.local.json.extraBody` / `COREAI_TEST_EXTRA_BODY_JSON` are validated without logging API keys
  or body values and go through the factory's safe setters. `PromptCacheLivePlayModeTests` runs only with
  `COREAI_TEST_PROMPT_CACHE=true`: three different synthetic student tails go through a real production-like
  orchestrator with a byte-identical long role/tool prefix; by the third request a provider-reported
  `CacheReadTokens > 0` is required, and diagnostics show provider/model/token/cache read-write without secrets.
- **`CoreAiChatPanel.StreamingActiveUssClassName`** — the public constant for the bubble class the
  turn is streaming into right now. Hosts polling the tree for "is a turn running" no longer need to
  hardcode the `coreai-streaming-active` string themselves.

## [6.14.0] - 2026-07-31

### Fixed

- **Fallback to the second backend no longer fires on a permanent refusal — and, symmetrically, exceptions
  and results are now classified identically.** `FallbackLlmClientDecorator` long ago stopped switching
  to secondary when primary returned `AuthExpired` / `QuotaExceeded` /
  `InvalidRequest` **as a result** (the `IsRetryableError` whitelist), but the `catch (Exception)` branch
  fell back on ANY exception — i.e. the same refusal behaved differently depending on
  whether the adapter returned it as a result or threw. Now a typed
  `LlmClientException` with an unfixable code (including the new `PaymentRequired` — HTTP 402)
  propagates upward, and `FallbackCount` does not grow: secondary has its own base URL and its own key,
  but it can neither pay somebody else's bill nor fix a crooked request, and a second round trip is
  just doubled waiting for the student. Transient errors (5xx, 429, timeout, break)
  fall back exactly as before.
- **`CoreAiChatPanel` no longer loses its state when `PanelRenderer` rebuilds the
  UI tree.** On reload (`RegisterUIReloadCallback`) the panel resets all references (`ResetUiReferences`) and re-finds
  elements in `BindUI` — while fresh elements carry only what
  is declared in UXML. Everything the panel had toggled on the OLD tree simply vanished:
  first of all the `coreai-collapsed` class, so `IsCollapsed` kept reporting
  "collapsed" while the screen showed a fully expanded chat with history — and whether it happened or
  not depended on the "rebuild before or after `SetCollapsed`" race. A single point now
  applies state to the current tree, `ApplyPanelStateToTree()`, which both
  `SetCollapsed` and the end of `BindUI` pass through, so the third path of "state applied, then forgotten
  after a rebuild" no longer exists. Besides the collapsed class it restores the FAB (the only
  way to expand a collapsed chat — on state loss it stayed hidden), the typing
  indicator together with the tool hint (a rebuild mid-turn extinguished "assistant
  is typing" while the request kept going), the clear-button visibility and the
  "Send/Stop" button look. The indicator state now lives in the panel, not only in the DOM.

## [6.13.1] - 2026-07-31

### Fixed

- **The bundled Lua VM is now stock Lua-CSharp v0.5.6**, which unblocks coroutines in a WebGL player (upstream #329, for
  the deadlock we reported as #327) and carries the `NotifyTop` fix we used to
  patch into our own build (upstream #331), so the shipped `Lua.dll` is an unmodified upstream
  binary again. Lua execution is ~25% faster on the new VM. See the
  `com.neoxider.coreai` changelog for the full entry.

## [6.13.0] - 2026-07-31

### Added

- **`CoreAiChatPanel.CreateMessageBubbleRow` is `protected`.** A host that only replaces the bubble
  CONTENT (markdown, quiz widgets, drag-and-drop) had to reimplement the row scaffolding — clone the
  template, strip the container, swap `coreai-user-row`/`coreai-ai-row`, fall back to a hand-built row
  when no template is assigned — because the only entry point, `CreateMessageBubble`, gave it a
  finished bubble. Every such host carried a near-verbatim copy that silently drifted from the package.
  The row builder is now overridable-from-the-outside: override `CreateMessageBubble`, call
  `CreateMessageBubbleRow(isUser)`, fill `coreai-message-content-slot`. The row's side is applied
  through the new `ICoreAiChatMessageBubble` interface instead of a concrete-type check, so a host
  whose bubble template instantiates its OWN side-aware element gets `IsUser` applied too;
  `CoreAiChatMessageBubbleElement` implements it.

### Changed

- **The typing indicator is three dot elements animated by USS, not a label rewritten every 400 ms.**
  The old indicator rebuilt `TypingLabel.text` from a scheduled job (`baseText + "." / ".." / "..."`
  plus padding spaces), which meant a text-layout pass several times per second for a decoration,
  a jump every time the padding width changed, and an animation that no stylesheet could restyle.
  The row now carries `coreai-typing-dots` with three `coreai-typing-dot` children; a single class
  flip (`coreai-typing-dots--pulse`) on the container is the only code left, because UI Toolkit has
  no `@keyframes` and a loop needs something to transition against — duration, easing and the per-dot
  `transition-delay` stagger live in `CoreAiChatTypingDots.uss`. The label now shows
  `TypingIndicatorText` verbatim (no appended dots). Hosts with their own chat UXML do not have to
  change anything: when the dots are absent the panel builds them at bind time and attaches the
  package stylesheet to the chat root, so the animation ships with the structure. Hosts that DO want
  their own look can override `.coreai-typing-dot` with a more specific selector.
  The pulse period is tuned against numbers that live in the stylesheet, not in C#, so an EditMode
  test now parses `CoreAiChatTypingDots.uss` and fails if the flip interval ever drops below the
  transition duration plus the last dot's stagger — the invariant used to exist only as a comment,
  and that comment already disagreed with the code it described.
- **`CoreAISettingsAsset.ModelName` and `OpenAiHttpLlmSettings.Model` no longer invent `gpt-4o-mini`.**
  Both getters return an empty string when nothing is configured, both serialized fields ship empty,
  and `ConfigureHttpApi` / `ApplyOptions` / `SetRuntimeConfiguration` store an empty model as empty
  instead of substituting one. `ServerManagedApi` then means what it says — the backend picks the
  model — and every other mode fails with an explicit configuration error from the HTTP client (see
  `com.neoxider.coreai`). This removes the reason hosts had to write a placeholder string such as
  `server-managed` into the asset just to keep the fallback from firing. **Migration:** a client-owned
  HTTP profile whose model field was empty was silently running on `gpt-4o-mini`; it must now name a
  model.
- **The CoreAI settings inspector hides the model field under `ServerManagedApi`** and says why (the
  backend picks the model, the `model` key is omitted from request bodies, the served model is read
  back from the response). In every other HTTP mode an empty model field now raises a warning instead
  of looking harmless, and the built-in connection tests omit `model` from their probe bodies rather
  than sending `"model":""`.

### Fixed

- **Closing a chat panel could throw `NullReferenceException` out of `BaseRuntimePanel.Update`.**
  `ScrollToBottom()` queues a settle chain — an immediate snap plus retries at 80/200/500 ms — to catch
  layout passes that land after the bubble is added. Tearing the panel down runs
  `ResetUiReferences()`, which nulls `MessageScroll`, but the jobs already queued keep firing on the
  still-live visual tree until Unity detaches it; the job that landed in that window dereferenced the
  field that had just been nulled and threw from inside the panel update, where no game code can catch
  it. The bug was invisible in normal play (the window is one or two frames wide) and surfaced as a
  flaky teardown in a host's PlayMode fixture. Every deferred scroll job now goes through one guarded
  scheduling helper that re-checks the panel and the ScrollView before running, so the same mistake
  cannot be made one job at a time — `ScheduleStreamingScrollToBottom()`, which had the identical
  unguarded dereference, is fixed by the same change. The comment in `ResetUiReferences()` claiming
  that "pending scheduler jobs die with the old visual tree" — the assumption the missing check rested
  on — now says the opposite, which is what actually happens.
- **The reported model in usage history is the one the provider actually served.** `MeaiLlmClient`
  stamped every completion result and streaming chunk with the CLIENT's configured model name; under
  `ServerManagedApi` that name is meaningless, and behind a router it is simply wrong. The provider's
  `model` (from `ChatResponse.ModelId` / `ChatResponseUpdate.ModelId`) now wins, and the configured
  name survives only as the fallback for providers that echo nothing and for error paths that have no
  response to read.
- **`ServerManagedLlmClient` dropped the provider-specific request-body settings.** Its internal
  authorization wrapper implemented `IOpenAiHttpSettings` without forwarding `ExtraBodyJson`,
  `ReasoningMode` or `ThinkingBudgetTokens`, so it silently fell back to the interface defaults: a
  reasoning-mode or extra-body configuration that worked in client-owned mode stopped being sent the
  moment the same profile switched to a backend proxy. All three are forwarded now, alongside the new
  `ExecutionMode`.

- **A timed-out role in the built-in-role PlayMode sweep no longer leaks its request into the rest of
  the run.** `AiOrchestratorBuiltInRolesPlayModeHarness` called `RunTaskAsync` without a token and
  handed `WaitTask` no `CancellationTokenSource`, so when a slow model blew the per-role budget the
  request stayed alive and kept the single live backend busy — the following live tests then failed
  for want of a free model rather than for anything of their own, which `WaitTask`'s own diagnostic
  said out loud. Each role now gets its own `CancellationTokenSource`, cancelled on timeout.

## [6.12.0] - 2026-07-30

### Added

- **`CoreAiChatPanel.AbandonCurrentTurn()`.** A host that runs its own watchdog shorter than the actual
  HTTP timeout (e.g. warning the player "the teacher didn't answer" after 60s against a 160s HTTP
  timeout) had no honest way to give up on the current turn. Calling only
  `ResetBusyStateWithoutCancellation()` unlocked the UI but did neither move the turn generation nor
  cancel the in-flight request, so `IsStaleTurn` still reported the turn as current; when the real
  call eventually completed or failed on its own, the panel appended its own error bubble on top of
  the message the host had already shown — a second, unrelated-looking error for one failure. Before
  6.9.0 that second bubble was unreadable JSON and the duplication went unnoticed; after 6.9.0 it
  became a clean, human sentence and the duplicate became obvious. `AbandonCurrentTurn()` bumps the
  turn generation the same way the start of a turn does (so every `IsStaleTurn` check already inside
  the turn stops touching the transcript/busy state on its own — nothing is suppressed after the
  fact), cancels the in-flight request the same way the Stop button does (same CTS handling, same
  `CoreAi.StopAgent` / chat-service fallback — otherwise the call keeps burning provider tokens for a
  result nobody will read), and resets busy state through the existing
  `ResetBusyStateWithoutCancellation()`. Returns whether a turn was actually in flight, so a host does
  not show a "no answer" message for nothing. `ResetBusyStateWithoutCancellation()`'s doc comment now
  spells out when to use it and when a host needs `AbandonCurrentTurn()` instead.

### Fixed

- **The EditMode test assembly did not compile.** `CoreAiChatPanelBusyApiEditModeTests` threw an
  unqualified `InvalidOperationException` in a file that deliberately carries no `using System;` — it
  cannot, because that would make `Object` ambiguous against `UnityEngine.Object` elsewhere in the
  same file. One unresolved type fails the whole assembly, so *no* EditMode test could run. The
  exception is now qualified the way the file already qualifies `EnumeratorCancellation`.
- **Two `ResolveAgent` reflection tests failed on a WebGL build target.** The method under test is
  compiled out by `#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && !COREAI_NO_LLM`, but the tests carried
  only the first condition, so with WebGL active `GetMethod` returned null and they failed for a
  missing method rather than a broken one. The tests now carry the method's exact guard.

### Changed

- **`AbandonCurrentTurn_LateFailureAfterAbandon_DoesNotAppendDuplicateErrorMessage` now allows the
  console line it provokes.** An abandoned turn still reports its late failure to the log —
  swallowing it would hide real provider errors — but the test failed on that expected message
  instead of on the behaviour it pins, which is that no second error bubble reaches the transcript.
  This never showed up before because the assembly did not compile, so the test had never run.
- **`// WHY:` comments pruned across the host package (311 → 294) and the rambling ones tightened.**
  Same rule as the other packages: a WHY earns its place only when a reader who understands the
  code would still ask why. Concurrency and staleness-generation invariants, WebGL/IL2CPP
  constraints and UITK layout workarounds were kept; restatements of the next line were not.
- **`DrainRemoval_DefersOwnedHostReleaseUntilTrackedRequestCompletes` no longer stalls the run.** The
  registry's drain loop paces itself with `UniTask.Delay`, whose continuations run only when the
  editor loop ticks; as a plain `async Task` test it awaited without ever yielding a frame, so the
  loop could not observe the tracked request finishing and the test hung until the runner killed it
  minutes later. It is now a `[UnityTest]` that yields frames, with every wait bounded — a stuck
  drain becomes a named failure in seconds instead of a silent multi-minute stall.

## [6.11.1] - 2026-07-30

Documentation-only release: no runtime code changed. The docs had drifted from what the packages
actually ship, in one specific and expensive way — they still taught the classic `coreai_world_*`
build API as the way for a mod to create world objects, while the API a mod actually uses was
documented nowhere at all.

### Added

- **`CoreAI/Docs/RBX_API.md`** — the missing reference for the Roblox-style API mods build with:
  `Instance.new` and the supported classes, the datatype/service globals actually registered by
  `LuaCsRbxApiBindings`, the `Part` property set, a working mod, the four bundled sample mods (including the fact that
  the three playable ones ship `active: false` and are enabled from the
  Hub Mods tab), and the verified IL2CPP/WebGL stripping story. Linked from both doc indexes.
- **`KNOWN_ISSUES.md`** gained four entries that were real but unrecorded: the FullAccess demo's **Start Tetris** and
  the LuaMods demo's **wave_started** both throw because their Lua is still
  written against the withheld `coreai_world_*` build API; LLMUnity throws
  `ArgumentException: Unknown platform Unix` on WebGL startup; the legacy log-settings migration
  widens to `GameLogFeature.AllBuiltIn`, which excludes `CustomA` and therefore silently hides
  Lua mod errors; and Windows IL2CPP needs the MSVC C++ workload plus Windows SDK 10.0.19041+.
- **`WEBGL_BUILD_TROUBLESHOOTING.md`**: `CS0103: WebGLInput does not exist` — `WebGLModule.dll` is
  in the reference set only when the **active** build target is already WebGL, so a
  `#if UNITY_WEBGL` guard does not save you; switch the platform first. Plus the
  "scripts are compiling" race right after a platform switch, the shipped WebGL settings, and
  what `link.xml` was verified to preserve at Medium stripping.

### Fixed

- **Docs taught a withheld API.** `LUA_GAME_API.md` and `FIRST_MOD.md` presented
  `coreai_world_spawn` / `_change` / `_set_color` / `_destroy`, the batch/grid helpers and the
  transaction functions as the `WorldEdit` surface. The default composition (`CoreAiModsInstaller`) sets
  `RegisterWorldEditBuildBindings = false`, so each of those is a
  stub raising `LuaApiWithheldException`. Both docs now lead with the Rbx API and scope the
  classic surface to hosts that deliberately opt in; the read-only queries (`coreai_world_exists` / `_pos` / `_find` /
  `_list_prefabs` / `_raycast`) are unaffected and
  are called out as such. Same correction in the LiveMechanics, LiveMechanicsMods, LuaMods and
  MCP READMEs.
- **`RbxApi/Instances/README.md`** still described signals as `NOT_IMPLEMENTED` stubs awaiting a
  scheduler and the Unity binder as unwritten; both shipped long ago. It also pointed at a
  `RobloxApiInstaller` that no longer exists under that name.
- **`DOCS_INDEX.md`** omitted five docs that exist on disk (`TOOL_AUTHORING_GUIDE`,
  `RUNNING_LIVE_TESTS`, `AGENT_SESSION_INSPECTOR`, `CONTEXT_MANAGEMENT_ROADMAP`, and the new
  `RBX_API`).
- **`INSTALL.md`** claimed Lua runs under IL2CPP/WebGL "without extra stripping protection" while
  the package ships a `link.xml` doing exactly that; it now says what is preserved and warns
  that your own DI-resolved assemblies need entries in your own `link.xml`.
- **`SHIPPING_PLAYER_MACHINES.md`** now states that Windows Standalone currently ships Mono2x, and
  what enabling IL2CPP for it requires.

## [6.11.0] - 2026-07-29

### Added

- **`CoreAiChatPanel.TurnStreamingBubbles`** — the prose bubbles of the current turn, in the order
  they were opened. A turn is split into several bubbles when tool rounds run between prose
  (`SealStreamingBubbleIfAny`), but `OnResponseReceived` hands the host the whole turn
  CONCATENATED, with nothing to say which part landed in which bubble. Hosts that post-process
  bubbles (markdown rendering, syntax highlighting, per-bubble actions) had to rediscover them
  from the visual tree by CSS class and text matching — guesswork that breaks exactly when a turn
  is split. A shipping host hit that: the whole response was re-rendered into the LAST bubble, so
  the prose before the tool call appeared twice and the sealed bubble stayed unrendered (raw
  `**`). The list is cleared when a turn starts, when the chat is cleared, and when the UI is
  rebound, so a host never receives detached elements.

## [6.10.0] - 2026-07-29

### Added

- **Runtime log filtering: `GameLogFilter`.** Static, thread-safe entry point that works in a player:
  `MinimumLevel`, `EnabledFeatures`, `SetFeatureEnabled(feature, enabled)`, `IsFeatureEnabled`,
  `Snapshot()`, `ResetToAuthored()`. `CoreAILifetimeScope` copies `GameLogSettingsAsset` into it
  while building the container and registers that runtime copy as `IGameLogSettings`, so the
  scoped logger and `GameLoggerUnscopedFallback` share one live filter — and the `.asset` is
  never mutated at runtime (no play-mode edits leaking into git).
- **`IGameLogSink`.** `FilteringGameLogger` now writes through the interface instead of the concrete
  `UnityGameLogSink`, so filtering is testable with a fake sink (and a sink can be swapped).

### Fixed

- **`GameLoggerUnscopedFallback` was unfilterable.** It hardcoded `DefaultGameLogSettings`, so the
  ~15 runtime files that log without a resolved scope ignored the project's log settings
  entirely. It now uses the same live `GameLogFilter` settings as the container.
- **A missing Game Log Settings asset was silent.** `CoreAILifetimeScope` now warns exactly once
  while building the container, instead of quietly dropping everything below `Warning`.
- **`DefaultGameLogSettings` ignored categories and muted `Info`.** The unconfigured default is now
  "every category, level `Info` and above" (`GameLogDefaults`).
- **`OnValidate` overwrote a deliberate category selection.** The legacy-preset migration on
  `GameLogSettingsAsset` is now keyed on a serialized version field, so "everything except Llm
  and Metrics" finally sticks instead of being widened on every reload.
- **Wrong tooltip** on `GameLogSettingsAsset.enabledFeatures` (it described the level field).

- **Mods silently produced no visible objects in Standalone/Android/WebGL builds.** IL2CPP managed
  stripping removed the entire Roblox API binding layer (`CoreAI.RbxApi.{Instances,Datatypes,
      Binding,Unity}`) and VContainer internals (`BuilderCallbackDisposable`), so the mods DI
  container never built and `Instance.new`/`workspace` mutations were no-ops. Added all five
  assemblies to `link.xml`.
- **Headless-mode warnings added.** `CoreAiModsInstaller`, `LuaCsRbxApiBindings`, and
  `InstanceGameObjectBinder` now log clear warnings when the Roblox world host is missing or
  the binder falls back to in-memory defaults, instead of silently degrading.

- **Entering Play Mode wiped the LLMUnity Model Manager registry.** `LLMManager.LoadFromDisk()` is not
  a read-only probe: it replaces the static `modelEntries` with the build snapshot in
  `StreamingAssets/LLMManager.json` (empty until you build) and resets `downloadOnStart`/`DebugMode`.
  CoreAI called it unconditionally from `LlmUnityModelBootstrap`, `CoreAI/Setup/Create LLMUnity
      Objects` and the settings inspector's **Rescan** button, so every registered model vanished for the
  session and the next Model Manager write persisted the empty list. All call sites now go through
  `LlmUnityModelBootstrap.EnsureModelEntriesLoaded()` / `RefreshModelEntries()`, which read the disk
  snapshot only when the registry is genuinely empty and restore the editor preferences afterwards.
- **A failed WebGL build could lose the native LLM binaries for good.** The StreamingAssets guard parks
  `LlamaLib*` / `LLMUnity*` in `Library/CoreAI/WebGlBuildBackup` but kept the restore manifest only in
  `SessionState`, which dies with the editor — and it wrote that manifest after the whole move loop, so
  an `IOException` halfway through orphaned everything already moved. The manifest now lives in the
  backup folder itself and is rewritten after **every** move (`SessionState` is just a cache), restore
  also runs on `EditorApplication.quitting`, a failed move restores what it already moved, and a
  non-`Succeeded` build result is logged.
- **WebGL: an endpoint could hang in `WaitingForHttp` forever.** `LlmClientRegistry`'s owned-host drain
  used `Task.Delay`, which needs `System.Threading.Timer` and never resumes under Emscripten, and it
  claimed the release delegate only *after* the loop — so deactivating with nothing to release still
  polled. It now returns early when there is nothing to release and paces with `UniTask.Delay`.
- **WebGL: `scene_tool` and `camera_tool` hung on the way out of a tool call.** Seven
  `UniTask.SwitchToThreadPool()` calls in `finally` blocks (`SceneLlmTool`,
  `Features/Vision/CameraLlmTool`) were missing the `#if !UNITY_WEBGL || UNITY_EDITOR` guard the other
  call sites already had; WebGL has no thread pool, so the await never resumed.
- **WebGL: restoring a long answer could crash the app.** The render cap moved from `AddMessage` to
  `AppendMessageBubble`, the single bubble-render entry point — the streaming path recorded the full
  response straight into the per-role transcript cache and persisted history was rehydrated directly,
  so both bypassed the GPU-buffer backstop. The cache and history still keep the untruncated text.
- **Typing indicator leaked a scheduler job per streamed chunk.** `ShowTypingIndicator()` overwrote
  `_typingAnimation` without pausing the previous `Every(400)` item, leaving hundreds of live jobs per
  turn all rewriting the label (which made the tool-progress hint flicker). It now stops the previous
  animation first.
- **Race on the chat panel's cancellation source.** `CoreAi.OnToolExecuted` arrives on a threadpool
  thread and the handler called `GetOrCreateCancellationTokenSource()` — a mutator (`Cancel` +
  `Dispose` + replace) — before hopping to the main thread, racing the Stop button into an
  `ObjectDisposedException` or a lost cancellation. It now switches to the main thread first.
- **An embedded chat panel went dead after disable → enable.** `OnDisable` cleared every UI reference but
  left `_embeddedTreeBuilt` set, so `BuildEmbeddedChatTree()` returned early and `InitializeUiRoot()`
  never ran again: the chat rendered but answered nothing. The flag is now reset and the already
  inserted chat tree is re-bound instead of cloned a second time.

## [6.9.0] - 2026-07-29

### Changed

- **`CoreAiChatPanel` stopped pasting exception text into the transcript.** A failed turn used to
  render `Options.ErrorMessagePrefix + ex.Message`, so a player read
  `❌ HTTP error 403: {"error":{"message":"..."}}` — transport noise plus a JSON blob — while the
  log got the same short string and never saw the provider body. The bubble now shows
  `LlmErrorPresentation.ToUserMessage(ex)` (backend-authored sentence, else a phrase for the typed
  `LlmErrorCode`), and the log line carries `LlmErrorPresentation.ToDiagnosticText(ex)` **plus**
  the full exception: code, HTTP status, retry hint, raw provider body and stack trace.
- **Errors reported inside a stream chunk** (`LlmStreamChunk.Error`) are logged too, and the bubble
  drops the `HTTP error 500:` prefix instead of showing it to the player.

### Added

- **`ResolveErrorMessage(Exception)` and `ResolveStreamErrorMessage(string)`** — `protected virtual`
  hooks next to `ResolveTimeoutMessage`, so a game can localize error text or react to a specific
  `LlmErrorCode` without replacing the panel. Overriding them cannot hide diagnostics: the log
  line is written before the bubble is built.

## [6.0.0] - 2026-07-22

### Changed

- Runtime logging now routes through the CoreAI logger (`CoreAI.Logging.Log`) instead of raw
  `UnityEngine.Debug`: the mods world-query and bundled-mod-source warnings, the CoreAIMcp server
  bootstrap logs, and the CoreAIHub window's page-lifecycle diagnostics were all migrated (level and
  message preserved). Lua mods keep their own separate logger (`ILuaLogService` ring buffers +
  `get_mod_logs`), distinct from the core log.

- Output-token policy: `CoreAISettingsAsset` / `OpenAiHttpLlmSettings` `maxTokens` defaults (and the
  bundled `CoreAISettings*.asset` resources), the backend connectivity probe, and every live
  PlayMode verification test now use 128000 instead of 2048/256 — effectively uncapped output.
  Tight budgets silently truncate reasoning models (thinking counts toward `max_tokens`).
  `CLOUD_COST_BUDGETING.md` / `COREAI_SETTINGS.md` updated to teach the new rule: control cost with
  cheaper models and shorter prompts, not output caps.

### Added

- Live end-to-end LLM verification gates (`[Explicit]`, self-skip without a backend, proven on a local
  4B): the Builder, Creator, and Programmer roles each build a small castle through the production
  pipeline — Builder/Creator via the `world_command` tool, Programmer via Lua `coreai_world_spawn`; the
  Programmer also builds the built-in Tetris example mod and repairs a deliberately broken mod (`list`/`diagnostics`/
  `get_source`/`reload`). These lock in that a small local model can create and
  fix games end-to-end.

- `Docs/SUBSCRIPTION_BRIDGE.md` — "bring your own subscription": power the in-game AI from a Claude
  Code / Codex CLI subscription via a local OpenAI-compatible bridge (`agent.sh openai-server`,
  Base URL `http://127.0.0.1:8801/v1`). Documents the honest limitations (multi-second first token,
  one conversation at a time, prompt-emulated tool calls) and distinguishes it from the CoreAIMcp
  server (external control channel, not the game's brain). Linked from `DOCS_INDEX.md`.

- `CoreAiChatConfig.ChatRequiresVisibleCursor` (default on) and
  `CoreAiChatPanel.SetRuntimeChatRequiresVisibleCursor(bool?)`
  / `EffectiveChatRequiresVisibleCursor` — the chat's open hotkey and Escape now only react while the
  mouse cursor is visible and unlocked (`Cursor.visible` + `Cursor.lockState != Locked`); the panel
  releases chat keyboard focus the moment the cursor gets locked/hidden mid-turn so a first-person
  controller never has WASD/E swallowed by a stray focused chat input. Does not auto-refocus when the
  cursor comes back — the player has to reopen chat explicitly. Pure `CoreAiChatPanel.IsChatInputAllowed`
  helper covers the truth table in EditMode tests.
- `CoreAiHubWindow` now handles Escape and an optional `toggleHotkey` for the Hub itself: Escape first
  gives the active page a chance to consume it via the new `CoreAI.Hub.IHubEscapeHandler` interface, then
  collapses the Hub to the toggle button (same visual state as the collapse button) unless
  `escapeCollapses` is off. Both are gated behind `requireVisibleCursor` (on by default), mirroring the
  chat panel's cursor gating.
- `MixedBackendParallelAgentsPlayModeTests` — drives two agents concurrently against two different live
  backends in one play session (native LLMUnity GGUF + OpenAI-compatible HTTP / LM Studio), asserting both
  turns complete with non-empty answers and that the native host and HTTP transport run in parallel without
  interfering. Skips gracefully when either backend is unavailable. Verified green against Qwen3.5-4B (LLMUnity) +
  qwen3.5-4b-mtp (LM Studio).
- Runtime endpoint management for multiple simultaneously active OpenAI-compatible APIs and LLMUnity,
  including per-agent routing, endpoint lifecycle state, hot switching, persistence with secret redaction,
  and deterministic EditMode/PlayMode coverage. External APIs prefer `/models`, with a handler-level
  `/chat/completions` fallback when the optional models route returns `404`/`405`. LLMUnity
  instead waits for native readiness without sending a warmup prompt and probes its `/v1/chat/completions`
  route; an active replacement is
  staged while the previous ready generation remains routable, then swapped atomically only after readiness
  succeeds.
- Hub endpoint editor and built-in/custom agent-to-API assignment UI. Chat exposes the same per-agent
  selector behind a compact `API` control, keeps it collapsed by default, and offers Automatic routing
  without forcing a per-request profile.
- Versioned runtime persistence restores endpoint descriptors, profiles, role assignments, `Active`, and
  `KeepWarm` state after restart. Session keys remain write-only; null preserves the current key, explicit
  clear removes it, and `SecretReference` resolves through `ILlmEndpointSecretProvider` (environment-variable
  name by default).
- Standalone Qwen3.5-0.8B Genie and Spellcraft scenes with readiness-locked controls and strict
  `ToolsOnly`/`RequireAny` exact-one native-tool validation, plus EditMode and no-model PlayMode regressions.
- Structured LLMUnity diagnostics now time native llama.cpp model loading separately from HTTP readiness.
  Start, success, timeout, cancellation, and failure logs identify the endpoint, model filename, LLMAgent,
  port, and completed-phase duration in milliseconds without recording credentials or full model paths.

### Fixed (Hub / embedded chat Escape and keyboard focus)

- The Hub window could not be dismissed with Escape, and the chat embedded in a Hub tab (`HubChatPage` →
  `CoreAiChatPanel.CreateEmbedded`) handled Escape itself and collapsed *inside* the
  tab — so pressing Esc made the chat disappear while the Hub stayed open. `HubChatPage` now disables the
  embedded panel's own Escape shortcut (`SetRuntimeEscapeChatShortcutsEnabled(false)`) and implements
  `IHubEscapeHandler`, so Escape belongs to the Hub: by **default** it always collapses the Hub
  immediately and any in-progress generation keeps running in the background (the answer still lands
  normally once the Hub reopens). Opt in per page with `HubChatPage.StopGenerationOnEscape = true` (or
  `HubBuiltInPages.RegisterAll(..., chatStopGenerationOnEscape: true)`) to make the first Escape stop an
  in-flight turn instead, consuming that key-press so a second Escape is needed to collapse the Hub. The
  page also re-expands the embedded panel on activation so it can never be left collapsed inside its own
  tab.
- Neither the chat panel nor the Hub was aware of cursor lock: in first-person games (locked/hidden
  cursor) the chat still reacted to its open hotkey and Escape, and its input field could steal WASD from
  gameplay. Both now gate keyboard handling behind cursor visibility by default (see
  `ChatRequiresVisibleCursor` / `CoreAiHubWindow.requireVisibleCursor` above).

### Fixed (PlayMode suite stability)

- `FileAgentMemoryStore.Clear` removes the role key again when the file holds no persisted chat
  history/transcripts (regression of the a883db00 contract introduced by the audit-wave rewrite); files
  that do share persisted conversation keep it and only wipe the memory fields, and a corrupt file is
  still replaced with an explicit cleared marker. EditMode regressions cover the memory-only and
  cleared-history cases; the live PlayMode clear test now asserts the versioned-clear contract (row may
  survive with empty memory + a rollback version) instead of the pre-versioning key-removal contract.
- Scene-loading PlayMode tests (demo smoke, FullAccess scene, chat panel stop, WebGL chat demo) now
  return the run to an empty scene via a shared `PlayModeSceneSandbox` teardown. A demo scene left
  loaded kept its `CoreAILifetimeScope` alive for every later test, so `CoreAiBackend.Status` could read
  backend state from an arbitrary leftover scope (flaky `OfflineScope_SwitchedToLiveHttp` failures). The
  demo smoke additionally asserts no `CoreAI_LuaModTicker` survives scope disposal, and a new
  `FileLuaModStore` EditMode regression proves late post-dispose store calls are silent no-ops.

- Leaked immortal mod ticker: `CoreAiModsInstaller` created a `DontDestroyOnLoad` `CoreAI_LuaModTicker`
  per container build and never destroyed it, so every scene/test left behind a live runtime that kept
  driving the user's persisted Lua mods (e.g. a saved tetris mod) into unrelated scenes — cross-test
  log contamination, world-command spam, unbounded growth and an eventual editor OOM crash during full
  PlayMode runs. The ticker is now destroyed via a container dispose callback.
- `FileLuaModStore` is disposal-safe: a mod handler ticking once more during scene teardown used to hit
  `store_set: The semaphore has been disposed` (failed ~16 unrelated PlayMode tests); late calls now
  degrade to no-ops after Dispose.
- `FullAccessDemo` no longer ships the LLMUnity sample `MobileDemo` object and a scene-placed in-process
  `LLM`/`LLMAgent` ("CoreAI_LLM"): the sample downloaded a GGUF and warmed the model on scene start (LLMUnityException
  spam in tests, native llama.cpp boot behind CoreAI's back during scene cycling).
  CoreAI's own auto-created runtime host drives the local model instead.
- `QwenDemoSafetyPlayModeTests` reflected type name updated to the `CoreAI.Demos.QwenDemo` namespace (same rename the
  EditMode suite already got).

### Fixed (editor crash)

- Editor crash in the published-demo smoke (`AllPublishedDemoScenes_...`): the demo scenes share
  `Resources/CoreAISettings`, so with the LLMUnity backend + autostart selected every Single-mode scene
  load booted a native llama.cpp service that the next load tore down mid-construction (`LLMService::LLMService` on a
  worker thread). Two fixes: the registry no longer auto-activates
  persisted Active/KeepWarm endpoints on restore when execution mode is Offline (configuration is still
  restored for display/explicit activation; EditMode regression), and the smoke itself now forces the
  shared settings asset to Offline for the run and restores its exact serialized state afterwards, so the
  FastNoLlm suite no longer depends on the developer's last-selected backend.

### Changed

- Max output tokens and context window are now explicit overrides on `CoreAISettingsAsset` (mirroring the
  temperature toggle) and are OFF by default: without the override no `max_tokens` is sent (the provider
  decides) and no client-side context window is assumed (`CoreAISettings.UnlimitedContextWindowTokens`;
  routed endpoints with explicit window knowledge still win, and context-overflow retries keep recovering
  from provider errors). `ConfigureHttpApi(maxTokens: 0)` and portable options roundtrip the disabled
  state; the inspector greys out both value fields until the override is enabled, and Hub pages render the
  unlimited window as "unlimited" instead of the raw sentinel.
- `CoreAISettingsAsset` inspector rewritten in UI Toolkit with layout and styling as separate assets
  (`CoreAISettingsAssetEditor.uxml` / `.uss`; the editor class only loads the tree and wires behavior).
  Advanced sections are switchable color-accented tabs (HTTP / Fallback / WebGL / LLMUnity / Memory /
  General / Offline / Debug) with the active tab persisted; Essentials, the connection test, and the
  header are color-coded cards. Connection fields no longer repeat between Essentials and the advanced
  sections (Base URL / API Key / Model and the GGUF picker appear once, in Essentials); the unlabeled
  button next to Browse is now an explicit "Rescan" with a tooltip (it re-scans GGUF models known to the
  LLMUnity Model Manager); the connection test, model presets, and all conditional warnings are preserved.
- Endpoint activation and legacy LLMUnity autostart now share the injected
  `UnityWebRequestOpenAiReadinessProbe`; the native `LLMAgent`/llama.cpp lifecycle remains Unity-owned while
  generic readiness semantics come from the portable CoreAI contract.
- Lua/world-command settings moved to an optional child composition module with legacy scene migration;
  demos and editor creation paths now author the child module explicitly.
- Parallel LLMUnity endpoints now require distinct named `LLMAgent` hosts and unique ports. Mutating an
  already-running shared host is rejected so the published generation and its in-flight requests are not
  interrupted.
- Runtime LLMUnity activation now resolves exact named inactive agents, applies the full native fingerprint
  before activation, and uses cancellable `LLM.WaitUntilReady()`. CoreAI-owned host leases are reference
  counted and released after tracked requests drain; the last release waits out native startup, unloads the
  model with `LLM.Destroy()`, and restores the host inactive. Externally active hosts are never destroyed.

### Fixed

- Qwen Spellcraft now requires its single `cast_spell` tool by name and gives the 0.8B model explicit
  bilingual element aliases and examples, preventing Russian prompts meaning "mega lightning" from being
  classified as frost or returned as plain text.
- Chat request and streaming timeouts now use real time, so pausing the game with `Time.timeScale = 0`
  cannot leave an LLM request waiting forever.
- Removed hard-coded readiness requests from the endpoint factory and the unreachable direct-`HttpClient`
  registry fallback, preventing normal startup and hot switching from applying different route policies.
- Readiness rejects unsafe base URIs and redirects instead of accepting an unrelated handler or forwarding
  endpoint credentials across origins.
- Per-caller activation cancellation is event-driven and no longer polls with `Task.Yield()`, preventing an
  EditMode synchronization-context deadlock while leaving the shared endpoint activation running.
- FullAccess PlayMode coverage now reads Full Lua policy from `CoreAiLuaWorldModule` instead of removed
  root-scope fields.
- Re-saving a Ready LLMUnity endpoint with `Active = false` now releases the evicted runtime's owned
  llama.cpp host instead of leaking a loaded model that nothing routes to.
- Registry construction restores persisted state under the registry lock, and key-auth endpoints whose
  `SecretReference` does not resolve wait for a session key (with an explicit error message) instead of
  activating with an empty credential and failing opaquely.
- The activation epilogue (persistence write + `Changed` event) never runs inline under a caller-held
  registry lock, so subscribers can safely call back into the registry.
- Role assignment patterns like `npc.*` now actually match by prefix; an exact role assignment always wins
  over a wildcard, and the longest wildcard prefix wins over `*`.
- Endpoint behavior fields (`MaxTokens`, `ReasoningMode`, `ThinkingBudgetTokens`, `ExtraBodyJson`) survive
  persistence cloning and are part of the descriptor fingerprint, so editing them recreates the client
  instead of being silently coalesced with a stale in-flight activation.
- `RoutingLlmClient` resolves the client, effective profile id, context window, and execution mode as one
  atomic route snapshot, eliminating torn reads during a concurrent endpoint switch.
- `RemoveEndpointAsync(..., CancelInFlight)` throws `NotSupportedException` without mutating the registry,
  instead of pretending the tracked in-flight calls were cancelled.
- Owned-host release waits for tracked requests to drain with a bounded delay poll and shared-activation
  awaiting uses `Task.WhenAny` instead of busy-wait spinning.
- `COREAI_NO_LLM` builds compile again: the pipeline installer strips the readiness probe, the timeout and
  retrying-streaming decorators, and the LLMUnity client resolution when the LLM module is compiled out.
- Hub settings page: endpoint validation delegates to the portable `LlmEndpointDescriptor.Validate()`
  instead of silently clamping out-of-range values; saving reports a tri-state outcome (saved and ready /
  saved but activation failed / not saved); the routing `CancellationTokenSource` replacement no longer
  races cancel-then-dispose; controller `Changed` and backend-changed notifications marshal to the UI
  thread; and the backend status line explains when a runtime routing profile overrides backend settings
  instead of claiming "Applied live".
- `CoreAiRoutingUi.Controller` static state is cleared on domain reload (`ResetForSubsystemRegistration`),
  so a stale controller from a previous play session can no longer be observed.
- Qwen demo scenes wire `CancellationToken` through their request paths, guard missing scene references,
  and use English UI strings under the `CoreAI.Demos.QwenDemo` namespace.
- Ready-endpoint health is no longer sticky: when a routed request fails with `AuthExpired` or
  `BackendUnavailable` mid-conversation, the endpoint snapshot reports a `Degraded: …` error and `Changed`
  fires for the UI; the endpoint stays routable and the next successful request clears the note.
- Post-audit hardening of the health/diagnostics path (codex + Fable 5 adversarial review of the wave):
  health reports are generation-stamped, so a late completion from a replaced endpoint generation can
  neither degrade nor clear its successor's health (activating endpoints report their real generation
  too); streaming failures now publish completion/health — `LlmClientException` keeps its error code on
  both paths instead of collapsing to `ProviderError`, and a stream abandoned by its consumer publishes a
  terminal `LlmRequestCompleted` from the iterator's `finally` instead of leaking a started-only request.
- Owned llama.cpp host drain is bounded (120 s): a never-ending SSE stream can no longer hold the host (VRAM/GameObject)
  forever or hang a later re-activation; the forced release is logged.
- `AddOrUpdateEndpointAsync`/`SetEndpointActiveAsync` build their immediate result snapshot under the
  registry lock, so callers can no longer observe a torn `Active`/`State` pair.

### Tests

- Flagship regression `LlmEndpointSwitchFlagshipEditModeTests`: a real registry + routing client +
  orchestrator conversation switches endpoints mid-dialogue and proves history survives while profile id,
  context window, and tool strategy follow the new endpoint.
- `LlmRoutingRegressionEditModeTests` — fourteen regressions covering the fallback sentinel echo, wildcard
  role patterns, the inactive re-save host leak, `CancelInFlight` semantics, restore with an unresolvable
  secret, behavior-field round-trips, activation coalescing on edits, routed tool strategy and context
  window, `KeepWarm`-only activation, `Changed` event delivery, mid-conversation health degradation with
  recovery, and stale-generation health-report rejection.
- `HubRoutingUiRegressionEditModeTests` — slug/unique-id helpers, descriptor-based Hub validation, and the
  tri-state save outcome.
- Test-suite hygiene: replaced every `Assert.ThrowsAsync`/`CatchAsync` with try/await/catch (interactive
  Test Runner freeze), added bounded waits to PlayMode polling loops, and TearDown cleanup for leaked
  ScriptableObjects.
- `QwenDemoScenesEditModeTests` reflection type names updated to the renamed `CoreAI.Demos.QwenDemo`
  namespace (all 17 tests failed fast on `Type.GetType(..., throwOnError: true)` after the demo rename).

## 5.8.10 - Live model-behavior verification; fix a false-failing memory-clear test (2026-07-13)

### Fixed

- **`AllToolCalls_MemoryTool_WriteAppendClear` now accepts the documented clear semantics.** The PlayMode
  test accepts either a missing store entry or an existing entry with empty content after
  `memory(action=clear)`, instead of falsely requiring record deletion and reporting that the model had not
  called the tool.

## 5.8.9 - Demo/benchmark review wave: per-scene gameplay-binding seam + honest fixes (2026-07-13)

### Fixed

- **Skills demo no longer throws when the LLM module is uninitialized.** It now guards a missing
  `CoreAIAgent.Policy` and disables gracefully.
- **LiveMechanicsModsChat preserves Full-tier access for panel-activated mods.** The panel activation path
  now grants the same Full-aware capabilities as scene-start autoloading.

## 5.8.8 - Coroutine sandbox hardening release alignment (2026-07-13)

### Changed

- Version aligned with the lockstep 5.8.8 release. Functional changes were confined to the portable core
  and Mods packages; see [`CoreAI/CHANGELOG.md`](../CoreAI/CHANGELOG.md).

## 5.8.7 - Coroutine sandbox validation release alignment (2026-07-13)

### Changed

- Version aligned with the lockstep 5.8.7 release. Functional changes were confined to the portable core
  and Mods packages; see [`CoreAI/CHANGELOG.md`](../CoreAI/CHANGELOG.md).

## 5.8.6 - Coroutine guard release alignment (2026-07-13)

### Changed

- Version aligned with the lockstep 5.8.6 release. Functional changes were confined to the portable core
  and Mods packages; see [`CoreAI/CHANGELOG.md`](../CoreAI/CHANGELOG.md).

## 5.8.5 - Coroutine guard completion release alignment (2026-07-13)

### Changed

- Version aligned with the lockstep 5.8.5 release. Functional changes were confined to the portable core
  and Mods packages; see [`CoreAI/CHANGELOG.md`](../CoreAI/CHANGELOG.md).

## 5.8.4 - Raw Lua coroutine guard release alignment (2026-07-13)

### Changed

- Version aligned with the lockstep 5.8.4 release. Functional changes were confined to the portable core
  and Mods packages; see [`CoreAI/CHANGELOG.md`](../CoreAI/CHANGELOG.md).

## 5.8.3 - Allocation debounce and HTTP-error diagnostics refinements (2026-07-13)

### Tests

- Updated Unity EditMode coverage to verify that only credential-bearing `401` responses are redacted while
  diagnostic `403` provider messages remain available and truncated.

## 5.8.2 - Residual security-gap fixes and regression coverage (2026-07-13)

### Tests

- Added Unity EditMode regressions proving that JSON `401` provider messages cannot leak credentials through
  exception text and that oversized parsed provider messages are truncated.

## 5.8.1 - Adversarial re-audit of 5.8.0: fix regressions/incomplete-fixes the wave introduced (2026-07-13)

### Fixed

- **`CoreAiEvents` subscribers are cleared only at play-mode entry, not on a manual `Invalidate()`.** The
  5.8.0 wave cleared the bus inside `CoreAi.Invalidate()`, but that is the documented post-scene-load call ("safe to
  repeat"), so a game with persistent/cross-scene (bootstrap/DontDestroyOnLoad) event
  subscriptions silently lost them after a scene change. `ClearAll()` moved to the SubsystemRegistration
  hook alongside the entry-point guard reset, so only a play-session start clears subscribers.
- **PlayMode chat-service integration test asserts the tool ACTUALLY ran** (a provider-invocation flag /
  the concrete tool result), replacing a tautological envelope-count check that passed on any model reply.

## 5.8.0 - Hardening wave: deep audit (runtime / architecture / tests / security), all findings fixed (2026-07-13)

### Fixed

- **PlayMode LLM-verification tests no longer pass green against the Offline stub.**
  `PlayModeProductionLikeLlmFactory.TryCreate` (Auto/FromSettings) no longer silently falls back to the
  Offline stub — it returns `false` with a clear `ignoreReason` unless the caller passes
  `allowOfflineFallback: true`, so unconfigured runs `Assert.Ignore` instead of verifying nothing.
- **Built-in-role LLM sweep fails on zero-output roles.** `AiOrchestratorBuiltInRolesPlayModeHarness`
  now asserts every role published a command envelope (was: swallowed as a warning), so a role that
  produces nothing fails the sweep.
- **`ChatService` integration: 'Tools Only' / 'Hybrid' now actually assert the tool was called.** The
  computed `calledTool` is asserted, hybrid mode asserts a tool command was produced, and the test
  `Assert.Ignore`s when the resolved backend is Offline.
- **Marshaler PlayMode test can't hang the run.** The un-timed `WaitUntil` was replaced with the timed
  `PlayModeTestAwait.WaitTask`, so a marshaling deadlock fails fast with a diagnostic instead of hanging.
- **World state: auto-save `CancellationTokenSource` no longer leaks.** `StartAutoSave` and `Dispose`
  now dispose the previous source after cancelling it (was cancel-only), and the auto-save loop
  tolerates a disposed source (`ObjectDisposedException`), so a re-start/dispose can't surface it.
- **CoreAI facade lifecycle resets on Enter-Play-Mode-without-Domain-Reload.** `CoreAi.Invalidate()` now
  also clears the portable `CoreAiEvents` bus, and the SubsystemRegistration hook resets
  `CoreAIGameEntryPoint`'s `_isInitialized` guard/standby list, so the entry-point guard and the facade it
  initializes are always cleared together at play-mode entry.
- **`CoreAi.IsReady` is now thread-safe** — it acquires `SyncRoot` before resolving, matching the other
  resolver entry points, so it can no longer race and corrupt cached service state.
- **`CoreAILifetimeScope` fails fast on a missing settings asset** — `Configure()` throws an explicit
  "CoreAISettings asset missing — add Resources/CoreAISettings or assign one on the scope" instead of
  degrading to a generic VContainer resolve error.
- **Example (RogueliteArena): replaced the `ArenaProgressionRuntimeHub` static-mutable global with an
  injected `IArenaKillXpService`** (session-scoped, threaded through director/enemy/Lua bindings), so the
  Neo↔CoreAI sample models dependency injection instead of a service-locator anti-pattern.
- **Example (RogueliteArena): `ArenaMetaSaveGateway` persists JSON** (`JsonUtility`) instead of a
  `|`/`,`-packed string, so upgrade ids containing those delimiters round-trip safely; legacy packed saves
  still load.

## 5.7.0 - Hardening release: five adversarial audit waves (2026-07-12)

### Fixed (2026-07-12 audit wave 5 — adversarial review of wave 4, host)

- **Portable Null defaults no longer shadow host-registered stores in DI.** `RegisterCorePortable`'s
  `Exists` guards passed the default `includeInterfaceTypes: false`, so they never matched a store the
  host registered via `.As<IInterface>()` — the Null default was registered unconditionally and won the
  single resolve. `IGameConfigStore` (the wave-4 guard was a silent no-op), `ILuaScriptVersionStore`,
  and `IDataOverlayVersionStore` are now guarded with `includeInterfaceTypes: true`, so a host's real
  config/version stores are honored (verified by the full EditMode suite, 1532 tests green).
- **World state: pending-parent ownership is claimed only on a successful load** — a failed/parse-error
  `TryLoad` (or one on a disposed manager) no longer steals the static owner slot from the live
  manager, so explicit detaches keep routing to the right pending map.
- **Benchmark G8 migration compares effective values, not saved keys** — a legacy config where the
  missing group keys default to "on" is correctly treated as a full run (G8 included); an effective
  subset still excludes it; explicit `PrefG8` always wins.
- **Benchmark stop polish:** a stop-dropped repetition no longer counts as completed in the progress
  UI, and a user stop during the sole repetition saves its partial report instead of failing the
  suite.

### Fixed (2026-07-12 audit wave 4 — adversarial review of wave 3, host)

- **World state: explicit `parent: none` (or reparent) sticks.** A world command that detaches or
  reparents a child now clears the remembered unresolved-parent link, so the old parent is not
  resurrected when its prefab returns; a transient non-persisted carrier no longer erases the
  retained link; a failed load clears the stale pending map; the manager releases its static
  pending-owner slot on dispose.
- **Benchmark: Stop at a retry boundary no longer scores the aborted attempt as a model FAIL** (the
  unretried hard failure is dropped, matching "a crash never counts as a model failure").
- **Benchmark: G8 pref migration follows effective legacy behavior** — with no saved `PrefG8`, G8 is
  included only when all seven groups are effectively on under the consumers' own defaults (G1–G5 on,
  G6/G7 off): exactly the configs whose pre-toggle runs emitted an empty CSV and therefore already ran
  G8. Fresh configs and effective subsets stay G8-free; explicit `PrefG8` always wins.
- **Hub window: assigning a registry while disabled no longer leaks a subscription on destroy**
  (setter subscribes only when enabled; defensive `OnDestroy` unsubscribe), and a page whose
  `OnDeactivated` throws still gets `OnDestroyed` (no orphaned `StateReset` handlers).
- **Router refcount can no longer underflow** after a `SubsystemRegistration` reset (zero-clamped
  decrement), so the last-router cleanup keeps firing in edit-mode/test constructions.

### Fixed (2026-07-12 audit wave 3 — adversarial review of wave 2, host)

- **`AiGameCommandRouter` statics reset on `SubsystemRegistration`** — with Enter-Play-Mode domain
  reload disabled, a router constructed but never disposed (failed scope build, direct test
  construction) could leave the active-router count pinned above zero forever, permanently disabling
  stale-subscriber cleanup.
- **Header-timeout classification fix applies to the host MEAI path too** (see core changelog: typed
  `Timeout` instead of `Cancelled`, fallback-eligible; non-streaming `PromptTokens` reports the last
  roundtrip via `SmartToolCallingChatClient.LastRoundtripUsage`).
- **`FileAgentMemoryStore`**: `Clear` wipes versions + system-prompt snapshot and rewrites corrupt
  files with a warning; write-side trim raised to a 500/2000 backstop (see core changelog).

### Fixed (2026-07-12 audit wave 2 — host)

- **LLM request auditing actually works.** The audit interceptor used to resolve before
  `GlobalMessagePipe.SetProvider` ran (build-callback order), silently subscribing to nothing — forever.
  Initialization is now ordered, and a still-uninitialized pipe logs a loud warning instead of nothing.
- **Lua/overlay revision stores write atomically** (tmp + `Replace`, like world state) and sync WebGL
  persistence — a crash mid-write no longer erases a script's entire original/current/history record.
- **`AuditLogWriter` lifetime is scope-owned**: scene reloads no longer leak background flush loops
  writing the same file concurrently; the tail is flushed on scope teardown.
- **`NullGameConfigStore` no longer shadows the real host store** (portable defaults register it only
  when no host store exists; pinned by a container test).
- **`AiGameCommandRouter` is additive-scene safe**: disposing one scope's router no longer wipes the
  static `CommandReceived` subscribers of a coexisting scope (active-router refcount; only the last
  router clears stale subscribers).
- **WebGL SSE: a cancelled parked read no longer wedges the stream** — the pending-read slot is cleared
  on cancellation (was: every later read failed with "previous read has not completed").
- **Buffered native-tool echo strips embedded tool JSON before display** (llama.cpp-style echo of the
  tool call no longer reaches the user as raw JSON).
- **World state: a child of an unresolved-prefab parent keeps its parent link across autosaves.**
  Previously the child sat at scene root while the parent's prefab was missing, and the next autosave
  wrote `parent=""` — orphaning it forever once the prefab returned. The intended parent id is now
  remembered and persisted until the parent resolves (live reparenting still wins).
- **Benchmark Stop takes effect at retry boundaries** — with a dead provider and 3 retries, a pressed
  Stop no longer waits out every timeout attempt; partial-report semantics unchanged.
- **G8 is a real group in benchmark subsets.** The window gets a G8 toggle (default on), the launcher
  treats all-8-checked as "all groups", and any excluded group is logged instead of silently changing
  the suite-score denominator.
- **Hub window survives disable/enable** — `OnEnable` re-subscribes to the page registry (after
  hide/show, new tabs never appeared), and `WorldStateHubPage` unsubscribes `StateReset` on teardown (every rebuild used
  to leak a handler pinning dead UI trees).

### Fixed (2026-07-11 audit wave)

- **WebGL persistence: IndexedDB flush failures are no longer silent.** `CoreAiWebGlPersistence` and
  `WorldStateManager` log a warning when `CoreAi_PersistFsSync` throws, and the "Saved N objects" log is
  honest about a failed flush (the save may not survive a reload).
- **WebGL SSE transport hygiene** (`FetchSseOpenAiTransport`): all previously-empty catches log with the
  call id (including a failed browser-fetch abort), a second concurrent `ReadAsync` fails loudly instead of
  silently overwriting the pending slot, and terminal callbacks/open-failures always remove the stream's
  entry from the static state table (no more permanent leaks from abandoned streams).
- **`AiGameCommandRouter.Dispose()` clears the static `CommandReceived` event**, so commands after a scene
  reload no longer reach dead subscribers from previous scenes (duplicate world mutations).
- **`world_command destroy` reports failure for missing targets** (was: unconditional success, so the model
  could never self-correct a typo'd object name).
- **`MeaiLlmClient` text tool-call extraction now delegates to the portable `LlmToolCallTextExtractor`**, so the
  Unity path gets the same hardening as core: exact call shape required, backtick/quote-cited examples and fenced
  code blocks never execute, balanced-parenthesis scanning, and the full fallback syntax set (XML, function-call,
  pseudo `Action=`); nested argument objects are still normalized for MEAI.

### Added

- **Benchmark window: Stop button.** "Stop (save partial)" appears next to "Run benchmark" while a run is
  active (same cooperative stop as the `CoreAI/Benchmarks/Stop Running Benchmark` menu item: finishes the
  current scenario, saves a partial report); shows "Stopping…" once requested.

## [5.6.2] - 2026-07-12

### Fixed

- **The `AuditLogWriter` DI constructor is marked `[Inject]`.** VContainer.SourceGenerator selected the
  constructor with the most parameters — `internal AuditLogWriter(string folder)` (the test seam) — and the
  container failed during host startup with `VContainerException: No such registration of type: System.String`
  (breaking the entire `LifetimeScope.Build()` in projects that call `RegisterAuditLog()`).

> Note: this hotfix version was outside lockstep (only `com.neoxider.coreaiunity`); the fix was included in 5.7.0.
> The section was lost during merge `2fc8cb94` and restored retroactively.

## 5.6.1 - Build-time policy registration + code-style pass (2026-07-11)

- **`AgentBuilder.Build()` auto-registers with the global policy** when one exists (immediate routability);
  `BuildDetached()` stays inert. Solution-wide Rider reformat under the shared `.editorconfig` (attributes
  one-per-line) and the `// WHY:` / `// TODO:` / `// HACK:` comment convention applied across the host source.

## 5.6.0 - Simpler agent API, code-style rules, benchmark comparison (2026-07-11)

- **`ApplyToPolicy` is now optional.** `AskAsync`/`AskWithCallback` auto-register the built `AgentConfig`
  with the global `CoreAIAgent.Policy` on first use, so the newcomer flow is just `Build()` → `Ask*()`.
- **Code style + comments.** Shared `.editorconfig` (attributes on their own line); obvious comments stripped
  and genuine ones tagged `// WHY:` / `// TODO:` / `// HACK:` across the core host source.
- **Benchmark: G7 stops capturing a scene screenshot** (unreadable composite; G6 stays the only hero image),
  and the frontier comparison chart is now the benchmark's own vertical bar chart rendered to PNG.

- **Structured world spawning.** Added `worldPositionStays` to `world_command` `spawn`, `spawn_batch`, and
  `change`. The default is `false`, so parented position/rotation values are local; `true` preserves the
  world transform. Batch items can override the call-level default. Tool guidance now recommends named
  `empty` roots for wells, stalls, buildings, and other compound objects.

## 5.5.0 - R6 resilience, benchmark v2 tooling, CI/package gates (2026-07-11)

- **R6 resilience wiring.** `LlmPipelineInstaller` now composes `Timeout( Logging( RetryingStreaming( routed )))`,
  so the portable-core request timeout and the pre-commit streaming retry are on by default for every backend.
- **Benchmark v2 tooling.** G6 free-build now exports each model's castle as a Unity prefab
  (`Assets/Benchmark/<model>/`, colours baked into material assets, a `BuiltBy_<model>` label child); the hero
  screenshot shows a "camera looks" counter; the image-feedback prompt no longer coaches vision use. The v2
  frontier-model sweep (7 models) is published in the leaderboard with a comparison chart and honest caveats.
- **F-12 CI gate.** Added a `merge_group` trigger with a `merge-queue-gate` job that FAILS (not skips) when
  `UNITY_LICENSE` is absent on the merge queue, plus a fork-safe `package-graph` job that checks all five
  packages are version-locked and every internal `com.neoxider.*` dependency pin resolves.
- **F-22 package isolation.** Added `CoreAI.Core.Tests`, a package-local EditMode assembly referencing only
  `CoreAI.Core`, proving the core package compiles and tests in a standalone UPM graph.

## 5.4.0 - MoonSharp removed; Lua-CSharp is the only VM (2026-07-10)

- **MoonSharp purged from the whole project.** The MoonSharp Lua VM, its ~22-file runtime/binding/sandbox
  layer, the `org.moonsharp.moonsharp` UPM dependency, and the `COREAI_HAS_MOONSHARP` scripting define are
  all removed. Lua now runs exclusively on the managed, AOT-safe Lua-CSharp runtime, which ships bundled as
  `Lua.dll` + `Lua.Annotations.dll` inside the CoreAI Mods package (`Assets/CoreAIMods/Plugins/`) — there is
  no external Lua package to install.
- **Setup surface updated.** `CoreAI → Setup → Modules → MoonSharp (Lua)` is replaced by
  `Lua (Lua-CSharp) → Enable Lua / Disable Lua` (toggles `COREAI_NO_LUA`; the VM is bundled, nothing to
  install). `CoreAI → Setup → Install Git Dependencies` no longer adds the MoonSharp package. Module status
  reports the bundled Lua-CSharp runtime.
- **Benchmark migrated to Lua-CSharp.** The game-creation benchmark harness (`BenchmarkLuaExecutor`) now runs
  on `LuaCsSecureEnvironment` / `LuaCsApiRegistry` / `LuaCsLogicSlots`; all G1–G8 scenarios compile without
  MoonSharp. The 10 bundled demos and the RogueliteArena example were ported to the Lua-CSharp binding API.
- **link.xml** preserves the Lua-CSharp assemblies (plus the Resources/TextAsset members CoreAI loads
  prompts/skills/bundled mods through) instead of MoonSharp.
- Removed the obsolete `Assets/dev/LuaVmComparison` VM-comparison harness (it only existed to benchmark
  MoonSharp against Lua-CSharp).

## 5.3.0 - camera stability and benchmark v2 host (2026-07-10)

- **`CoreAI → Getting Started` welcome window.** A single onboarding entry point that opens automatically
  on first import: a one-click launcher for every bundled demo (each with a one-line description and an
  offline/needs-model tag, strongest demos featured first), the current backend status with quick links to
  Settings and recommended models, a "30-second start" Create-Chat-Demo button, and links to Quick Start /
  full walkthrough / demo READMEs. Makes the 10 demo scenes discoverable instead of buried under menus.
- Replaced `GameObject.Find` camera/target lookup with active-scene-safe typed enumeration, eliminating
  native `go.IsActive()` assertions when EditMode tests leave inactive objects behind. Missing look targets
  now restore the moved object position before returning an error.
- Isolated `LiveMechanicsModsChat` scene tests from the caller's scene setup and added camera regressions
  for inactive objects, successful look-at, and missing-target rollback.
- Removed the stale developer-harness copy of `Microsoft.Bcl.TimeProvider.dll`; the harness now reuses the
  single NuGet-owned 10.0.9 assembly. Its synchronous correctness smoke no longer blocks on Lua-CSharp
  yielding coroutines and directs those cases to the frame-pumped smoke.
- Benchmark comparison titles now come from `BenchmarkInfo.TitleWithVersion`, so v2 reports cannot be
  mislabeled as v1.
- Verification snapshot: EditMode 1,613 total (1,609 passed, 4 optional third-party ignored, 0 failed);
  PlayMode `FastNoLlm` 67/67; deterministic G8 PlayMode 3/3; full local 4B G1-G8 benchmark
  88.1/100 with G8 3/3.

## 5.2.0 - verified demos and release stabilization (2026-07-10)

- Fixed Hub/MiniRpg missing components and restored valid Hub/chat asset wiring in MiniRpg and
  WaveAutoBattler; Wave runtime colors now keep the active render-pipeline material.
- Removed a stale Path Tracing managed reference from the URP global settings that produced a
  missing-type console exception on Unity 6000.3 / URP 17.3.
- Added a one-click NuGet bootstrapper, Director AI controller recipe with scene-lifetime
  cancellation, content-filter tests, and a ten-scene deterministic demo smoke gate.
- Enabled the optional Mods/Hub integration in the source-tree development project and documented
  the five-package 5.2.0 graph. The benchmark package now declares its real Mods dependency.
- Verification snapshot: EditMode 1,598 total (1,594 passed, 4 third-party ignored), FastNoLlm
  PlayMode 67/67; representative live tests use the local `qwen3.5-4b-mtp` profile.

## 5.1.0 - audit remediation: durability, fallback correctness, sandbox hardening (2026-07-10)

Release of the 2026-07-10 audit remediation wave (findings F-01…F-16 of the 2026-07-10 repository
audits, since removed; any remaining open findings are tracked in `TODO.md`).
Version lockstep with `com.neoxider.coreai` 5.1.0; `coreaimods` / `coreaihub` / `coreaibenchmark`
ship the same version.

- **World state (F-04, F-06):** `Save()`/`DestroyAllWorldObjects()` include inactive objects;
  `Reset()` clears unresolved objects; WebGL IDBFS flush after save; always-on auto-save loop with
  a single quit-save; mod rehydrate now waits for `WorldRestoreCompleted` (restore-before-mods
  ordering guarantee).
- **`load_scene` (F-05):** validates the scene against Build Settings (plus an optional per-scope
  whitelist for Lua) and fails with a clear error instead of reporting success.
- **Audit log writer (F-07):** bounded queue (drop-oldest + dropped-count marker), drain-on-Dispose
  with deadline, seq/hash committed only after a successful write, rotation marker + anchor entries,
  serialized flushes, shared `CoreAiWebGlPersistence` IDBFS helper.
- **Fallback (F-09):** real streaming/internal timeouts now fall back to the secondary backend;
  caller cancellation still rethrows; streaming "commitment" requires visible text, a tool call, or
  an error (control chunks no longer commit the primary).
- **Lua sandbox (F-08, in `coreaimods`):** per-instruction GC allocation budget (default 64 MB) on
  both MoonSharp and Lua-CSharp VMs; `table.concat` output capped like `string.rep`.
- **Mod events (F-13):** per-subscriber isolation — a throwing subscriber no longer breaks
  `LoadMod` or starves other subscribers.
- **Diagnostics (F-16, F-23):** turn-trace sink capped (32 roles) with `Clear()`; IMGUI dashboards
  rebuild text at most 4×/sec.
- **Hub mods UX:** version history + revert, bundled-update badge + apply, export/import via
  clipboard, cached mod list with debounced search.
- **Packaging (F-02):** Hub-facing mods code extracted into optional `CoreAI.Mods.Hub` assembly (self-disables without
  the Hub package); benchmark suite extracted into
  `com.neoxider.coreaibenchmark`; package dependency graphs now match real asmdef references.

## 5.0.13 - Tool round splits streaming assistant bubble (2026-07-09)

- **Fix: assistant prose streamed before and after a tool round now lands in two separate bubbles (claude/cursor-style)
  instead of one.** Previously the streaming bubble opened at the start of the turn was reused for all prose, so
  tool-call bubbles were appended *below* it — leaving the final answer at the top and the tool calls at the bottom,
  forcing the user to scroll up. At a tool-round boundary the in-flight prose bubble is now sealed and any post-tool
  prose opens a fresh bubble beneath the tool-call bubbles.
- The full assistant transcript (both prose parts concatenated exactly once) is unchanged, so history/hydration
  behaviour is unaffected.
- **Tests:** `CoreAiChatPanelToolRoundBubbleEditModeTests` pins the split
  (`Streaming_WithToolRound_SplitsProseIntoSeparateBubbles`) and the no-tool single-bubble case
  (`Streaming_WithoutToolRound_KeepsSingleProseBubble`).

## 5.0.12 - Immutable audit log (2026-07-09)

- **New audit log system: immutable, append-only, tamper-evident.** All LLM requests/responses, tool calls, and world
  mutations are recorded to a single SHA-256-chained JSONL file at `persistentDataPath/CoreAI/Audit/audit.jsonl`.
  Background writer, rotation at 50 MB, zero main-thread blocking.
- **New portable core types:** `IAuditLog`, `AuditEntry` (struct with `AuditEntryKind` discriminator), `AuditHash`
  (SHA-256 + chain helper), `AuditContext` (traceId-keyed prompt hash + model cache), `NullAuditLog`.
- **New Unity types:** `AuditLogWriter` (background batch flush loop), `LlmAuditInterceptor` (subscribes
  `LlmRequestStarted/Completed` + `LlmBackendSelected`), `ToolCallAuditInterceptor` (subscribes
  `CoreAi.OnToolCallCompleted/Failed`), `AuditedWorldCommandExecutor` (decorates `CoreAiWorldCommandExecutor`),
  `AuditLogInstaller`.
- **Integration:** `AuditLogInstaller.RegisterAuditLog()` called from `CoreServicesInstaller.RegisterCore` — zero setup.
  `AiOrchestrator.BuildRequestAsync` computes prompt hash and stores via `AuditContext`.
- **Tests:** `AuditHashEditModeTests`, `AuditEntryEditModeTests`, `AuditLogWriterEditModeTests` cover hash chain, entry
  serialization, context caching, null log.
- **Docs:** New `AUDIT_LOG.md` with architecture, field reference, tamper-evidence verification, performance
  characteristics. Updated `ARCHITECTURE.md` and `DOCS_INDEX.md`.

## 5.0.11 - World state save/load with colour persistence (2026-07-09)

- **New world state save/load system (`WorldStateManager`).** All AI-spawned objects (`WorldObjectComponent`) are
  auto-saved to `persistentDataPath/CoreAI/WorldState/world_state.json` on Play Mode exit and auto-loaded on next entry.
  Includes:
    - `IWorldStateManager.Save()` / `TryLoad()` / `Reset()` API
    - Hub **World** tab with status, Reset World, and Save Now controls
    - Scene mismatch guard (skips load if scene name differs)
    - Atomic file write (`.tmp` + rename)
- **Colour capture is optional.** Only objects where `set_color` was called (detected via `MaterialPropertyBlock`)
  persist `cr/cg/cb/ca`. Prefabs without explicit colour keep their original material on reload. Old `1.0`-format saves
  load without colour changes.
- **Load starts from a clean slate.** `TryLoad` now destroys any pre-existing `WorldObjectComponent` objects before
  re-creating from the snapshot, so duplicate `persistentId`s can never accumulate across sessions.
- **Periodic auto-save.** `WorldStateAutoSaveHook` (on the Hub prefab) saves every 60s in addition to on-quit,
  protecting against crashes between an edit and the next exit.
- **`WorldStateHubBinder` + `WorldStateAutoSaveHook` are now part of the `CoreAiHub` prefab**, so the World tab and
  auto-save work in any scene that instantiates the Hub (no manual component wiring needed).
- **New files:**
    - `WorldObjectComponent` — tag MonoBehaviour on each spawned object
    - `WorldStateManager` / `IWorldStateManager` — core save/load logic
    - `WorldStateEntryPoint` — VContainer `IStartable` for auto-init
    - `WorldStateHubPage` / `WorldStateHubBinder` — Hub UI tab
    - `WorldStateAutoSaveHook` — catches Play Mode exit + periodic save
- **Tests:** `WorldStateManagerPlayModeTests` covers save/load/reset, explicit-colour persistence, and prefab material
  preservation.
- **Demo registry:** `DemoPrefabRegistry` now also exposes `test.marker` (a sphere prefab) alongside `enemy.basic`.

## 5.0.10 - Self-spawning model-download indicator for mobile builds (2026-07-06)

- **New `CoreAiModelDownloadOverlay`: a drop-in, self-spawning on-screen indicator for LLMUnity's
  first-run model download.** With "Download on Build" the GGUF is fetched on first launch (in
  `LLM.Awake` → `LLMManager.Setup`), but LLMUnity ships no progress UI - it only exposes the data
  (`LLMManager.downloadProgress`, `LLM.modelSetupComplete/Failed`) and expects the app to draw its own
  bar (the MobileDemo sample wires it by hand). CoreAI's download APKs therefore looked frozen. The new
  overlay is built entirely in code (no prefab to place, no scene wiring): it auto-spawns on startup
  (`[RuntimeInitializeOnLoadMethod]`, player builds only, gated on `UseLlmUnity` +
  `LlmUnityAutostartLocalServer`), builds its own top-most screen-space canvas, polls the download state
  from the main thread, **reveals only while a download is actually running, shows status + a progress
  bar + percentage, and destroys itself when the model is ready** (or shows an error and clears). It only
  observes the download; the fetch itself is still driven by LLMUnity's `LLM.Awake`.
- Editor preview: **CoreAI ▸ Debug ▸ Preview Model Download Overlay** (run in Play Mode) animates a fake
  download so you can see the indicator without a real multi-GB fetch.

## 5.0.9 - Don't trip LLMUnity's start guard when configuring an already-started LLM (2026-07-06)

- **Fix: `LlmUnityHostConfigurator.ApplyFromSettings` no longer sets start-sensitive LLMUnity fields (`remote`/`port`/
  `numGPULayers`/`flashAttention`/`model`) after the server has already started.** A
  scene-placed `LLM` auto-starts in `Awake` before CoreAI's autostart discovers it, and setting those
  guarded properties post-start made LLMUnity log `"This method can't be called when the LLM has started"`,
  which failed any PlayMode test that merely loads such a scene (`FullAccessDemo_LoadsWithFullLuaAndTargetCube`,
  `CoreAiChatDemo_RealModel_StreamsStopAndRecovers`). The configurator now skips that block with a clear
  warning when `llm.started`, and still applies the full configuration on the normal path where CoreAI
  creates the LLM inactive (so `started == false`). The unguarded `agent.llm` / `overflowStrategy` setup
  still runs in both cases.
- **Android build guidance:** bundling a multi-GB GGUF in `StreamingAssets` overflows Gradle's
  `compressReleaseAssets` (`Required array size too large`, a >2 GB Java `byte[]`). Use LLMUnity's **Download on Build**
  (`LLMManager.SetDownloadOnStart(true)`) so the model downloads to
  `persistentDataPath` on first launch instead of being packed into the APK.

## 5.0.8 - LLMUnity runs as a local OpenAI server with native tool-calling (2026-07-05)

- **The LLMUnity backend now runs the local GGUF model as its own built-in OpenAI-compatible server and
  CoreAI drives it through the native HTTP pipeline** (same path as LM Studio / OpenAI), giving real
  structured `tool_calls` instead of the old prompt-injected, regex-parsed text tool calls. Verified live:
  LLMUnity's built-in server (`llm.remote = true` + port, set before the service initializes) exposes
  `POST /v1/chat/completions` with native `tools`/`tool_calls` and SSE streaming - the same Qwen3.5-4B that
  failed the text-parse memory/tool tests emits clean `finish_reason:"tool_calls"` through this path.
- **New `CoreAISettingsAsset.LlmUnityServerPort`** (default 13333) + adapter `LlmUnityServerHttpSettings`
  (`IOpenAiHttpSettings` pointed at `http://localhost:{port}/v1`, model name supplied explicitly since the
  server implements only `/v1/chat/completions`). `LlmUnityHostConfigurator.ApplyFromSettings` now sets
  `llm.remote = true` + port **before** the native service starts (ordering is required - flipping remote on
  an already-started LLM does not bind the socket). `LlmUnityAutostartEntryPoint` additionally polls the
  OpenAI endpoint until it accepts requests before declaring ready.
- **Removed the legacy text-parse LLMUnity pipeline**: `LlmUnityMeaiChatClient`, `MeaiLlmUnityClient`, and
  `MeaiLlmClient.CreateLlmUnity` are deleted; `LlmClientRegistry` / `LlmPipelineInstaller` build the native
  `OpenAiChatLlmClient` over `LlmUnityServerHttpSettings` for the LLMUnity path.
  `MeaiLlmClient.TryExtractToolCallsFromText`
  (a cross-backend text fallback) is unchanged. WebGL is unaffected (the whole LLMUnity path stays behind
  `!UNITY_WEBGL`); Android ships the server-capable `libllamalib_android.so` (`LLM_Start_Server` exported).

## 5.0.7 - warn when a hand-set LLMUnity field conflicts with CoreAI (2026-07-05)

- **`LlmUnityHostConfigurator.ApplyFromSettings` now logs a clear warning** (once, when it configures the
  agent) if the resolved `LLMAgent` has `remote == true` or `overflowStrategy != None` before CoreAI
  overrides them. CoreAI owns both fields on the LLMUnity path (local in-process model; context managed by
  CoreAI's own compaction), so a hand-set value was silently ignored - the warning makes it obvious *why*
  and points `remote` users at CoreAI's `ClientOwnedApi` / `ServerManagedApi` (HTTP) instead, which is
  unrelated to LLMUnity's own `remote` server feature.

## 5.0.6 - force LLMUnity Overflow Strategy to None (CoreAI owns context) (2026-07-05)

- **`LLMAgent.overflowStrategy` is now explicitly set to `ContextOverflowStrategy.None`** wherever CoreAI
  creates the agent - runtime (`LlmUnityHostConfigurator.ApplyFromSettings`) and Editor
  (`CoreAI/Setup/Create LLMUnity Objects` / scene creators). CoreAI builds the whole prompt itself and
  calls `Chat(addToHistory: false)`, so the agent's internal chat history is always empty and LLMUnity's
  built-in overflow handling (`Truncate` / `Summarize`) has nothing to act on - its Inspector default (`Truncate`) only
  *implied* LLMUnity managed the context. Forcing `None` makes the LLMUnity path behave
  like the HTTP/OpenAI path (server never manages history) and keeps context management solely in CoreAI's
  backend-agnostic, role-aware, persisted compaction (`LlmAssistedConversationContextManager`).
- Documented the rationale in `Docs/MemorySystem.md`.

## 5.0.5 - remove brittle default-backend assertion from singleton test (2026-07-05)

- **Removed `CoreAISettingsAssetEditModeTests.Singleton_ShouldLoadFromResources`.** It hardcoded the
  shipped `Resources/CoreAISettings.asset` default (`BackendType == OpenAiHttp`,
  `ExecutionMode == ClientOwnedApi`), so it broke any time that asset's backend choice changed -
  including a local, uncommitted edit - even though nothing about singleton loading was actually
  wrong. Singleton load/reset behavior is already covered by `SetInstance_ShouldOverrideSingleton`.

## 5.0.4 - standalone menu to create the LLMUnity host (2026-07-05)

- **New `CoreAI/Setup/Create LLMUnity Objects (LLM + LLMAgent)` menu item** creates the `LLM` +
  `LLMAgent` objects in the current scene on demand, regardless of `CoreAISettingsAsset.ExecutionMode`
    - useful when a scene already exists and you switch its backend to LLMUnity by hand instead of
      recreating the scene via `Create Chat Demo Scene` / `Create Bare Scene (advanced)`. Reuses the same
      `TryCreateLlmUnityObjects` (idempotent: warns instead of duplicating if `LLM` already exists) and
      selects/pings the created object afterward.

## 5.0.3 - Chat Demo scene creates the LLMUnity host too (2026-07-05)

- **`CoreAI/Setup/Create Chat Demo Scene` now creates `LLM` + `LLMAgent`** in the generated scene
  when `CoreAISettingsAsset` needs a local LLMUnity host (`ExecutionMode.LocalModel`, or `Auto` with
  `AutoPriority.LlmUnityFirst`) - previously only the separate `Create Bare Scene (advanced)` menu
  did this, so the primary, documented "first scene" workflow (`QUICK_START.md`) silently skipped it
  and relied entirely on the runtime lazy-create fallback (`ConfigurableLlmAgentProvider`) to fill
  the gap at play time, with no `LLM`/`LLMAgent` visible in the Editor to configure beforehand.
- **`CoreAIBuildMenu.NeedsLlmUnity(CoreAISettingsAsset)` and `TryCreateLlmUnityObjects` are now
  `internal`** (shared, not duplicated) so any scene creator in the `CoreAI.Editor` namespace can
  reuse the same "does this scene need a local LLMUnity host" decision and creation logic.
- Verified live: with `CoreAISettingsAsset.BackendType = LlmUnity`, `TryCreateLlmUnityObjects` is
  idempotent (a second call detects the existing `LLM` and skips instead of creating a duplicate)
  and `NeedsLlmUnity` returns `false` for a `null` settings reference.

## 5.0.2 - fix no-Lua consumer compile (2026-07-05)

- **`LuaModRuntimeTickDriver` is now guarded by `COREAI_HAS_MOONSHARP && !COREAI_NO_LUA`** - it was
  the only Lua-referencing file without the guard, so projects without the MoonSharp package failed
  to compile the package (`CS0246: LuaModRuntime could not be found`). Audited the whole Runtime
  tree: every other Lua reference already sits behind the define.

## 5.0.1 - package ships the full WebGL link.xml (2026-07-05)

- **`link.xml` now ships complete inside the package** (MoonSharp, `UnityEngine.Resources` /
  `TextAsset`, MEAI assemblies, `CoreAI.Core`, `CoreAI.Source` preserves). Unity picks up package
  link.xml automatically, so consumer projects need NO link.xml of their own - only the two player
  settings (Managed Stripping = Medium, IL2CPP Code Generation = Faster (smaller) builds). The
  project-level `Assets/link.xml` was removed; docs updated with a template for game-side binding
  assemblies (`LUA_ACCESS_MODES.md`).
- `Resources/AgentSkills/LuaModding.txt` regenerated with the edit-existing-mod workflow.

## 5.0.0 - skills via inspector/SO, runtime API, Resources override (2026-07-04)

- **CoreAILifetimeScope "Role Skills"** - bind agent roles to `SkillSetAsset[]` in the inspector (instructions from a
  TextAsset or inline text); registered automatically at container build.
  The FullAccess demo ships `LuaModdingSkill.asset` wired to the Programmer role as the reference
  setup.
- **`CoreAi.AddSkillForRole(roleId, skill)`** - runtime code path over the same live catalog;
  skills added mid-session are immediately readable via `read_skill`.
- **`Resources/AgentSkills/LuaModding.txt`** - canonical text of the built-in Lua Modding skill;
  a host can replace it the same way as `AgentPrompts/System` overrides. A test pins it equal to
  the built-in fallback so the two never drift.
- **WebGL survives Managed Stripping Medium.** `link.xml` preserves the whole `CoreAI.Source`
  assembly (VContainer creates DI types via reflection, MoonSharp reflection-invokes binding
  callbacks - per-type preserve lists broke one type per build); input bindings factory-registered;
  verified in-browser (self-test 16/16, Tetris persists across reload). Recommended WebGL settings (Medium + IL2CPP
  OptimizeSize, fixes the LLVM linker OOM) documented in LUA_ACCESS_MODES.md.
- **Semver:** major (5.0), lockstep with **`com.neoxider.coreai` 5.0.0** - the on-demand skills platform for built-in
  roles.

## 4.20.0 - Mod timers actually tick; Lua input API; mod editor panel; Lua platform example (2026-07-04)

- **Semver:** minor with **`com.neoxider.coreai` 4.20.0** (`hooks_on('tick')` alias, `{id=...}` table
  coercion - see the core changelog).
- **Mod timers actually tick in players.** The `RegisterEntryPoint<ITickable>` registration never
  produced a dispatched tickable (verified live: `ITickable` unresolvable, every `hooks_every` timer
  frozen in editor AND WebGL). `LuaModRuntimeTickDriver` (plain MonoBehaviour on
  `CoreAI_LuaModTicker`, created in the installer build callback) now drives `LuaModRuntime.Tick`
  every frame. Startup rehydration + the ticker are **play-mode-only**: EditMode containers share the
  real persistent mod store, so rehydrating there injected mods persisted by earlier runs into every
  fresh container, and `DontDestroyOnLoad` throws outside play mode.
- **NEW: Lua input API (Gameplay tier).** `CoreAiInputLuaRuntimeBindings`: `input_key` /
  `input_key_down` / `input_key_up`, `input_mouse_button` / `input_mouse_down`, `input_mouse_x/y`,
  `input_axis` - read-only over `UnityEngine.Input`, KeyCode names case-insensitive plus
  `left/right/up/down` and digit aliases. Game logic (steering, clicks) can now live entirely in a
  mod. Documented in `LUA_GAME_API.md`.
- **Mod manager: per-mod source editor.** Every active/inactive mod row has an Edit button opening a
  closable window with the mod source in a text area. Save reloads a running mod (compile error keeps
  the old mod running and the window open with the error) or updates the stored source of an inactive
  one; Close discards - the buffer is a private copy.
- **Demo: Lua platform example (`LuaPlatformExampleController`, FullAccessDemo, F6).** Creates every
  Lua script itself: a two-mod self-test (timers, tick alias, variables/closures, varargs, coroutines,
  store roundtrip, cross-mod ping/pong events, input API - 11 checks, PASS verdict aggregated from
  `report()`) and a 3D Tetris built from ONE WorldEdit-tier Lua mod: board state in Lua tables,
  gravity/input/HUD/camera-orbit on four `hooks_every` timers, A/D steer + S soft-drop via the input
  API, autopilot after 5 s idle, line clears, score persisted in the mod store, generation-suffixed
  object names so reloads survive Unity's deferred destroy, camera orbit around the board via
  `coreai_world_change('Main Camera', ...)`. Persisted with the mod store: the game auto-resumes
  after restart (the restart test).
- **Demo panels: programmatic + configurable toggling.** `PanelVisible` / `ToggleKey` public APIs on
  the mod manager and the platform example; `KeyCode.None` disables the hotkey (matching the token
  budget overlay convention).
- **Mods-chat autoload grants the host tier.** The persistence controller autoloads saved mods with
  `All|Full` when the scope enables Full Lua (was: hardcoded `All`, silently stripping `unity_*` mods
  on every restart).

## 4.19.0 - WebGL Full Lua on; SSE fetch bridge stabilized + tested; cumulative usage (2026-07-04)

- **Semver:** minor with **`com.neoxider.coreai` 4.19.0** (WebGL Full-Lua crash fix, rate-limit window parsing,
  tool-error accounting - see the core changelog).
- **Full Lua no longer force-disabled on the WebGL player.** `CoreAILifetimeScope` passes the inspector's
  `enableFullLuaAccess` through on WebGL now that the IL2CPP crash is fixed; availability is still gated by
  `SecureLuaEnvironment.WebGlLuaOptIn` (`EnableLuaOnWebGl`). Lua PlayMode test fixtures dropped their `!UNITY_WEBGL`
  guards (the blind spot that hid the crash).
- **WebGL SSE fetch bridge stabilized + tested.** From a dedicated audit: missing `Content-Type: application/json` fixed
  (LM Studio's Express server hard-reset such requests as "Failed to fetch"; Groq tolerated them), per-chunk
  `stringToNewUTF8` allocations now freed (unbounded wasm-heap growth ended in tab OOM on long sessions), rolling
  body-inactivity watchdog (a stalled stream after headers aborts as a typed Timeout instead of hanging), `Timeout`
  surfaces as `LlmClientException(Timeout)` instead of a fake HTTP-0 "CORS/network" failure, terminal-state guard
  against double callbacks incl. synchronous `fetch()` throws, `abortReasons`/registration/parked-read leak fixes, and
  an empty-chunk dequeue can no longer signal a false EOF. Coverage: protocol helpers extracted to
  `FetchSseTransportProtocol` (18 EditMode tests) + a node harness driving the real `.jslib` with a mocked browser
  `fetch` (9 scenarios / 26 assertions, `Assets/CoreAiUnity/Tests/Node~/fetch_sse_jslib_test.js`).
- **Streaming usage is cumulative and survives cancelled turns.** `MeaiLlmClient` sums provider usage across every tool
  roundtrip (was: last roundtrip only) and emits it immediately as a usage-bearing chunk, so `RoutingLlmClient`
  publishes `LlmUsageReported` even when the turn later times out - the token budget panel no longer shows zeros for a
  turn that burned tokens.
- **Backend panel: close button + translucent background.** Regenerated prefab has a corner "x"
  (`CoreAiBackendPanel.Close()`, wired via `Wire(..., close)`) and a 0.6-alpha background.
- **Tool loop parity upgrades (audit close-out, see core changelog).** Streaming history trimming, final no-tools
  summary turn at caps, schema hints on conversion errors, deterministic synthetic tool_call_ids, raw-args echo for
  parse errors, intra-batch duplicates allowed, non-streaming cumulative usage. Held hybrid prose is flushed before
  native tool roundtrips (no more lost words after an unclosed `{`).
- **Chat tool bubbles render real results.** `CoreAiToolCallChatFormatter` unwraps `JsonElement` values instead of
  showing `{"ValueKind":N}`.

## 4.18.4 - lockstep with com.neoxider.coreai 4.18.4 (2026-07-04)

- Transient-HTTP rescue chain (request -> retry -> non-streaming fallback -> typed error) for
  429/408/5xx (see the core package changelog); regression tests live in this package. 36/36.
- `CoreAiChatExternalDriver.ApplyBackendJson` accepts optional `maxTokens`/`temperature`/
  `timeoutSeconds` (Groq counts max_tokens toward TPM); new `RunLuaDiag` staged Lua diagnostic for
  the WebGL null-function investigation.
- FullAccessDemo scene now ships the `CoreAiBackendPanel` prefab (runtime API settings UI).

## 4.18.3 — lockstep with com.neoxider.coreai 4.18.3 (2026-07-04)

- Bounded HTTP 429 retries (2, Retry-After-aware) before the RateLimited error surfaces (see the
  core package changelog); regression tests live in this package's test assembly. SSE fixture: 35/35.
- New opt-in `CoreAiChatExternalDriver` (spawns only with `?coreai-external-driver=1` in the page
  URL or `COREAI_EXTERNAL_DRIVER=1`): SendMessage bridge for WebGL/browser automation —
  `SubmitPrompt` routes a prompt through the real chat turn pipeline, `ApplyBackendJson` switches
  the LLM backend at runtime via `CoreAiBackend.ApplyHttpApi`. Synthetic DOM events cannot reach
  Unity 6's Input System, so this is the supported headless path for WebGL smoke tests.

## 4.18.2 — lockstep with com.neoxider.coreai 4.18.2 (2026-07-04)

- Starved-stream watchdog: keep-alive-only SSE attempts abort after 15s instead of waiting for the
  server to close the connection (see the core package changelog); the EditMode regression test
  lives in this package's test assembly.

## 4.18.1 — lockstep with com.neoxider.coreai 4.18.1 (2026-07-03)

- Starved-SSE fallback to a non-streaming completion (see the core package changelog); the EditMode
  regression test lives in this package's test assembly. SSE fixture: 32/32.

### Runtime backend switching: CoreAiBackend facade + Canvas panel prefab (2026-07-03)

- **New `CoreAiBackend` static facade** — switch the LLM backend at runtime without restarting the
  scene or rebuilding the DI container: `ApplyHttpApi(baseUrl, apiKey, model, ...)`,
  `ApplyServerManagedApi`, `ApplyLlmUnity(ggufModelPath?, agentName?, numGpuLayers?)`,
  `ApplyOffline(...)`, `ApplyAuto()`, plus hot `SetModel` / `SetApiKey` / `SetApiBaseUrl`. A switch
  mutates the shared `CoreAISettingsAsset` and hot-swaps the routed primary client in the live
  `LlmClientRegistry` (via the new shared `LlmPipelineInstaller.BuildRoutedPrimaryClient`, so a
  swapped client has identical semantics to a bootstrapped one — including the secondary-backend
  fallback decorator); the very next request uses the new backend. Pre-bootstrap calls are
  settings-only and return `false`.
- **`CoreAiBackend.VerifyAsync`** — health probe through the active backend returning
  ok/error/latency; never throws. **`CoreAiBackend.Status`** — current mode / base URL / model /
  GGUF path / liveness snapshot. **`OnBackendChanged`** event for UI sync.
- **Drop-in Canvas prefab `Assets/CoreAiUnity/Prefabs/CoreAiBackendPanel.prefab`** — uGUI/TMP panel (backend dropdown
  Auto / LLMUnity / HTTP API / Offline, base URL + write-only API key + model
  fields, Apply and Test buttons, status label) driven by the new `CoreAiBackendPanel` component.
  Also creatable via `GameObject → CoreAI → Backend Panel (Canvas)`; the prefab can be regenerated
  with `CoreAI → UI → Regenerate Backend Panel Prefab`.
- **Settings:** `CoreAISettingsAsset` gains runtime setters `SetApiKey` / `SetModelName`.
- **Docs:** new guide `Docs/RUNTIME_BACKEND_SWITCHING.md`; `DEVELOPER_GUIDE.md` links it from the
  execution-modes section.
- **Tests:** EditMode facade + panel coverage (switches mutate settings, events fire, empty key
  field keeps the configured key, builder hierarchy fully wired); PlayMode end-to-end against a real
  `CoreAILifetimeScope` (offline custom-response switch serves the next request, unreachable-HTTP
  probe fails then offline recovers); live PlayMode test boots Offline and retargets to the
  configured local server at runtime (probe + real model answer).

### Live PlayMode suite green on a stricter local model (2026-07-03)

- **`RequireSpecific` forced tool mode goes through the portable mapping** (`RequireAny` + tools
  narrowed to the one requested function) with an EditMode test asserting the resulting
  `ChatOptions` shape; see `com.neoxider.coreai`'s changelog for the rationale.
- **Live-model PlayMode tests no longer reward prose over tool calls.** The whole LlmVerification
  suite was re-run against a stricter reasoning model (qwythos-9b) and the failures were all
  test-harness assumptions, not runtime bugs: the `AllToolCalls` Lua hint now names the actual
  sandbox API (`create_item`/`report`) instead of letting the generic Programmer prompt advertise
  world APIs the stub does not register; `WorldTool_MoveObject` accepts `change`+position (the tool
  schema's documented way to move — `move` is only a legacy executor alias); the crafting and
  multi-agent workflow steps that verify execute_lua plumbing force the call via
  `ForcedToolMode.RequireSpecific`; the merchant negotiation step states that the purchase must be
  completed with `buy_item` in the same turn; and the crafting quality assert accepts a numeric
  quality computed in Lua from ingredient stats, not only an integer literal.

### Streaming-by-default task execution (2026-07-03)

- **Agent task execution now streams by default.** `AiOrchestrator.RunTaskAsync` runs through the
  streaming tool path (`CompleteStreamingAsync`) when `EnableStreaming` is on, so the parallel
  execute-as-you-stream tool calls apply to tasks, not just chat; non-streaming stays as the fallback
  when streaming is disabled.
- **PlayMode tool-calling diagnostics.** `AllToolCallsPlayModeTests` now writes a per-step LLM debug
  bundle under `TestResults/CoreAI/LlmDebug` — the system prompt (with the tool contract), the tools
  actually offered to the model, the raw model response, and the executed tool-call history — so a
  "model did not call the tool" result can be traced to prompt/tool wiring vs model behaviour vs a
  transport failure. The tests' `CapturingLlmClient` now forwards `CompleteStreamingAsync` to the
  inner client instead of collapsing it to non-streaming, so they exercise the real streamed path.
- **EditMode:** coverage for the transport-send retry on stream-open (a first-attempt send failure
  retries and the stream still completes).

### Parallel execute-as-you-stream tool calls (2026-07-03)

- **`MeaiLlmClient` now awaits the new `ToolExecutionPolicy.CompleteStreamedTurnAsync` on both the
  happy path and the mid-stream-abort path**, closing out the newly parallel streamed turn: calls
  drained mid-stream are scheduled concurrently (bounded by `MaxParallelToolCalls`, default 4), so a
  long multi-call build turn now mutates the world up to `MaxParallelToolCalls` calls at a time while
  the model is still streaming, instead of one-by-one. Results are collated in arrival order; a turn
  aborted mid-stream is still finalized (unfinished calls become failed slots) before the failure
  surfaces. (See `com.neoxider.coreai`'s changelog for the policy-side guarantees.)
- **EditMode coverage added**: policy-level tests for bounded overlap, serialized mutating built-ins,
  and streamed-turn echo semantics, plus a client-level parallel streaming test through
  `MeaiLlmClient`.

### Streaming-loop and benchmark hardening from the independent audit (2026-07-03)

- **A mid-stream transport failure no longer abandons a partially-executed streamed turn.**
  `MeaiLlmClient`'s streaming loop enumerates the inner stream manually so a throw from
  `MoveNextAsync` is intercepted: when tool calls already executed mid-stream, the turn is finalized
  via `CompleteStreamedTurn` (consecutive-error record + echo-signature registration) and the
  failure surfaces as a terminal chunk with `Error` + `ExecutedToolCalls` — a partially-applied turn
  is a graded failure with traces, not a clean transport error a caller might blindly replay.
  Failures before any executed call propagate exactly as before (keeps `FallbackLlmClientDecorator`
  fallback semantics); cancellation finalizes the turn, then rethrows.
- **LLMUnity backend: `MaxOutputTokens = null` now resets `numPredict` to `-1` (unlimited).**
  The shared agent previously kept the PREVIOUS request's cap when a later request resolved to
  "unlimited", silently truncating it (`ApplySamplingToAgent` only assigned on `HasValue`).
- **Benchmark suite timeout chain is now self-consistent.** The soft suite budget (env
  `COREAI_BENCHMARK_SUITE_BUDGET`) is clamped to `NUnit [Timeout] − report margin` (6300s with the
  current 6600s/300s values, warning on clamp; default stays 6000s), and a scenario rep only starts
  if its WORST case — all retry attempts at the full per-scenario timeout, including a
  `COREAI_BENCHMARK_TIMEOUT` override — fits inside the budget. A rep starting just under the budget (or hanging through
  every retry) can no longer blow through the NUnit hard abort, which writes no
  artifacts. The launcher watchdog comment documents the required ordering: soft budget < NUnit
  timeout < watchdog (7200s).
- `.gitignore` now covers `Assets/InitTestScene*` (Unity Test Runner leftovers from aborted runs);
  inset-layout comments in the report harness corrected to the actual 4K composite math.

### Benchmark: custom comparisons from hand-picked reports (2026-07-03)

- **`GameCreationBenchmarkLauncher.ParseSummary(jsonPath)` is now public** (wrapping the private
  parser), so editor scripts can build comparison charts from any explicit set of report JSONs via
  the already-public `WriteComparison` — e.g. cloud models and local models as two separate charts —
  instead of the Compare tab's newest-per-model default. Documented in `Docs/BENCHMARK.md`.

### Execute-as-you-stream tool calls in the streaming loop (2026-07-02)

- **`MeaiLlmClient` now executes each native tool call the moment its streamed argument JSON is
  complete** (via `SseToolCallAccumulator.DrainCompleted()` + `ToolExecutionPolicy.StreamedTurn`),
  instead of collecting the whole assistant turn first. With a real streaming provider the world
  visibly builds up call by call. EditMode parity tests cover intra-turn duplicate suppression, the
  one-record-per-turn consecutive-error guard, cross-turn echo of a single-call turn (suppressed
  before executing), and streamed-turn signatures blocking a later identical classic batch; a
  multi-call echo turn cannot be detected mid-stream (its combined signature only exists at turn
  end) and is prevented upstream by the wire protocol sending every tool result.

### Benchmark suite: no per-turn token caps + gate-level inset (2026-07-02)

- **All per-scenario `MaxOutputTokens` caps removed (suite default is now `0` = unlimited).**
  OpenAI-compatible `max_tokens` counts reasoning tokens, so the old caps (800 base, up to 4800 on
  the free-build) silently zeroed long-thinking models: glm-5.2 spent the entire free-build cap on
  thinking — `finish_reason=length`, no tool calls, empty scene, floor score. The per-scenario
  `TimeoutSeconds` stays as the real runaway guard, and token appetite is still priced by the
  efficiency bonus. (See `com.neoxider.coreai`'s changelog for the `0 = unlimited` semantics.)
- **The top-right report inset is now a gate-level close-up**: the camera stands just outside the
  front entrance (+Z, where models consistently build the gate), low to the ground, looking through
  the gap toward the keep — replacing the old opposite-side wide angle that duplicated the hero view.

### Benchmark harness: front-facing hero shots, sharp insets, no G1 noise (2026-07-02)

- **Hero camera flipped 180° to shoot from the front.** Models consistently build scenes gate-forward
  toward +Z, and the old offset photographed every castle from behind; the report hero shot now uses
  a front-right elevated offset.
- **Side insets render at 960×540 with 2× supersampling** (render at 1920×1080, downscale) instead of
  small direct-render thumbnails that came out blurry in the report.
- **G1 scenario scene screenshots removed** (`CaptureScene => false`): three near-identical
  primitive-spawn shots added noise to every report while scoring never used them.
- **Benchmark launcher watchdog raised 1900s → 7200s.** A full 7-group cloud run (Opus) exceeded the
  old cap mid-run; the watchdog destroyed the TestRunner callbacks and the run finished with no
  report. 2h covers the slowest observed cloud model with margin.

### Example-game logic fixes from the independent demo audit (2026-07-02)

- **RogueliteArena: wave difficulty scaling was silently ignored.** Enemies are instantiated from
  an inactive template, so `ArenaEnemyBrain.Awake` (running on `SetActive(true)`) reset HP/speed/
  damage back to serialized defaults AFTER the director had already applied the wave multipliers.
  Defaults now only apply when no wave stats were set.
- **SymbiosisMode: the `skeleton_attack_nearest` and `skeleton_set_stance` LLM tools were no-ops**
  (the real actions were commented out — the model could "successfully" call them with zero
  gameplay effect). Wired to a new public `TryAttackNearestEnemy` (cooldown-honest) and a working
  stance system (aggressive/defensive/balanced modify attack reach and follow leash).
- **SymbiosisMode: mobile attack presses could be dropped** — the button cleared its
  `WasJustPressed` flag in its own `Update` while the player read it in another, with no script
  execution order guarantee. Replaced with an order-safe consume-on-read latch.
- **SymbiosisMode: card selection hardened** — a single empty inspector slot in
  `AvailableUpgrades` could randomly crash the card screen; missing panel/container/prefab wiring
  now disables the component with a warning instead of NRE-ing at wave end.
- **RogueliteArena: the HUD's "AI thinking" indicator no longer sticks** after the director stops
  waiting for a Creator wave plan and falls back to the linear schedule.
- Also translated the remaining Russian comments/log strings in the touched example-game files.

### Streaming tool-loop cap no longer erases a successful run's stats (2026-07-02)

- **`MeaiLlmClient`: the streaming iteration guard required visible text for a clean completion,
  but a `ToolsOnly` agent (e.g. the G6 free-build) never emits any** — so a build that hit the
  roundtrip cap after hundreds of successful tool calls always took the error path ("tool loop exceeded max
  iterations"), and the benchmark capture recorded turns=0/tools=0/~1
  token while the world plainly held the finished scene (observed live: 96-spawn colored castle,
  report stats all zero). Any successful executed tool call is now sufficient to complete
  cleanly; the guard still hard-terminates the loop either way. Verified via an independent
  Codex audit (no consumer keys off the error string; no loop-masking) plus EditMode 1361/1361
  and PlayMode FastNoLlm 48/48.

### Benchmark report images: 4K, left-column insets, close-up view (2026-07-02)

- **All report images (scene/hero shots and the model card) now render at 4K (3840x2160)** instead of
  1280x720 — the overlay (banner, caption, radar, bars) is world-space and scales for free; only the
  RenderTexture sizes and the pixel-composite metrics changed.
- **The extra-angle inset views moved from the right column to the LEFT, and a third close-up view was
  added**: opposite-side wide, top-down, and a new narrow-FOV (32 deg) low-angle zoom shot — larger
  models build compositions worth zooming into (visible in the first 4K gpt-5.5 castle). Insets are
  676x380 each, rendered natively at that size with 8x MSAA. Composite metrics (margins, banner
  clearance, inset border) scale from the image dimensions; a clamp keeps the third inset clear of the
  bottom caption bar (found by the independent Codex audit of this diff — the initial top-anchored
  stack dipped ~31px into the caption at 4K).
- Verified live: a G6 free-build run (codex/GPT-5.5 via the CLI bridge, 94/100 Pass, 60 spawns)
  produced a 3840x2160 hero PNG with all three left insets and a 4K model card; EditMode 1361/1361 and
  PlayMode FastNoLlm 48/48 green.

### G1/G2/G3/G7: stop penalizing self-verification of logic_define slots (2026-07-02)

- **`ToolCorrectness` was being dragged down by a documented-but-unwarned API gotcha, not real model
  mistakes.** A live GLM-5.2 run showed the model repeatedly calling a slot it had just
  `logic_define`'d directly as a plain Lua global (e.g. `wave_reward(5)`) to self-verify its own work —
  every such call throws `attempt to call a nil value`, since a defined slot is not a real global; only
  the harness can invoke it. This inflated `clean_lua`/`clean_tool` checkpoint failures across nearly
  every G1/G2/G3/G7 scenario using `logic_define`, even ones that otherwise scored a clean Pass. G4 had
  already been given a clarifying `VerificationNote` for this; the same clarification (as a new shared
  `GameBenchmarkScenario.LuaVerificationNote`) is now appended to all 13 other `logic_define`-using Goal
  prompts (G1 x1, G2 x5, G3 x6, G7 x1).
- Verified via an independent Codex audit (no missed `logic_define` scenarios, no concatenation issues)
  plus EditMode 1361/1361 and PlayMode `FastNoLlm` 48/48.

### Benchmark scene lighting + docs restructuring (2026-07-01)

- **G6 scene shadows were nearly invisible despite being enabled.** Both the final hero-shot key light
  and the live preview light defaulted to `LightShadows.Soft` with the default `shadowBias`/
  `shadowNormalBias`, which are tuned for room/level-scale scenes and "peter-pan" (detach/hide) the
  shadow on the ~1m benchmark primitives; `shadowStrength` was also only 0.75. Raised strength to 1
  and set an explicit low bias on both lights. (An initial pass also set `Light.shadowResolution`,
  which is Built-In Render Pipeline only and is a silent no-op under this project's URP, spamming a
  console warning per light per scene — removed once a live multi-scenario run surfaced it.)
- **Live preview light now orbits while a model builds.** `BenchmarkLivePreviewLight` spins its azimuth
  a full 360 deg every 3 minutes (elevation fixed, so the scene never goes dark) purely for a more
  watchable Game-view timelapse when recording a model's build session; the final hero screenshot uses
  a separate, static light and is unaffected.
- **README's per-model G6 castle gallery moved to `Docs/BENCHMARK.md`.** The main README keeps only the
  brief benchmark description, the single combined multi-model ranking, and links out; the full
  per-model screenshot gallery now lives in the benchmark guide's "Castle Gallery" section.
- **Live preview now shows which model is currently building.** A HUD label rigidly parented to
  `BenchmarkLivePreviewCamera` reads "Model: {modelId}" for the duration of each screenshot-capturing
  scenario, so a recorded multi-model sweep video is self-explanatory without reading the console. Hidden
  along with the rest of the live preview before the final hero screenshot, so it never appears in
  report images.
- **Full benchmark sweeps no longer inherit G6's 10-minute pacing window.** The soft whole-suite
  `COREAI_BENCHMARK_SUITE_BUDGET` default is now 100 minutes, with the NUnit hard backstop raised above it;
  G6 keeps its own 10-minute per-scenario timeout.

### Tool-calling hardening (2026-07-01 audit)

- **Streaming fails closed on bad tool JSON.** In the streaming MEAI client, a held text-shaped tool-call
  object that is incomplete or unparseable is no longer leaked to visible output at turn end — it fails
  closed like the native SSE path. The streaming tool loop now honors `MaxToolCallRoundtrips`
  (request/settings, `0` = unlimited) instead of `MaxToolCallRetries + 1`, and the hybrid held-tail buffer is
  bounded (64 KB cap) to avoid O(n²) rescans. A dropped `<think>` block that contained a tool-call-shaped
  object is now logged.
- **Atomic file stores.** `FileAgentMemoryStore` (now `IAtomicAgentMemoryStore`), `FileSkillStore`,
  `FileLuaModSourceStore`, and `FileLuaScriptVersionStore` hold a process-wide per-key lock across
  load→modify→save so concurrent turns cannot lose a `memory` append or a `manage_skills`/`manage_mods` write.
- **Scene/Camera tool robustness.** `SceneLlmTool.find_objects` is null-safe for `searchMethod`/`searchTerm`;
  `set_transform` returns a clear error on a no-op (no fields) call; the intentionally empty aggregate
  `ParametersSchema` on the multi-function Scene/Camera tools is documented (per-function MEAI schema is
  authoritative).
- **`world_command` physics validation.** `apply_force` / `set_velocity` now require at least one vector
  component: a fully-omitted vector returns the advertised missing-parameters error instead of silently
  applying zero, while an explicit `0` on any axis is still honored (so an intentional `set_velocity` stop works).
- **Non-streaming `ExecutedToolCalls` no longer vanishes on an empty final response.** `MeaiLlmClient.CompleteAsync`
  returned `Ok=false` for an empty final assistant response before copying the executed tool traces into the
  result. A turn that genuinely ran a tool (e.g. a `world_command` spawn) and then trailed off into an empty
  response silently lost all evidence that the tool ran for every `ExecutedToolCalls` consumer (orchestrator
  history, logging, telemetry) — found via a live Game-Creation Benchmark report where the G6 hero caption
  claimed `0 tool-calls` alongside `1 spawns`, a logical contradiction.
- Added EditMode tests for concurrency, streaming fail-closed, SSE accumulator, and per-tool correctness.

- **World tools consolidated around `spawn` + `change`.** The public `world_command` surface now uses
  `spawn` for creation and `change` for partial position/rotation/scale/parent edits, with `prefabKey` and
  `targetName` required for spawn and `scaleX/scaleY/scaleZ` available for meter-accurate non-uniform
  pieces. `set_color` stays public; legacy public `move` / `rotate` / `set_scale` / `parent` /
  `set_transform` are no longer advertised, and `update_score` / `spawn_particles` were removed from the
  world-command surface. Lua WorldEdit mirrors the new shape with `coreai_world_spawn({...})`,
  `coreai_world_change(name, {...})`, `coreai_world_set_color`, and `coreai_world_destroy`.
- **G6 free-build benchmark is spatially scored.** The castle/free-build prompt now states that one Unity
  unit is one meter and asks models to use `scaleX/scaleY/scaleZ`; the scorer now checks distinct names,
  bounds, castle structure, transform variety, non-uniform scale, and generic free-build overrides (city,
  character, etc.) without applying castle-only checks to custom subjects. The hero screenshot header has
  more vertical space and wrapped text so model/score/stats lines do not overlap.
- **World tool verification.** Added PlayMode coverage that runs a complex public `WorldLlmTool` task
  through spawn/change/color/UI/audio/animation/physics/list/destroy, plus Lua WorldEdit spawn/change
  coverage. EditMode now checks the complete public action surface and rejects legacy `move` from the
  public LLM tool.
- **Native tool schemas are self-describing.** Tool parameter descriptions now reach the model via
  `[System.ComponentModel.Description]` attributes on the delegate params (the `ParametersSchema` string
  only feeds the text path, not native tool-calling). Added across the World/Scene/Camera/Component tools —
  so models actually use `world_command`'s `fx/fy/fz` rotation and `scale` (verified: qwythos-9b 58/63
  spawns with rotation+scale, ornith-9b 52/52 with scale, fable-27b 79/79). New `Docs/TOOL_AUTHORING_GUIDE.md`.
- **`plane` removed from advertised spawn primitives** (models misused it as a flat ceiling/floor); the
  executor still maps it for backward compatibility.
- **Duplicate tool calls off by default** for the world/component tools (`AllowDuplicates => false`), so the
  args-aware dedup applies — distinct spawns stay allowed, exact-identical calls are skipped. Removed the
  `WithAllowDuplicateToolCalls(true)` override from every benchmark scenario.
- **Benchmark.** Each scenario's authored system prompt now reaches the model (via the new
  `AiTaskRequest.SystemPrompt`); G6 castle timeout back to 10 minutes; the free-build now grades and
  screenshots whatever was built when the model stops (empty response) or the time budget elapses, instead
  of failing the run and discarding the scene.

### WebGL + streaming migration hardening (2026-07-01)

- **Fixed a real EditMode deadlock from the WebGL `ConfigureAwait(false)` sweep.** Stripping
  `ConfigureAwait(false)` everywhere (for the `CAIU001` analyzer) reintroduced a classic sync-over-async
  deadlock: `FileAgentMemoryStoreEditModeTests` blocked the Unity main thread via `.GetAwaiter().GetResult()`
  on `FileAgentMemoryStore.SaveAsync`/`TryLoadAsync`, whose `Task.Run` continuation now needed to marshal
  back onto that same blocked thread. Fixed by converting the test to `async Task`/`await`. Separately,
  `UnityMainThreadLlmAsyncMarshaler`'s `#if UNITY_EDITOR`-only branch (which can never compile into a WebGL
  player) restored its `ConfigureAwait(false)` with a scoped `#pragma warning disable CAIU001`, since that
  code path legitimately needs it to avoid the same deadlock shape.
- **Benchmark harness now always streams**, matching every real production caller (`AiOrchestrator.RunStreamingAsync`
  via a new `DrainStreamingAsync` wrapper) instead of the non-streaming
  `RunTaskAsync` convenience path; the dead `.WithStreaming(false)` scenario overrides were removed.
  `DrainStreamingAsync` re-throws `OperationCanceledException` after the drain loop so its `Task` keeps the
  same Canceled/RanToCompletion semantics `RunScenario`'s timeout classification relies on (an independent
  Codex audit found the streamed drain otherwise completed normally even after a timeout-driven cancel).
  `SessionCapturingLlmClient.CompleteStreamingAsync` now also captures `ExecutedToolCalls` (previously
  dead code since benchmarks forced non-streaming).
- **Empty-response-after-tool-call nudge now gates on genuine success**, not mere attempt. Both
  `SmartToolCallingChatClient` (non-streaming) and `MeaiLlmClient` (streaming) nudge the model to continue
  instead of ending the turn when a response comes back with no text and no tool call after a *successful*
  tool call earlier in the same turn/request — an all-failed batch that trails into an empty response falls
  through to the existing failure-retry path instead (a Codex audit found the first version of this fix
  conflated "attempted" with "succeeded").
- **G6's live pacing note no longer leaks into fixed-count scenarios.** `BenchmarkEnvironment.DeadlineUtc`
  was set for every scenario, so every `world_command` result carried "~Xs left to build — keep going, then
  stop when done" even for G5's "exactly three actions, nothing else" — actively encouraging extra spawns
  in a scenario that wants the model to stop. Now only set for `FreeBuildLayout` scenarios (G6).
- **G6-solo progress now shows elapsed/remaining time.** `BenchmarkProgress` tracks the current scenario's
  own timeout budget; the benchmark window falls back to a time-based bar/label instead of a static "0/1"
  count when only one scenario is running.
- Fixed a `set_velocity` PlayMode test flake: `Rigidbody.AddForce(Impulse)` only lands in `linearVelocity`
  on the next `FixedUpdate`, so a queued `apply_force` impulse could land after a subsequent `set_velocity`
  assignment and add on top of it once the async `WorldLlmTool` tool-call path (unlike the synchronous
  direct-executor calls) let a physics step slip in between the two calls.
- Verified end to end on `qwen3.5-4b-mtp` (local LM Studio): EditMode 1361/1361, PlayMode `FastNoLlm`
  48/48, full G1-G6 live suite 94.1/100 (20 PASS / 3 PARTIAL / 1 FAIL).

### Second benchmark audit pass: grading gaps + custom-prompt scoring (2026-07-01)

- **`RoleFitness` "Orchestrator / Director" now carries an honest scope caveat.** A small model can rate
  9+/10 off G1-G7 alone since almost every scenario resolves in a single LLM turn — high Reasoning/Intent
  scores reflect "parsed the instruction correctly in one shot", not the sustained multi-turn orchestration
  with error recovery the role's own description asks for. The weights/gates are unchanged (that is a
  calibration decision, not a quiet fix); the role's reason text now says so explicitly.
- **G6 free-build with a full custom prompt (`COREAI_BENCHMARK_FREEBUILD_PROMPT`) is no longer graded
  against the built-in castle/generic checkpoints.** It still runs and screenshots, but a new
  `FailureAttribution.NotGraded` + `GameBenchmarkScenario.ExcludeFromScoring` keep it out of
  `SuiteBaseScore`/pass-rate/dimension breakdown — previously an arbitrary custom prompt (e.g. "spawn 3
  cubes") failed hard against the "at least 24 objects" castle checkpoint. A subject-only override
  (`COREAI_BENCHMARK_FREEBUILD_SUBJECT`) still uses the known `GenericGoal` scaffold and stays gradeable.
- **G1 world-building scenarios can no longer PASS by stacking every object at the same position** —
  added `spatial_spread` checkpoints (distinct occupied x/z cells) across all three G1 scenarios, plus a
  prompt requirement to place objects at distinct positions.
- **G6 free-build grading fixes**: the generic-subject prompt said "at least 24 objects" but grading only
  required 18 (now unified to 24, with distinct-names raised from 14 to 20 to match); bounds checking
  (`CountBoundsViolations`) checked only the spawn pivot, not the scaled extent, so an oversized object
  could sit mostly outside the -9..9 build volume and still pass (now checks real half-extents, including
  the true 2m cylinder/capsule height); `IsTowerLike()` accepted any cylinder/capsule near a corner (four thin flag
  poles could satisfy "four corner towers") — now also requires height >= 2.5m and
  footprint >= 1m.
- **G5 `exact_count`-style constraints now count actual tool-call attempts, not just recorded world
  commands** — a 4th malformed/failed `world_command` after 3 valid spawns previously still read as
  `total == 3`; `g5_exactly_three` now uses `max(recorded commands, actual tool-call attempts)`.
- **G4 playthrough scenarios now clarify that `logic_define` does not create a directly-callable global** —
  weak models sometimes tried invoking their own defined slot as a plain Lua function afterward and hit
  `attempt to call a nil value`; the harness invokes registered slots itself with hidden samples.
- **`BenchmarkReport.MeanBaseByScenario()` now excludes `Environment`/`Framework`/`NotGraded` results**,
  consistent with every other aggregate (`Scenarios()`, `SuiteBaseScore`, `DimensionBreakdown()`) — it
  previously averaged over the raw, unfiltered result list.
- Cleaned up stale `quad` references left over from its removal (README, `ICoreAISettings.cs`,
  `LLM_TOOLS.md`, `WORLD_COMMANDS.md`, `JSON_COMMAND_FORMAT.md`, `TOOL_CALL_SPEC.md`) and stale
  "median" comments/tooltips describing the (already mean-based) repetition aggregation.
- Removed a blank placeholder entry from `CoreAiPrefabRegistry.asset` (harmless — `TryResolve` rejects
  blank keys — but noisy in the inspector).
- Two independent Codex audits (one scoped to `RoleFitness`, one a fresh full-harness sweep) found and
  fixed all of the above; verified via `dotnet build`, EditMode 1361/1361, PlayMode `FastNoLlm` 48/48, and
  a live G6 custom-prompt run against `qwen3.5-4b-mtp` confirming the excluded scenario now shows "No
  graded groups" instead of a punishing FAIL.

### Benchmark report + harness fixes, G7 comprehensive scenario (2026-07-01)

- **Modelcard PNG: fixed text overflow and role-fitness number clipping.** The header (model id + score)
  used a fixed `characterSize` regardless of length — a long OpenRouter-style id could overflow the card;
  it now shrinks by length and hard-truncates past 68 characters, matching the policy the hero screenshot
  already used. Role-fitness rating numbers were clipped at the right edge of the perspective frustum
  (`barX0+barW+0.04=1.19` vs a ~1.326-unit half-width, ~0.136 margin); `barW` and the number offset were
  reduced so the margin is now ~0.276.
- **Scene screenshots had no shadows.** `AddComponent<Light>()` defaults to `LightShadows.None`; neither the
  key nor fill light in the benchmark's scene-screenshot setup ever enabled shadows. The key light now casts
  soft shadows (fill stays shadowless, avoiding a second conflicting shadow direction).
- **`quad` removed as a spawnable primitive.** Flat, single-sided, and a source of confusion; dropped from
  `CoreAiPrimitiveFactory`, `world_command`'s tool schema/descriptions, the G6 free-build prompts, and the
  `allowWorldPrimitives` tooltip. `plane` remains supported but unadvertised (unchanged).
- **`world_command` now documents that cylinder/capsule are 2m tall unscaled** (cube/sphere/plane are 1m) —
  found via a real bug this caused: G6's castle-skeleton prompt told the model `scaleY=3` for a corner
  tower cylinder, which at the true 2m base height produced a 6m tower half-buried in the ground (`y=-1.5..4.5`), with
  the "flag on top" landing inside the tower instead of above it. Fixed to
  `scaleY=1.5` (3m tower, `y=0..3`), consistent with the battlements/flags already anchored at `y=3`/`y=4`.
- **G5 "Ordered spawn" no longer passes with a trailing extra spawn.** `exact_order` checked only that the
  first three spawn names were `Gate, Player, Flag` (`spawnNames.Count >= 3`); a fourth spawn after `Flag`
  still satisfied it despite the goal saying "Flag must be the last". Now requires `Count == 3`. (Found via a Codex
  audit of the benchmark harness.)
- **Scene screenshots now reflect `change`/`set_color`.** `VisualBenchmarkWorldExecutor.OnCommand` handled
  only the legacy `move`/`set_scale`/`rotate` actions; a model correctly using the current `change` action
  to reposition/rescale/rotate an object after spawning it, or `set_color` to tint it, had that update
  silently dropped from the screenshot. (Found via the same audit.)
- **G7 — new "comprehensive integration" scenario group.** G1-G6 each isolate one skill, so even a 4B
  reference model scores 90+ across the suite. G7's "Key Puzzle" requires `world_command` spawns (exact
  zones/order/shapes) AND an `execute_lua` distance-threshold slot together, then feeds the model's OWN
  recorded spawn position back into its OWN logic slot to check they stay consistent — a model can pass an
  isolated spatial check and an isolated logic check while still being inconsistent between the two.
  `Difficulty` 9 (hardest), runs once regardless of suite reps (see below).
- **Per-scenario repeat count generalized.** `GameBenchmarkScenario.Repeatable` (bool) is now
  `RepsOverride` (`int?`): `null` inherits the suite's `COREAI_BENCHMARK_REPS`, a concrete value (typically
  `1`) always runs exactly that many times — used by both G6 (visual hero) and G7 (comprehensive). Also
  fixed the progress-bar total, which previously assumed every scenario ran the full suite rep count.
- Verified end to end on `qwen3.5-4b-mtp`: EditMode 1361/1361, PlayMode `FastNoLlm` 48/48 (re-run 3× across
  this round's fixes), full G1-G7 live suite 91.3/100 (19 PASS / 4 PARTIAL / 1 FAIL, G7 100/100 1/1 pass).

## 4.17.0 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.17.0**.

- **Tool-call history is unlimited by default (0).** `maxToolCallHistoryMessages` defaulted to 20, so a
  long tool-calling turn silently dropped the model's earliest steps — a 30+ step build (e.g. the
  benchmark castle, or a multi-file refactor) would forget the first ~15 things it did and repeat them.
  The default is now **0 = unlimited**: the **Programmer** role and the orchestrator keep full sight of
  everything they did in a turn. Conversation summarization + context-overflow retry still bound truly
  long sessions. Set a positive cap only to deliberately bound context growth.
- **Flexible tool-call roundtrip limits.** The roundtrip cap (LLM call + tool batch per iteration) is now
  configurable per agent and per task, not just globally:
  `new AgentBuilder("Builder").WithMaxToolCallRoundtrips(0)` removes the cap for a free-build agent;
  `WithMaxToolCallRoundtrips(5)` tightens a quiet NPC; `AiTaskRequest.MaxToolCallRoundtrips` overrides a
  single call. `0` = unlimited, `null` = inherit. Default raised **10 → 20**; built-in **Programmer** and **Creator**
  roles default to unlimited. When the cap is hit the warning explains how to raise or disable
  it. The global `CoreAISettingsAsset` value now also accepts **0 = unlimited** in the inspector.
- **Full-tier Lua: create & wire game objects.** Added `unity_add_component(id, type)` (reflection
  AddComponent for any Component type) and `unity_destroy(id)`. Coercion now also handles Rect, Bounds,
  Color32, all numeric widths, enum-by-number, and — most importantly — **Unity object references by
  instance id**, so a mod can assign a Material/Texture/Transform, not just set value types. Full Lua is
  now a complete game-authoring surface (create objects, add/configure/wire components, call methods, run
  `hooks_every` timers, react to events). 16 EditMode cases cover it.
- **`world_command` spawn accepts rotation + scale inline**, and the tool schema now documents it so the
  model can discover it. Unnamed spawns get a readable name (`cube_1`) instead of a GUID hash.
- **Benchmark.** Fixed the silent 10-roundtrip throttle that zeroed the castle score; soft 10-min suite
  budget that still writes the report on timeout (vs NUnit's hard abort); the model is told its time
  budget with a live countdown per spawn; hero image bakes tool-calls/spawns/gen-seconds/tokens/tok/s;
  a single source of difficulty (1–10) so the editor and history agree; honest throughput labeling (provider-call vs
  decode); a live TTFT-based decode tok/s test comparable to LM Studio.
- **Demos** reorganized: each demo's scripts moved into a `Scripts/` subfolder (GUIDs preserved). The
  FullAccess demo showcases `unity_list_members` + member coercion.

## 4.16.0 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.16.0**.

- **Spawn with rotation + scale in one call.** The `world_command` `spawn` action now accepts optional
  rotation (`fx/fy/fz` degrees) and uniform `scale`, so a model can place an object with the right
  orientation and size in a single tool call instead of three.
- **`component_command` tool** — add / remove / set / list Unity components through a curated, reflection-free
  catalog (rigidbody, colliders, light, audiosource, camera, renderers, particlesystem, …). Matching Lua
  bindings: `coreai_component_add/remove/set_number/set_bool/set_text/set_vector`.
- **Full-tier Lua UX** — `unity_list_members` discovery, rich Color/Vector/Quaternion coercion from Lua
  tables, and did-you-mean errors that list valid members, making Full reflection as convenient as the
  curated path.
- **G6 free-build is overridable** — ask for a city, a character, a spaceship, … via the benchmark window
  field or `COREAI_BENCHMARK_FREEBUILD_SUBJECT` / `COREAI_BENCHMARK_FREEBUILD_PROMPT`. Default stays the
  detailed castle.
- **Benchmark fixes** — decode tok/s now reports real throughput (`max(provider, tokenizer-estimate)` incl.
  tool-call JSON; was undercounting to ~0.3), RunId uses local time, a live preview camera shows the scene
  building in real time, and the tool-call roundtrip cap is configurable (`COREAI_BENCHMARK_ROUNDTRIPS`,
  default 40) so free-build scenes can emit 24+ spawns.
- **8-model G6 castle gallery** in the README, plus `AllowWorldPrimitives` settings toggle.

## 4.15.3 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.15.3**.

- **Castle = creative freedom.** G6 now asks for the most impressive castle the model can build within the
  coordinate bounds (no fixed blueprint), so the hero image reflects each model's own design.
- **G6 off by default** in the benchmark window (RUN tab toggle) — it is a bonus visual, not a scored core
  group. Enable it per run when you want a castle hero.

## 4.15.2 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.15.2**.

- **Scene/castle screenshots show the model name** as the headline (long ids wrap to two lines).
- **Castle hero blueprint.** The G6 prompt gives an explicit coordinate plan + higher output budget, so
  the castle reads as a real square castle (towers, walls, gate, keep, flags) across models.

## 4.15.1 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.15.1**.

- **Report uses averages.** Multi-repetition runs are aggregated per scenario by the **mean (average)**
  over repetitions (see the core 4.15.1 entry).
- **Castle runs once.** The G6 castle hero (`Repeatable = false`) always runs a single time, even when the
  suite is set to repeat every other scenario (e.g. reps = 3 for G1–G5, G6 once).
- **Window shortcuts.** The UITK benchmark window toolbar gains **Open folder** (reveals
  `TestResults/CoreAI/Benchmarks`) and **Open report** (opens the most recent `.md` report) buttons.

## 4.15.0 - 2026-06-30

Depends on **`com.neoxider.coreai` 4.15.0** (Game-Creation Benchmark reporting polish and audit fixes).

- **feat(benchmarks): G6 castle free-build hero.** The live benchmark now includes a free-form castle
  showcase scenario and embeds the resulting hero screenshot while preserving the model-authored layout.
- **Visual model reports.** Per-model cards show the dimension radar and role fitness bars; role-shaped
  scene screenshots now include ghost markers for expected objects the model missed.
- **Speed clarity.** Reports distinguish decode tok/s (time inside LLM calls, comparable to LM Studio) from
  effective tok/s for the whole agentic session, and show repetitions so median stability is visible.
- **Cross-model comparison.** The UITK benchmark window adds Run, History, **Models** (a sortable
  leaderboard ranked by score / speed / pass-rate / game-fit) and Compare tabs; the comparison flow builds a
  TerminalBench-style bar chart from per-model JSON, with default ranked ordering or a pinned-first mode for
  baseline-vs-candidate reviews.
- **LM Studio sweep workflow.** Multi-model sweeps can load/unload models with `lms`, run each benchmark
  model, and rebuild the comparison from the newest JSON reports.
- **Audit fixes.** Benchmark rendering and report generation fixed material/mesh leak risks and
  generation-time serialization gaps used by screenshots, model cards, and comparison output.

## 4.14.0 - 2026-06-29

Depends on **`com.neoxider.coreai` 4.14.0** (portable Game-Creation Benchmark scoring core).

- **feat(benchmarks): Game-Creation Benchmark.** New live PlayMode suite where a model builds a game by
  driving the real `execute_lua` and `world_command` tools, scored 0..100.
- **Scenario groups:** G1 build-a-game (world + Lua), G2 runtime mechanic authoring (pure Lua), G3
  reasoning and design (harder, no spoon-fed code), G4 playable game (the harness simulates a full
  playthrough through the model's rule slots and verifies the trajectory), and G5 strict
  instruction-following (subtractive scoring — prohibitions, exact counts, forbidden tools, tool budgets,
  ordering; violations detected deterministically from the tool-call trace and world commands).
- **Summary dimensions:** Tool correctness, Intent & sequence, Task completion, Determinism, Reasoning,
  and Instruction adherence.
- **Efficiency and reliability accounting:** token/time efficiency bonus for fewer tokens and less time (base score >=
  90, capped at 20), honest generation tokens/sec from completion tokens only,
  transient/crash retries, environment failures excluded from the model score, per-scenario timeouts, and
  per-scenario medians over repetitions.
- **Visual results:** world-building scenarios spawn real GameObjects and a screenshot of the built scene
  is captured and embedded in the report (and shown inline in the History window); skipped headlessly.
  Screenshots are limited to G1 build-a-game scenarios (where the scene is the deliverable). Each object is
  rendered by its ROLE (capsule = player, sphere = enemy, puck = coin, post = goal, etc.) so the scene reads
  like a real prototype, and status is shown per object: expected = role colour + ✓, unexpected/extra = red
  ✗, and objects the model never built appear as faint grey ghosts marked ✗ — so a weaker model's picture
  literally looks incomplete. Each image bakes a header (scenario, score and PASS/PARTIAL/FAIL verdict,
  tinted by outcome) and a 'what it checks' caption.
- **Model card (per-model comparison image):** after a run, a 1280×720 card is rendered — a 6-axis radar of
  the benchmark dimensions plus a game-fitness bar per role and the headline score. A strong model fills the
  hexagon; a weak one is small and dented on its weak axis, so two models' cards compare at a glance. Leads
  the Markdown report.
- **Game-fitness by role:** the report and the History window rate the model 0..10 for each game-dev role (NPC,
  Mechanic, Tool Operator, Programmer, Orchestrator, QA) with a verdict and a reason — the headline
  'usable for my game, and for which role' answer. Roles whose dimensions a partial run did not measure are
  shown as 'Not assessed' rather than over-rated, and the overall reflects agentic roles only.
- **Reports:** Markdown with an embedded SVG results card, scene screenshots, and full model session
  transcript, machine-readable JSON, rolling `INDEX.md`, and a cross-model comparison report.
- **Editor window:** **CoreAI > Benchmarks** adds Run and History tabs, live progress, per-run dimension
  breakdown, inline scene-screenshot thumbnails, open/delete actions, and model comparison.

## 4.13.0 - 2026-06-28

Depends on **`com.neoxider.coreai` 4.13.0** (parallel tool calls, XML tool-call parsing, real BPE tokens,
agent-authored skills).

- **feat(tools): parallel tool-call execution** + `CoreAISettingsAsset.MaxParallelToolCalls` ([Range 1–16],
  default 4). See the Core 4.13.0 entry for the ordering/serialization guarantees.
- **feat(tools): Hermes/Qwen-Agent XML tool-call parsing** — local GGUF models that emit
  `<tool_call><function=…>` text now have their calls executed (Core `LlmToolCallTextExtractor`).
- **feat(skills): agent-authored skills** — `manage_skills` + file-backed `FileSkillStore`
  (`Application.persistentDataPath/CoreAI/Skills`), versioned and surfaced into `read_skill`.
- **feat(context): real BPE token counting** (Core) with calibrating-estimator fallback; activate by adding
  tiktoken rank files (see `Docs/CONTEXT_MANAGEMENT_ROADMAP.md`).
- **test/infra: configurable live PlayMode provider** — point the suite at any OpenAI-compatible
  provider/model via env vars or a gitignored `coreai-live-tests.local.json` (see `Docs/RUNNING_LIVE_TESTS.md`).
- **test:** EditMode coverage for parallel batch execution (order, concurrency, mutating-tool serialization),
  XML extraction, BPE counter (encoding resolve + synthetic-ranks merge + estimator fallback), and skill
  authoring (create/update/delete/rehydrate/allowlist).

## 4.12.1 - 2026-06-28

Depends on **`com.neoxider.coreai` 4.12.1** (native-role memory-instruction fix).

- **fix(prompts): native tool-calling roles with the memory tool now get the memory instruction.**
  See the Core 4.12.1 entry — the guidance was gated behind the native early-return in
  `AiToolContractPromptFormatter`, so a role like Creator ignored "remember the …" tasks. Validated by the
  live multi-agent crafting workflow (`MultiAgentCraftingWorkflowPlayModeTests`): Creator now reliably
  persists the design summary. Lockstep version bump.

## 4.12.0 - 2026-06-28

Depends on **`com.neoxider.coreai` 4.12.0** (Lua mod versioning + runtime handler-error diagnostics).

- **feat(streaming): keep streaming live through tool calls (Kilo/Cline-style on-the-fly hold).** A
  tool-calling turn no longer stops token streaming. `MeaiLlmClient.CompleteStreamingAsync` now walks the
  accumulated text into prose segments (streamed live, token-by-token) and completed text-shaped tool-call
  JSON spans (hidden in place), holding only from the first still-incomplete `{`. Prose **after** a tool
  call's closing `}` resumes live in the same turn; only the tool-call JSON is ever hidden, never the
  surrounding prose/preamble. **No full-turn buffering is introduced** — the 4.10.4 regression (buffering all
  bound-tool turns, which killed token-by-token streaming, reverted in 4.10.5) is explicitly avoided. New
  internal helpers `GetHybridSafeSegments` / `GetHybridUnemittedSuffix` / `HybridProseSegment`.
- **feat(vision): host camera→model send path + capability gate.** New
  `CoreAiChatService.AskWithCameraAsync` / `CoreAi.AskWithCameraAsync` capture a camera as a `DataContent`
  and send it as a user `image_url` message (the provider-safe camera→model path). `CoreAi.RegisterCameraVisionTool`
  registers `capture_camera` on a vision role behind a gate; `AskWithImageFollowUpAsync` lifts a
  tool-result image into a follow-up user `image_url` message (OpenAI tool results cannot carry images).
  New `VisionCapability` + `CoreAISettingsAsset.VisionSupport` (`Auto`/`On`/`Off`) gate both the send path and
  tool registration so text-only models never receive an image part.
- **feat(lua): WebGL Lua IL2CPP/AOT hardening.** Lua already ran on WebGL behind
  `CoreAISettingsAsset.EnableLuaOnWebGl` (default on) with the Full `unity_*` tier disabled on web; this drop
  adds `link.xml` `preserve` entries for the six WebGL-active Lua binding types so the IL2CPP managed
  stripper cannot drop the reflection-invoked delegates.
- **test:** hybrid-segment streaming units, vision capability gate + tool-result image lift, Lua mod
  versioning / revert / runtime-error diagnostics, per-tick event dispatch cap, and a forbidden-Lua-API
  drift guard between the `execute_lua` contract and the Programmer prompt.

- **fix(webgl): non-streaming completions work alongside native SSE streaming.** When
  `WebGlNativeStreaming=true`, `MeaiLlmClient.CreateHttp` built a streaming-only
  `FetchSseOpenAiTransport` for *all* calls. Its `PostNonStreamingAsync` throws
  `"Use UnityWebRequestOpenAiTransport for non-streaming in WebGL."`, so every non-streaming agent (e.g.
  `TeacherLessonFeedback` hidden lesson feedback, structured-output analyzers) failed on WebGL
  with `BackendUnavailable` after retries — the per-mission teacher feedback never reached the host/DB.
  New `WebGlCompositeOpenAiTransport` routes SSE chat through the fetch bridge and non-streaming POSTs
  through `UnityWebRequestOpenAiTransport`, so both paths work in one player. The gateway already serves
  `stream:false` (non-streaming `POST /chat/completions`), so this is wiring-only.
  Test: `MeaiOpenAiWebGlTransportEditModeTests.GetResponseAsync_SseCapableTransport_StillServesNonStreamingCompletion`.

Depends on **`com.neoxider.coreai` 4.11.5**.

- **fix(chat): WebGL GPU-buffer backstop for oversized assistant messages.** A single very long message (a real incident
  leaked ~16 000 chars of model reasoning) rendered into one bubble overflows UI Toolkit's
  vertex/index buffer in WebGL (`GfxDevice::CopyBufferRanges: range reads out of bounds` →
  `memory access out of bounds` → app crash). New `CoreAiChatPanel.ClampAssistantForRender` hard-caps
  assistant text (`MaxAssistantRenderChars = 4000`, closes a dangling ``` fence), applied in `AddMessage`
  for the assistant branch. Render-only — the full message still lives in chat memory/history; only the
  drawn text is bounded. Pure string logic (no UITK API), so it holds on every supported Unity (6.0+).
  Tests: `CoreAiChatPanelRenderLimitTests` (EditMode). Hosts may still cap earlier (a consumer caps at its
  markdown render chokepoint); this is the package-level backstop for every consumer.
- **uGUI chat integration docs.** `README_CHAT.md` now documents the supported Canvas/uGUI path: reuse
  `CoreAiChatService` or the static `CoreAi` facade for chat logic while the host game owns its own
  `TMP_InputField` / `ScrollRect` / `Button` view.
- **Tool audit + `LLM_TOOLS.md`.** Audited every `ILlmTool`: no broken/orphaned tools remain. New
  `Assets/CoreAI/Docs/LLM_TOOLS.md` documents built-in tools vs **host-wired** tools (`world_command`,
  scene query, `capture_camera`, game config, inventory, compatibility) that are functional and tested
  but require game-specific context, so the host opts in via `AgentBuilder.WithTool(...)`.

## 4.11.3 - 2026-06-23

Depends on **`com.neoxider.coreai` 4.11.3**.

- **Agent Session Inspector history tab rendering.** The Saved detail tabs now keep independent scroll
  positions and clamp stale scroll offsets to the current panel height, so switching from a long
  Session/System view no longer leaves the History tab visually blank. `Copy history` continues to copy
  the same non-system history text.

## 4.11.2 - 2026-06-23

Depends on **`com.neoxider.coreai` 4.11.2**.

- **`CoreAi.InjectSkillIntoHistory(roleId, skill)`.** Force-inject a skill into an agent's history at any
  moment (preloads the `read_skill` payload) without running a model turn — the agent does not start
  answering, the skill is just there on its next turn. Resolves the memory store from the active scope and
  stores the row with the hidden `"tool"` role (model sees it, chat does not). New EditMode tests cover the
  injection, the hidden-row role, and invalid-input handling.

## 4.11.1 - 2026-06-23

Depends on **`com.neoxider.coreai` 4.11.1**.

- **Tool failures surfaced accurately (chat-gated).** A failed tool-only turn now resolves to
  `Tool call failed: <tool>: <reason>.` instead of `LLM request failed.` The chat panel still hides these
  `Tool call …` lifecycle lines (success and failure alike) when `ShowToolCallsInChat` is off, so a
  clean-chat setup is unchanged while the model always receives the full error.
- **Docs + tests.** `TOOL_CALL_SPEC.md` documents the `[ToolCall] … status=OK|FAIL … result=…` debug log
  and the logging flags. New `ToolExecutionPolicy` EditMode tests verify the debug line records FAIL status
  and the result detail (and OK on success).

## 4.11.0 - 2026-06-23

Depends on **`com.neoxider.coreai` 4.11.0**.

- **Agent Session Inspector "Live turn" view.** New `Saved | Live turn` toggle in the **CoreAI > Agent Session
  Inspector** window. *Saved* keeps the existing persisted-snapshot behavior. *Live turn* reads the latest turn trace
  from the running container (`IAgentTurnTraceReader`) and renders
  the composed user prompt, each tool call (name, status, duration, source, result), the assistant text,
  and the turn status/timing — including mid-turn and failed turns that never reach persisted chat history.
  When no readable trace sink is registered (the default `NullAgentTurnTraceSink`), the view explains how
  to opt in; when none is recorded yet, it shows a clear "No turn recorded yet" message.
- EditMode coverage for `InMemoryAgentTurnTraceSink` latest-per-role retention and live-turn fields.

## 4.10.5 - 2026-06-22

Depends on **`com.neoxider.coreai` 4.10.5**.

- Restore live token streaming for tool-declared turns (4.10.4 buffered them and lost streaming).
  Keep the failed-tool status suppression.

## 4.10.4 - 2026-06-21

Depends on **`com.neoxider.coreai` 4.10.4**.

- **Streaming chat hides tool-turn preambles.** `MeaiLlmClient` now buffers bound-tool streaming iterations
  until it knows whether the model actually called a tool. Native and text-extracted tool turns still add
  pre-tool prose to the assistant message history for model context, but no longer yield that prose into the
  visible chat bubble before tool execution.

## 4.10.3 - 2026-06-21

Adversarial module audit fixes (Unity layer). Confirmed by two independent passes (find + verify).

- **Memory rollback + prompt-cache restored (HIGH).** `FileAgentMemoryStore` dropped
  `AgentMemoryState.Versions`, `SystemPromptMemorySnapshot/Version`, and `MaxMemoryVersions` on every
  save (the persisted DTO had no fields for them), so the documented `ListVersions`/`Revert` rollback
  always failed and the stable-prefix `## Memory (updates)` tail optimization never engaged across
  requests. These fields are now round-tripped (versions serialized via `JsonConvert`).
- **`coreai_world_grid` DoS fixed (HIGH).** The cell-count guard computed `xCount * zCount` in `int`,
  which overflowed to a small value (e.g. `2^16 * 2^16` wraps to 0) and slipped past the `MaxBatchSize`
  cap, then ran a multi-billion-iteration CLR loop the Lua instruction limiter cannot interrupt. The
  product is now computed in `long` and rejected before any allocation.
- **`load_scene` honours the scene whitelist on every path.** The native `world_command load_scene` tool
  bypassed the `allowedLuaScenes` whitelist that the Lua binding enforced. Validation now lives in
  `CoreAiWorldCommandExecutor`, so both the native tool and the Lua binding honour it.
- **Lua mod persistence on WebGL.** `FileLuaModSourceStore` and `FileLuaModStore` now flush IDBFS
  (`CoreAi_PersistFsSync`) after writes, so saved mod packages/source/key-values survive a WebGL tab
  reload instead of being lost.
- **`LlmAuthExpired` event delivered.** The MessagePipe broker for `LlmAuthExpired` (published by
  `RefreshOnUnauthorizedDecorator` on a failed auth refresh) is now registered in `CoreServicesInstaller`
  and `GlobalMessagePipeMinimalBootstrap`; previously `GetPublisher` threw and the re-login event was
  silently swallowed.
- **Full-tier Lua fail-open is no longer silent.** `CoreAiFullUnityLuaRuntimeBindings` logs a warning
  when Full reflection runs with no blacklist policy (allow-all).
- **Leak/cleanup fixes.** The auto-created `CoreAiPrefabRegistryAsset` ScriptableObject is now destroyed
  on scope teardown (was leaked per container build), and `FileTokenCalibrationStore` deletes its temp
  file when the atomic swap throws (matching the other file stores).

## 4.10.2 - 2026-06-21

- **Chat UI hides internal tool notifications.** `CoreAiChatPanel` now skips persisted `tool`/`system`
  rows in the normal chat transcript and hides assistant fallback lifecycle strings such as
  `Tool call completed: ...` unless tool-call diagnostics are explicitly enabled, while preserving
  normal user and assistant prose.

## 4.10.1 - 2026-06-20

- **Unity 6.5 compile fix (CS0619).** Unity 6.5 marked BOTH the `EntityId -> int` implicit cast and
  `Object.GetInstanceID()` as obsolete ERRORS. `GetObjectId()` in `SceneLlmTool` and
  `CoreAiFullUnityLuaRuntimeBindings` now use `obj.GetEntityId().GetHashCode()` — a stable, session-unique
  int for the in-session object lookups these ids feed — without any obsolete API.

## 4.10.0 - 2026-06-20

Depends on **`com.neoxider.coreai` 4.10.0**.

- **Camera vision tool fixed end-to-end.** `CameraLlmTool` previously only returned a base64 string the
  model could not see. Capture is now a reusable `CameraLlmTool.CaptureCameraJpeg(...)` (offscreen render
  → JPEG, resolution clamped, render state restored) plus `CaptureCameraImageContent(...)` that returns a
  MEAI `DataContent` (`image/jpeg`). Attached to a user message, it flows through the core's new
  `image_url` serialization so a vision-capable model receives the frame. Tests:
  `CameraLlmToolPlayModeTests` (valid JPEG render) + `MeaiOpenAiVisionEditModeTests` (image serialization).
- **Persistent file-backed Lua mod packages.** Mods are now durable and shareable through the portable
  `ILuaModSourceStore`. A `FileLuaModSourceStore` persists each mod's source plus its `LuaModManifest`
  (`id`, `name`, `description`, `version`, `author`, `capabilities`, `active`, `entry`) under
  `persistentDataPath/CoreAI/Mods/<id>/` as `manifest.json` + `main.lua`. This is separate from the
  per-mod `store_set`/`store_get` key/value store; the source store persists the mod itself. Without a
  wired store the runtime falls back to the in-memory `NullLuaModSourceStore` (previous behavior).
- **`manage_mods` auto-persists and survives restart.** Loading or reloading a mod through chat now
  auto-saves it; `unload` marks the stored package dormant instead of deleting it. On startup
  `LuaModRuntime.RehydrateFromStore(hostGrant)` re-loads every active stored mod, so a mod created in
  chat is back the next time you press Play. The `manage_mods` tool adds `export`, `import`, and
  `forget` actions alongside `load`, `reload`, `unload`, `list`, and `get_source`.
- **Export / import / forget to move mods between players.** `export` returns a self-contained
  `{"manifest":{...},"source":"..."}` bundle that another player can `import`; a mod folder can also be
  copied directly between `persistentDataPath/CoreAI/Mods/<id>/` paths. `forget` permanently removes a
  stored package.
- **Full OFF by default for persisted/shared mods.** Rehydrate and import intersect the mod's requested
  capabilities with the host grant and strip `Full` unless the host explicitly opts in, so a persisted,
  imported, or copied mod can never silently gain reflection (`unity_*`) access. Capability parsing is
  fail-closed.
- **First-class `.lua` TextAssets.** New `LuaScriptedImporter` imports any `*.lua` file as a
  `TextAsset`, so mods can be authored with a real `.lua` extension (editor recognition, drag-and-drop)
  instead of the `.lua.txt` workaround; `asset.text` returns the source. Text-only, no MoonSharp
  dependency, works in no-Lua builds.
- **Docs and demos.** Added `Assets/CoreAI/Docs/FIRST_MOD.md` ("Your first Lua mod in 5 minutes"),
  linked from `DOCS_INDEX.md`; `LUA_GAME_API.md` gains a Persistence & Sharing section and
  `LUA_ACCESS_MODES.md` notes the non-Full default. Ships a no-LLM Full-mode mod demo plus example
  `.lua` mods. Marked the reusable file-backed Lua mod packages item done in `BACKLOG.md`.

## 4.9.0 - 2026-06-20

- **Full Lua fix on Unity 6000.3+.** `CoreAiFullUnityLuaRuntimeBindings.Resolve` resolved object ids
  via `Resources.InstanceIDToObject`, but `GetObjectId` hands out `GetEntityId().GetHashCode()` on
  Unity 6000.3+ — a different id scheme — so every `unity_*` call that round-trips an id (`unity_get_position`,
  `unity_set_position`, `unity_get_member`, `unity_call`, describe/hierarchy) failed with
  "object id … not found" in Edit mode. `Resolve` now matches by the same `GetObjectId` scheme, fixing
  it across Unity versions and in both Edit and Play mode (verified: EditMode `CoreAI.Tests` 1168/1168).
- **WebGL Lua opt-in (Unity).** `CoreAISettingsAsset.EnableLuaOnWebGl` inspector flag (**on by default**
  for new assets) wires `SecureLuaEnvironment.WebGlLuaOptIn` at bootstrap; `CoreAILifetimeScope`
  force-disables the Full `unity_*` reflection tier on the WebGL player. `Assets/link.xml` preserves
  `MoonSharp.Interpreter` against IL2CPP stripping. New `WebGlLuaSelfTest` demo component runs the
  sandbox self-test in a build.
- **Audit hardening (Unity).** Full-tier `unity_*` object ids now use the stable entity-id value instead
  of `GetEntityId().GetHashCode()` (eliminates hash-collision → wrong-object mutations); overloaded-member
  reflection (`unity_call` / member access) raises a clear `ScriptRuntimeException` instead of a raw
  `AmbiguousMatchException`. Added EditMode/PlayMode coverage: mod global event budget, `WaitLlmTool`
  clamping, SSE split-arg / parallel-index / malformed `tool_calls`, trim-pair history, and a PlayMode
  `unity_find`/`unity_set_position` mutation test. Verified: EditMode `CoreAI.Tests` 1180/1180,
  PlayMode `FastNoLlm` 43/43.

## 4.8.2 - 2026-06-19

- **World-space chat auto-focus opt-out.** `CoreAiChatPanel` now exposes
  `protected virtual bool AutoFocusInputFieldEnabled => true;`, checked inside `FocusInputField()`. Subclasses used in
  world-space / gaze scenes can override it to `false` to suppress automatic keyboard-focus stealing after a message is
  sent, after each AI turn, and when the panel is expanded — default screen-space behaviour is unchanged.

## 4.8.1 - 2026-06-19

- **Unity 6.5 PanelRenderer chat host.** `CoreAiChatPanel` now uses `PanelRenderer.RegisterUIReloadCallback`
  on Unity 6.5+ so host projects can migrate runtime UI Toolkit chat panels away from `UIDocument`.
- **Unity 6.3 compatibility preserved.** `PanelRenderer` references are compiled only for
  `UNITY_6000_5_OR_NEWER`; older Unity 6.x projects continue to compile and run through the existing
  `UIDocument.rootVisualElement` initialization path.

## 4.8.0 - 2026-06-18

- **Chat config text overrides.** `CoreAiChatConfig` now exposes Inspector/runtime overrides for the chat panel's
  send/stop/clear/collapse/open labels and tooltips, including the default `>` send button text.
- **Chat panel copy mapping.** `CoreAiChatPanel` applies the new text overrides from assets or runtime options while
  preserving defaults for older `ICoreAiChatOptions` implementations; EditMode coverage verifies defaults,
  round-tripping, and custom send/stop labels.

## 4.7.0 - 2026-06-18

- **Skill authoring updates.** `SkillSetAsset.ApplyDefinition(...)` lets editor/bootstrap code create or update
  designer-authored skill assets from portable `SkillSetDefinition` snapshots without private-field reflection.
- **Skill proxy regression coverage.** EditMode tests now cover skill actions returning explicit success, direct
  `IJsonInvocableLlmTool` invocation through `call_skill_tool`, skill-only agent validation, and
  `SkillSetAsset` create/update mapping.

## 4.6.2 - 2026-06-18

- **Agent Session Inspector scope selection.** In Play Mode the editor window now prefers the live scope with the
  richest role set, so game child scopes such as a consumer's `GameLifetimeScope` expose project agents and tools
  instead of falling back to the parent CoreAI scope.

## 4.6.1 - 2026-06-18

- **NoLua compile fix.** `IFullLuaAccessBlacklistPolicy` is now available outside the Lua/MoonSharp compile guards,
  so `WorldCommandsInstaller.RegisterWorldCommands(...)` keeps a stable public signature and projects with
  `COREAI_NO_LUA` compile without requiring Lua-only runtime bindings.

## 4.6.0 - 2026-06-18

- **OpenAI-compatible system-tail safety.** Non-leading system-role context messages are converted into
  provider-safe context text before the OpenAI-compatible payload is sent, while the stable first system prompt
  remains cacheable.
- **World audio tool contract.** `world_command play_sound` now requires both `targetName` and clip name (`stringValue`)
  and preserves the requested volume in the emitted world-command envelope; EditMode tests cover
  success and missing-argument errors for audio commands.
- **Scenario test decomposition.** Added targeted merchant economy tests for insufficient-gold no-mutation and
  discount-enabled purchase, plus a separate repeat-ingredients crafting determinism probe so long live-model
  scenarios are easier to diagnose.
- **Agent Session Inspector split views.** The editor window can copy/view the full session, system prompt, or
  history without system messages separately, and Play Mode role discovery refreshes manifest-defined custom roles
  such as `Teacher`.
- **Audit cleanup and backlog split.** Removed tracked audit documents, replaced Lua access-mode references with
  `LUA_ACCESS_MODES.md`, added `BACKLOG.md` for non-MVP future work, and updated release/funding metadata.

## 4.5.0 - 2026-06-18

- **Repository line-ending normalization.** Added Unity-friendly `.gitattributes` coverage plus an EditMode guard
  test so Unity/source text and binary asset classifications stay stable across contributors.
- **Streaming context-overflow recovery.** Added EditMode coverage for streaming context overflow: two retryable
  `ContextLengthExceeded` terminal chunks are hidden from callers while the orchestrator rebuilds with tighter
  `ContextRetryLevel` budgets and then streams the successful response.
- **Tail placement is mandatory.** The old `CoreAISettingsAsset` prefix-placement toggle and Inspector field were
  removed: summaries, world-state, and memory updates stay out of the stable system prefix until compaction or
  context-overflow retry creates a natural cache boundary.
- **Persistent token calibration store.** `CoreAILifetimeScope` registers `FileTokenCalibrationStore` on non-WebGL
  targets and keys calibration by the active model name.
- **Memory/read, wait, and tool-result tests.** EditMode coverage now includes `memory action=read`, the portable
  `wait` tool, tool-result call-id pairing, memory tail consolidation on summarization, and consolidation on
  context-overflow retry.
- **Empty tool-result normalization.** Tests cover the execution-policy guard that turns `null` tool output into
  an explicit payload while preserving the original call id.
- **Full Lua blacklist hook.** `WorldCommandsInstaller.RegisterWorldCommands(...)` can pass an
  `IFullLuaAccessBlacklistPolicy` into Full Lua reflection bindings; tests cover denied members and component types.
- **Lua mod events through MessagePipe.** Unity composition registers and publishes `LuaModEventEmitted`, making
  persistent mod events visible to MessagePipe subscribers in the same way LLM/tool diagnostics are.

## 4.4.0 - 2026-06-15

> Context management overhaul (Claude Code / Cline / Kilo-grade) + tool-call/memory/Lua fixes. Depends on
> `com.neoxider.coreai` 4.4.0. See entries below.

- GameMaster Lua mechanics test now advertises the logic_* slot API, matching the crafting test.
- **Agent memory clear regression fix.** The memory tool `clear` action now removes the role key instead of saving an
  empty versioned row.
- **Tool result memory defaults.** Built-in `Programmer` and `CoreMechanicAI` now default to full tool-result retention;
  other built-in roles keep compact summaries.
- **Prompt-cache usage verification.** CoreAI Unity now reads provider cache read/write token counts from
  MEAI `UsageDetails.AdditionalCounts` in both non-streaming and streaming paths, publishes them through
  `LlmUsageReported`, and documents that the current OpenAI/DeepSeek-compatible backend auto-caches a stable
  prefix without explicit `cache_control` markers.
- **Compaction by threshold.** `CoreAISettingsAsset` now exposes **Compaction trigger ratio** (default `0.8`)
  under Chat history summarization. Below `historyBudget * ratio`, CoreAI keeps all history verbatim and
  does not rewrite the stored rolling summary; `0`/invalid values fall back to the CoreAI default threshold.
- **Deterministic provider tool ordering.** MEAI native tool arrays now use the shared CoreAI
  ordinal-by-name tool order, matching the text-shaped tool contract order so identical role/tool inputs
  do not churn provider prompt-cache prefixes.
- **Dynamic world-state observation placement.** Tail placement now keeps per-role runtime/world-state context out
  of the stable system prefix by appending a final system-role `## World State` chat-history message after recent
  turns; the old flag-off system-prefix behavior was removed in 4.5.0.
- **Context editing before compaction.** Unity settings now expose `EnableContextPruning` (default on)
  and `MaxRetainedToolResultMessages` (default `3`). CoreAI prunes only the in-memory prompt history copy
  before summarization, dropping stale cross-turn `## Tool Results` observations while leaving stored chat
  history intact.
- **Emergency context-overflow recovery.** CoreAI Unity exposes `MaxContextOverflowRetries` on
  `CoreAISettingsAsset` (default `3`, `0` disables). The orchestrator now retries bounded
  context-length-overflow failures across multiple `ContextRetryLevel` passes, with each pass using the
  portable `0.75^level` history-budget rule.
- **Token accounting calibration.** CoreAI Unity now registers the portable `CalibratingTokenEstimator` as
  the shared pre-flight token estimator, exposes `EnableTokenCalibration` on `CoreAISettingsAsset` (default
  true), and reports the current estimate scale in Agent Session Inspector diagnostics.
- **Tool result memory policy.** Core chat history can now persist executed tool results per role (`None`, `ErrorsOnly`,
  `CompactSummary`, `Full`) with default compact summaries, intra-turn
  de-duplication, and provider-safe replay as user observations.
- **Context prefix stability flag.** `CoreAISettingsAsset` gained an opt-in cache-stability setting, letting
  `## Conversation Summary` travel as the first system-role chat-history message before recent verbatim turns.
  That toggle was later removed when tail placement became mandatory.
- **Agent Session Inspector JSON export.** Added a `Copy JSON` button that copies the full inspected
  `AgentSessionSnapshot` as indented JSON.
- **Default context window raised to 128K.** Unity settings assets, route profiles, and routing
  fallbacks now inherit the shared `131072` token default instead of `8192`; per-role
  `ContextTokens` defaults to `0`, meaning inherit the global `ICoreAISettings.ContextWindowTokens`
  unless a single role explicitly overrides it.
- **Agent Session Inspector works in Edit Mode.** When no live VContainer scope is available, the editor window reads
  the active scene's serialized `CoreAILifetimeScope`, prompt/settings assets, and persistent CoreAI memory read-only,
  then labels the snapshot source as `edit-mode (serialized scene)`.
- **Agent memory granular edits and versions.** `MemoryTool` now supports `str_replace`, `insert`,
  `delete`, and `rename` alongside existing `write` / `append` / `clear`, with bounded mutation
  snapshots on `AgentMemoryState` and store extension APIs for version listing and rollback. Runtime
  chat history now defaults on for built-in and builder-created roles (30-message cap, persistence
  still opt-in).
- **Version bump to 4.3.0** (`com.neoxider.coreai` + `com.neoxider.coreaiunity`).
- **Context management roadmap documented.** New `Assets/CoreAiUnity/Docs/CONTEXT_MANAGEMENT_ROADMAP.md`
  fixes the target design for Claude Code / Cline / Kilo-grade history handling: stable cacheable prefix +
  verbatim recent turns, threshold-based compaction (not per-turn re-summarization), a per-role
  `ToolResultMemoryPolicy`, token budgeting calibrated from real API `usage`, an emergency overflow fallback,
  and persistent cross-session agent memory. Tracked in root `TODO.md` → *Context management overhaul*. Design
  only in this release — implementation lands in follow-up tasks.
- **Reasoning-model HTTP controls and diagnostics.** `CoreAISettingsAsset` and
  `OpenAiHttpLlmSettings` now expose a tri-state **Reasoning Mode** for OpenAI-compatible backends:
  **Provider Default** sends no thinking controls, while **Disabled** / **Enabled** send compatible
  `enable_thinking` / `chat_template_kwargs.enable_thinking` request fields. The
  `OpenAiChatLlmClient(CoreAISettingsAsset)` adapter now forwards the same reasoning and extra-body
  settings used by lower-level HTTP clients, so PlayMode factory clients and demos do not silently
  fall back to provider defaults. The real-model chat streaming test now reports
  empty/reasoning-only output distinctly. Live-model PlayMode waits now use a consistent 120s budget
  for medium prompts and 240s for complex tool/crafting/benchmark turns, and the local qwen settings
  asset uses a 240s HTTP/LLM timeout with 128k context and 20k output tokens. Streaming think-block
  filtering now handles OpenAI-compatible reasoning output that arrives without an opening
  `<think>` tag but includes an orphan `</think>` before the visible answer. Crafting-memory /
  scenario tests no longer retry with exact Lua, tool payloads, or response text that helps the
  model pass. The ChatService all-modes integration test now treats the full mode-swap sequence as a
  complex scenario, the Lua runtime modification test validates the real `logic_define` rule-slot
  contract instead of a stale global-function assumption, and the merchant negotiation scenario now
  requires a real Iron Sword discount because the player budget is below the item price. The real
  chat streaming stop test now uses the complex first-token budget and stops an active turn before
  failing, crafting-name extraction covers escaped `execute_lua` tool arguments, and the duplicate
  same-ingredients TwoCrafts live-model probe is now explicit/targeted so the mandatory full suite
  keeps the stronger ThreeCrafts coverage without repeating the same expensive LLM path. The merchant
  negotiation prompt now states the player's purchase goal clearly without prescribing tool names or
  arguments, and the long full-negotiation scenario is explicit/targeted instead of a mandatory
  full-suite gate for slow local reasoning models. Shared PlayMode task waits can now cancel the
  test-owned LLM request on timeout so one timed-out turn does not keep the local backend busy for
  following tests; the two-phase full-pipeline memory read/write probe now uses the 240s complex
  turn budget. Targeted crafting regression coverage now handles `CreateItem("weapon", "Name")`
  Lua payloads and `item_name` assignments without treating escaped newline fragments such as
  `nlocal` as item names. The LLMUnity crafting harness now reports failed `execute_lua` records
  with arguments/result/error instead of downgrading them to inconclusive. The LLMUnity crafting
  harness also exposes the generic `logic_define` / `logic_reset` / `logic_list` APIs advertised by
  `execute_lua`, requires every craft to produce an extractable item name from the completed
  `execute_lua` arguments rather than accepting memory/prose-only output, canonicalizes verified
  craft memory between turns so model prose cannot pollute later prompts, and bounds each live craft
  response to 2048 tokens. The historical LLMUnity/backend-parity ThreeCrafts probe is explicit
  targeted; the mandatory full suite keeps `CraftingMemoryOpenAi_ThreeCrafts_AllUnique` as the
  representative Lua-backed ThreeCrafts gate. The shorter Creator/CoreMechanic multi-agent duplicate
  is now explicit/targeted because the full Creator/CoreMechanic/Programmer workflow is the
  mandatory representative scenario. The `AllToolCalls` memory test now uses required memory-tool
  mode as a narrow tool-binding mechanics check; autonomous memory-tool selection remains covered by
  the dedicated AgentMemory and resilience PlayMode tests. The AINpc tools/chat test now bounds its
  live response and cancels the active request on timeout. The SkillSet benchmark now treats
  with-skill and direct-tools timeouts symmetrically as benchmark data and cancels the active request
  on either path. The unknown-tool repair PlayMode test now uses a multi-turn timeout budget and
  cancels the active streaming request, matching its scripted failure plus real-model correction
  flow. The explicit merchant
  negotiation scenario cancels the active turn on timeout and bounds each live step response to 2048
  tokens so a failed or overly long negotiation cannot poison later targeted runs.
- **Crafting PlayMode scope and extraction cleanup.** `ThreeCrafts_AllUnique` now verifies exactly
  three unique Lua-backed crafts; the previous fourth repeat/determinism turn is tracked separately
  so it cannot hide a long LLM call inside a uniqueness test. The crafting name extractor now
  prefers actual crafted item names over ingredient `name` fields and has regression coverage for
  the material-name false positive.
- **Test integrity rule.** The Unity architecture docs and PlayMode test README now define the
  project-wide testing standard: tests must validate behaviour without answer-shaped prompt hints;
  exact payloads are reserved for parser, serializer, migration, repair, or deterministic fixtures.
- **FullAccess demo smoke coverage.** Added a PlayMode scene-smoke for
  `FullAccessDemo.unity` that loads the demo, verifies Full Lua is enabled with private reflection
  disabled, confirms the `TargetCube` bootstrap, and checks prompt buttons reserve enough room for
  the chat panel. Prompt buttons now reserve a wider chat area by default so manual Full Lua demo
  checks do not overlap the chat input.
- **Batch test runner for targeted verification.** Added `CoreAiBatchTestRunner` so CI/agents can run
  exact EditMode or PlayMode test names through `-executeMethod` and still get NUnit XML when Unity's
  built-in `-runTests` path is unavailable in a local editor session.
- **LiveMechanicsModsChatDemo scene validation.** Added EditMode coverage that opens the demo scene
  and verifies the auto-repair bridge, persistence panel, prompt buttons and user-facing prompt text.
- **Full Lua mods-demo prompt and autoload hardening.** The resource-backed Programmer prompt now
  includes the Full Lua diagnostic workflow, warns against invented APIs such as `print()` /
  `GameObject.Find`, and both mods demos opt in to Full Lua scene APIs. The mods-chat persistence
  controller now ignores transient validation ids such as `auto_repair_smoke` so smoke-test mods do
  not autoload in playable demo sessions.
- **Lua mod report logging control.** Persistent mod `report()` output is now muted by default and
  can be toggled per active mod in the F9 mod manager. The mods demo also registers a visible
  `enemy.basic` prefab for `coreai_world_spawn`, and Programmer guidance now steers visible scene
  edits through real `coreai_world_*` commands instead of invented `game.*` APIs.
- **Non-Full Lua transform commands.** `WorldEdit` Lua now includes `coreai_world_rotate` and
  `coreai_world_set_transform`, so spawn/delete/hierarchy/transform control does not require Full
  mode.
- **Active Lua mod auto-repair.** `LuaModRuntime` now surfaces runtime hook/timer failures through
  `ModHandlerErrored`, and `CoreAiLuaModAutoRepair` bridges those failures into the existing
  Programmer Lua repair flow with the broken source, runtime error, and saved version key. The
  `LiveMechanicsModsChatDemo` F9 panel shows the current auto-repair status.
- **Demo panels reworked into two independent draggable windows.** The mod manager
  (`LiveMechanicsModsChatPersistenceController`) is now a draggable `GUILayout.Window` toggled with **F9**, showing an
  `active N / inactive N` summary in its title and per-mod `[ACTIVE]` / `[ inactive ]` badges so it is obvious which
  mods are loaded. **F10** is reserved for the draggable Token Budget / usage overlay (`CoreAiTokenBudgetOverlay`) —
  model, token counts and estimated session cost — which was restored to F10 after the mod manager had taken it over.
- **Prompt buttons moved out of the way.** `ChatPromptButtonsController` is now bottom-anchored next to the chat panel
  (with a configurable `chatReserveWidth`) so it no longer overlaps the usage overlay or the mod manager.
- **TMP-safe demo strings.** Decorative glyphs that the default TMP/WebGL font (LiberationSans SDF) renders as missing
  boxes were replaced with ASCII in demo UI strings; prompt-context ellipses used in LLM budget math were left
  untouched.
- **English-only demo docs.** Remaining Russian text in demo READMEs and `Assets/CoreAI/Docs` /
  `Assets/CoreAiUnity/Docs` was translated to English; the `_RU` doc mirrors were removed.
- Fixed a `CS0308` compile error in `ModdableUnitsDemoController` by importing `VContainer` for the generic
  `Container.Resolve<LuaModRuntime>()` call.

## [4.2.0] - 2026-06-13

Depends on **`com.neoxider.coreai` 4.2.0**.

- Added `Assets/CoreAI.Demos/ModdableUnits/ModdableUnitsDemo.unity`: a mod-driven game where chat-authored Lua mods
  create entirely new content. `UnitForgeLuaBindings` exposes `forge_define`/`forge_spawn`/`forge_count`/`forge_clear`/
  `forge_reset` (WorldEdit tier, via `GameLuaBindingsExtensibility`); the host runs a small auto-battle and emits
  `unit_spawned`/`unit_died`/`team_wiped` events back to mods. The bindings use only plain CLR types so the demo
  assembly never hard-references the optional MoonSharp package.
- Added `Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity`: the previously controller-only Full demo now ships a
  runnable scene with Full Lua access enabled and prompt buttons that move/grow/inspect an auto-created `TargetCube`.
- **Full Lua private access opt-in.** `CoreAILifetimeScope` gains `enableFullLuaPrivateAccess` (default off), wired
  through `WorldCommandsInstaller.RegisterWorldCommands` to `CoreAiFullUnityLuaRuntimeBindings`. Full reflection is
  public-members-only unless this is enabled.
- **Full Lua scene tools.** Full-tier Lua now has GameObject discovery and hierarchy helpers: `unity_list_objects`,
  `unity_find_all`, `unity_find_by_tag`, `unity_find_by_component`, `unity_describe_object`, `unity_get_transform`,
  `unity_set_rotation_euler`, `unity_set_scale`, `unity_parent`, and `unity_get_children`. Programmer keeps direct
  `execute_lua` / `manage_mods` tools, with a Full Lua Mode instruction instead of a runtime `SkillSet` proxy. When Full
  is enabled on the host, `manage_mods` now grants loaded mods the same Full tier so persistent mods can use `unity_*`
  APIs after a diagnostic one-shot script.
- Added EditMode coverage for the public-only default vs non-public opt-in, plus a Full-tier PlayMode test
  (`unity_find` + `unity_set_position` on a live scene object).
- **New editor tool `CoreAI → Setup → Modules` (`CoreAIModuleManager`):** enable/disable/update the optional MoonSharp
  (Lua) and LLMUnity packages, soft-disable Lua via `COREAI_NO_LUA`, and report effective module status — installs
  missing packages and bumps installed ones to the latest branch tip via UPM.
- Added `Assets/CoreAiUnity/Docs/OPTIONAL_MODULES.md` documenting the optional-module defines, the editor tool, and CI
  parity with the `no-lua` matrix; linked from `DOCS_INDEX.md`.
- **Docs are now English-only.** Removed the Russian `README_RU.md` mirror and the Russian language switcher from the
  READMEs; documentation is maintained in English.

## [4.1.0] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.1.0**.

- Added `WaveAutoBattlerModsDemo.unity`: a hero-vs-waves auto-battler where waves scale upward, the hero levels up, and
  Lua mods can change real combat slots (`hero_damage`, `hero_regen`, `enemy_count`, `enemy_hp`, `enemy_damage`,
  `wave_reward`) and react to battle events.
- Upgraded `LiveMechanicsModsChatPersistenceController` into an F10-style mod manager: active mods, saved/unloaded mods,
  metadata display from Lua comments (`-- name:` / `-- description:`), deactivate with `X`, activate saved mods, and
  forget saved sources.
- Added `ChatPromptButtonsController` and prompt buttons to both LiveMechanics mods and Wave Auto-Battler scenes so
  users can insert ready prompts for creating and modifying mods.
- `manage_mods unload` in demo scenes now behaves like deactivation: the source remains in the saved/unloaded list and
  can be activated again from the panel.

## [4.0.8] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.8**.

- Added `Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity`, a copy of LiveMechanics focused on
  chat-driven `manage_mods` workflows.
- Added `LiveMechanicsModsChatPersistenceController`, a scene-level host policy that persists successful Lua mod `load`/
  `reload` sources and removes them from autoload on `unload`.
- The new mods-chat scene autoloads saved mod sources on the next scene start after the base LiveMechanics slots are
  declared, so mods can safely call `logic_define`.
- Demo docs now distinguish the generic LiveMechanics rule-edit scene from the mods-chat copy where loaded mod sources
  are saved and restored.

## [4.0.7] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.7**.

- LiveMechanics now persists successful `execute_lua` rule-slot edits that touch its known slots (`damage_formula`,
  `attack_interval`, `loot_formula`, `boss_reward`) through `ILuaScriptVersionStore` and reapplies the saved Lua on
  scene start.
- `GameLuaToolExecutor` now raises a successful-code notification so scene demos can persist scene-specific Lua policy
  without making the generic executor own scene state.
- Docs clarify the current Lua mod persistence boundary: `store_set` / `store_get` data is file-backed, while loaded mod
  source/autoload is still explicit host policy rather than automatic `LuaModRuntime` behavior.

## [4.0.6] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.4**.

- LiveMechanics chat guidance now steers local Programmer models toward
  `logic_define('loot_formula', function(...) return 1000 end)` for boss reward edits instead of hallucinated
  `create_item()` calls.
- LiveMechanics now also declares a `boss_reward` Lua logic-slot alias and uses it as a fallback for boss loot, matching
  the natural slot name small models often infer from player wording like "boss reward".
- `manage_mods` tool metadata now documents valid MoonSharp/Lua callback syntax so persistent mod retries do not repeat
  malformed `hooks_on('event') function() ... end` code.
- Added EditMode metadata coverage to keep generic `execute_lua` docs aligned with the scene-independent Lua rule-slot
  API.

## [4.0.5] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.3**.

- Demo/chat tool recovery now handles malformed `manage_mods` calls before MEAI invocation. Missing required arguments
  such as `action` are returned to the model as schema-aware tool failures, enabling the configured Programmer retry
  loop to repair the call instead of repeatedly surfacing
  `The arguments dictionary is missing a value for the required parameter 'action'`.
- Added EditMode coverage for required tool-argument validation and schema repair feedback.

## [4.0.4] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.2**.

- Fixed a full PlayMode-suite-only `UnityMainThreadLlmAsyncMarshaler` regression where the Editor play-state mirror
  could keep a stale thread id and run Unity tool bodies inline on a ThreadPool thread. The mirror now records UniTask's
  player-loop main thread id, and the PlayMode regression primes the mirror before switching to the ThreadPool.
- Hardened `MultiAgentCraftingWorkflowPlayModeTests`: if a local model completes the Programmer memory step but skips
  `execute_lua`, the scenario performs an exact `execute_lua` retry with `ForcedToolMode.RequireSpecific` before
  failing.

## [4.0.3] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.2**.

- Streaming tool-call recovery now feeds an explicit retry instruction back to the model when a tool call fails and the
  next model turn is empty/whitespace. This keeps `Programmer` in the correction loop for failed Lua/mod tool calls
  instead of ending the chat with only a fallback diagnostic.
- Added PlayMode coverage for the failed-tool -> empty-model-turn -> corrected-tool retry flow.

## [4.0.2] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.2**.

- Chat/PlayMode regression coverage added for `Programmer` tool-only failure turns. When `manage_mods` or another tool
  fails and the model returns only whitespace after the tool call, the chat now shows the real tool failure instead of
  the misleading structured-validation message `Response is empty or whitespace`.

## [4.0.1] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.1**.

- Chat panels using tool-oriented roles such as `Programmer` now keep short-term session context through the
  orchestrator when sending `SourceTag = "Chat"`. This fixes follow-up instructions like "answer in Russian" being
  dropped on the next turn, without enabling persisted chat history or LLM compaction for normal Programmer/Lua tasks.

## [4.0.0] - 2026-06-12

Depends on **`com.neoxider.coreai` 4.0.0**. Major Unity-layer release aligned with portable core Lua v4.

### Added

- **`CoreAiFullUnityLuaRuntimeBindings`** — Full-tier `unity_*` reflection APIs; wired through capability gating and
  `enableFullLuaAccess` on `CoreAILifetimeScope`.
- **`GameLuaToolExecutor`** — production `execute_lua` backend; Programmer role gets `execute_lua` + `manage_mods` via
  `WorldCommandsInstaller`.
- **`ICoreAiCustomWorldCommandHandler`** — extend `CoreAiWorldCommandExecutor` from game code.
- Demo scenes under **`Assets/CoreAI.Demos/`** (LuaMods, WorldCommands, Skills, LiveMechanics). FullAccess: bindings +
  README at this release; **`.unity` scene + PlayMode smoke completed later** (done).
- **`luaAllowedScenes`** whitelist on `CoreAILifetimeScope`.

### Changed / fixed

- **`set_color`** — `MaterialPropertyBlock` instead of `renderer.material` (perf leak fix).
- **`AggregatingGameLuaRuntimeBindings`** — capability-scoped registration incl. Full tier.
- Runtime logging: **`IGameLogger`** replaces direct `Debug.*` in chat/Lua/API paths.
- **`LuaModRuntime.Tick`** perf: reusable scratch list.
- Stream-gap diagnostics now log at warning level so the default `IGameLogger` filtering does not hide long streaming
  stalls.
- Lua callback exception expectations were aligned with MoonSharp script-error semantics after `LuaApiRegistry`
  normalized host validation failures.

See portable core **[CHANGELOG](../CoreAI/CHANGELOG.md)** and **`Docs/PERF_REVIEW_2026-06-12_RU.md`**.

## [3.2.0] - 2026-06-11

### Token budget on your own Canvas (UGUI)

- **`CoreAiTokenBudgetUiView`** — new component for game-styled UIs: instead of drawing anything, it periodically pushes
  formatted text through `UnityEvent<string>` outputs (`OnTokensTextChanged` / `OnCostTextChanged` /
  `OnLoadTextChanged`) that you bind in the inspector to your own `TMP_Text.text` / `Text.text` on any Canvas. State
  outputs `OnNearLimitChanged` (rate-limiter saturation, for alert colors) and `OnServiceAvailableChanged` (CoreAI scope
  found) fire on change. No hotkey, no IMGUI — show/hide with your own UI logic. `Source` / `Calculator` are exposed for
  fully code-driven UIs.
- **`TokenBudgetRuntimeSource`** — shared runtime data source (scope discovery, `LlmUsageReported` subscription,
  `TokenBudgetCalculator`) now backs both the IMGUI overlay and the UGUI view; text rendering moved to the core
  `TokenBudgetTextFormatter`.
- **`CoreAiTokenBudgetOverlay`** — hotkey can now be disabled by setting the toggle key to `None`; `ShowOverlay` /
  `ToggleKey` exposed as public properties for code control. Rendering unchanged.

### API design & CI

- Core `3.2.0` ships the typed `RoleId` struct, `AskWithCallback` (callback `Ask` is now an `[Obsolete]` alias of the
  awaitable-first API), and the Lua generation rate limiter — see the core changelog. Docs and samples updated to
  `AskAsync` / `AskWithCallback`.
- **CI matrix (GitHub Actions).** `.github/workflows/ci.yml` runs EditMode tests both with MoonSharp and in a `no-lua`
  job (package removed from `manifest.json`/`packages-lock.json`, `COREAI_NO_LUA` appended to all platform defines). The
  MoonSharp job fails if the `SecureLuaSandboxEditModeTests` escape suite did not execute, locking sandbox-isolation
  coverage. Lua-dependent test files that were missing `#if COREAI_HAS_MOONSHARP && !COREAI_NO_LUA` guards are now
  wrapped, so the project compiles without MoonSharp.
- New EditMode coverage: `RoleId` (conversions, equality, flow into string APIs), `AskWithCallback`/obsolete alias,
  `LuaGenerationRateLimiter` (window math) and envelope-processor rate-limit behavior.

#### Package **`3.2.0`** - dependency **`com.neoxider.coreai` `3.2.0`**.

## [3.1.0] - 2026-06-10

### Reliability hardening + diagnostics overlay

- Bumped `com.neoxider.coreaiunity` to `3.1.0` and aligned the dependency on `com.neoxider.coreai` `3.1.0`.
- **`LuaCoroutineRunner` — active-coroutine cap.** New `MaxActiveCoroutines` (default 64); `Register()` prunes dead
  handles and hard-stops with `InvalidOperationException` + error log when the cap is reached, so LLM-generated scripts
  can no longer spam unbounded coroutines. Completed/killed coroutines free their slot immediately (previously cleanup
  only happened in `Update()`).
- **`FileAgentMemoryStore` — off-main-thread async I/O.** New `TryLoadAsync` / `SaveAsync` / `ClearAsync` /
  `ClearChatHistoryAsync` / `AppendChatMessageAsync` / `AppendTranscriptEntryAsync` run file I/O on the thread pool,
  serialized with the sync paths via a per-store `SemaphoreSlim` (no frame freeze on large agent memory). Atomic
  tmp-file writes unchanged; WebGL runs inline (no threads). New optional `rootDirectory` ctor parameter for
  testability.
- **Token-budget overlay.** New `CoreAiTokenBudgetOverlay` (IMGUI, F10 toggle by default) showing current token usage,
  tokens/request, optional $/session from configurable per-1K prices, and a rolling-window request-load indicator on top
  of `IInGameLlmChatService.GetRateLimiterMetrics()`. Works in Editor and Play Mode; degrades gracefully when no service
  is available.
- Core `3.1.0` ships retry-backoff full jitter, the `ToolNameRepairCount` metric, retry error-feedback history
  reclamation, async I/O for `FileConversationSummaryStore`, and two closed Lua sandbox escape vectors (`string.dump`,
  `collectgarbage`) — see the core changelog.
- New EditMode coverage: backoff jitter bounds, repair-counter increments, error-feedback removal with valid pairing,
  coroutine-limit behavior, sandbox escape vectors, concurrent async store writes, token-budget calculator.
- Repository: versioned `hooks/pre-commit` guard against junk files in the repo root (logs, `*.db`, orphan root
  `.meta`); enable with `git config core.hooksPath hooks` (see `CONTRIBUTING.md`).

#### Package **`3.1.0`** - dependency **`com.neoxider.coreai` `3.1.0`**.

## [3.0.0] - 2026-06-10

### Major — optional Lua module + core reliability hardening

- Bumped `com.neoxider.coreaiunity` to `3.0.0` and aligned the dependency on `com.neoxider.coreai` `3.0.0`.
- **Lua/MoonSharp is now an optional module via the `COREAI_NO_LUA` scripting define** (mirrors the existing
  `COREAI_NO_LLM` opt-out). With the define set, `LuaCoroutineRunner` and all Lua registrations in
  `CorePortableInstaller` / `WorldCommandsInstaller` are compiled out, `AiGameCommandRouter` drops its
  `LuaAiEnvelopeProcessor` dependency, and the DI graph falls back to `CoreDefaultLuaRuntimeBindings` /
  `NullLuaExecutionObserver`. Both build configurations compile with zero errors.
- Core audit follow-up shipping in `com.neoxider.coreai` `3.0.0`: shared `HttpClient` over an `HttpClientHandler`
  (socket-exhaustion fix, valid on .NET Standard 2.0), crash-safe atomic JSON writes for `FileAgentMemoryStore` /
  `FileConversationSummaryStore`, and real `LuaCoroutineHandle.Kill()` termination.
- Fixed a portable-Core regression where a `[RuntimeInitializeOnLoadMethod]` (`UnityEngine`) attribute had been added to
  the UnityEngine-free `CoreAI.Core`; the Play Mode static reset of `CoreAIAgent` now runs from the Unity layer via
  `CoreAi.Invalidate()`.
- Fixed `AgentConfigExtensions.AskAsync` so role-registration validation runs before the orchestrator-null check
  (unregistered roles now report `role not registered` consistently).

#### Package **`3.0.0`** - dependency **`com.neoxider.coreai` `3.0.0`**.

## [2.6.5] - 2026-06-10

### Policy bootstrap safety

- Added `CoreAi.SetResolver(Func<IAiOrchestrationService>)` for deterministic resolver injection in tests/CI.
- Added `CoreAIFacade` and `CoreAi` runtime reset hooks on `SubsystemRegistration` to clear static state across Play
  Mode/domain transitions.
- `AgentBuilder.Build()` now applies role config to `CoreAIAgent.Policy` by default; `BuildDetached()` introduced for
  detached config creation.
- Added explicit role-registration fail-fast check in `AgentConfigExtensions.AskAsync(...)` so unregistered roles fail
  with `role not registered` instead of silently using fallback behavior.

## [2.6.4] - 2026-06-06

### Backend-managed streaming and chat reliability

- Bumped `com.neoxider.coreaiunity` to `2.6.4` and kept the dependency aligned with `com.neoxider.coreai` `2.6.4`.
- Fixed `ServerManagedLlmClient` so `ServerManagedApi` HTTP and streaming calls forward the dynamic
  `ServerManagedAuthorization` bearer header to backend proxy requests, including routed `LlmRoutingManifest` profiles.
- Fixed streaming tool-loop completion so successful repeated tool calls that already emitted assistant text finish
  cleanly instead of showing `tool loop exceeded max iterations` in chat.
- Fixed `CoreAiChatPanel.SetCollapsed` idempotency so setting the current collapse state does not notify override hooks
  again.
- Documented that `ServerManagedApi` reads `ServerManagedAuthorization` for every HTTP and streaming request.
- Added EditMode coverage for server-managed authorization forwarding and successful visible-text completion after
  repeated tool calls.
- Added EditMode coverage for `CoreAiChatMessageBubbleElement` default, user, toggle, and null-text states.

#### Package **`2.6.4`** - dependency **`com.neoxider.coreai` `2.6.4`**.

## [2.6.3] - 2026-06-01

### Chat UI authoring and host control toggles

- Bumped `com.neoxider.coreaiunity` to `2.6.3` and kept the dependency aligned with `com.neoxider.coreai` `2.6.3`.
- Added `CoreAiChatConfig.EnableStopGeneration` / `CoreAiChatOptions.EnableStopGeneration`. When disabled, active AI
  turns cannot be stopped from the chat UI: the send button stays as `>` and is disabled until the response completes,
  and Esc no longer cancels the request.
- Added `CoreAiChatConfig.ShowClearButton` / `CoreAiChatOptions.ShowClearButton`. When disabled, the header clear button
  is physically hidden; `CoreAiChatPanel.ClearChat(...)` remains available for code-driven resets.
- Added an authorable `CoreAiChatMessageBubble.uxml` and `CoreAiChatMessageBubbleElement` with `is-user`,
  `message-text`, and `avatar-sprite` attributes for UI Builder workflows. `CoreAiChatPanel.messageBubbleTemplate` is
  optional, so existing scenes keep working without assigning a template.
- Reworked the default chat scrollbar USS to use the current official UI Toolkit selector chain
  (`.unity-scroll-view__vertical-scroller`, `.unity-scroller__slider`, `.unity-base-slider__tracker`,
  `.unity-base-slider__dragger`) and removed old shotgun selectors.
- Fixed startup hydration scroll positioning so restored persisted chat sessions land on the newest messages after UI
  Toolkit layout settles.
- Added EditMode coverage for chat config defaults, options round-tripping, disabled stop presentation, and disabled
  send button state while a request is running.

#### Package **`2.6.3`** - dependency **`com.neoxider.coreai` `2.6.3`**.

## [2.6.2] - 2026-06-01

### WebGL chat streaming, Stop recovery, and settings diagnostics

- Bumped `com.neoxider.coreaiunity` to `2.6.2` and kept the dependency aligned with `com.neoxider.coreai` `2.6.2`.
- Added a real-backend WebGL Player verification path for `CoreAiChatDemo`: first message must show live streaming text,
  the second long streaming message must be cancellable with `Stop`, and a third message must still submit and receive a
  non-empty model response after cancellation.
- Added deterministic PlayMode coverage for `CoreAiChatPanel.StopAgent()` so cancellation unlocks the panel, stops
  active streaming, and allows the next streaming request to run.
- Hardened HTTP streaming fallback behavior so a primary backend that completes a streaming response without visible
  chunks can fall through to the configured secondary backend instead of producing an empty assistant turn.
- Updated `CoreAISettingsAsset` connection testing: the test prompt now asks for an exact `OK` response with a larger
  token budget, and the inspector displays the result directly below the **Test Connection** button.
- Documented the WebGL Stop verification flow and clarified that very short real-model replies can complete before tests
  observe a transient streaming label; recovery is verified by the final non-empty assistant response.

#### Package **`2.6.2`** - dependency **`com.neoxider.coreai` `2.6.2`**.

## [2.6.0] - 2026-05-29

### WebGL SSE stop/done handling and Lua WebGL guard

- Hardened WebGL native SSE streaming so `data: [DONE]` ends the stream promptly and the chat UI exits busy/stop state
  after a completed response.
- Hardened WebGL stop-button cancellation. Browser `fetch` abort is deferred and guarded, C# abort calls are wrapped,
  and stale/disposed cancellation sources no longer escape into the browser main loop.
- Tightened `CoreAiChatPanel` stop/send state handling so the stop control is enabled only while a live generation token
  exists and the UI unlocks after cancellation, completion, or stale busy-state cleanup.
- Added WebGL Player coverage for JS-to-C# bridge round-trip, guarded abort with no active controller, and explicit Lua
  unsupported behavior on WebGL.
- Disabled direct Lua PlayMode integration tests on WebGL while MoonSharp is unsupported there; Editor and non-WebGL
  player Lua paths remain covered.
- Documented the temporary WebGL Lua limitation and the future restoration options: AOT-safe Lua runtime, trusted
  server-side execution, or a restricted command interpreter with WebGL Player tests.
- Restored the full `CoreAISettingsAsset` custom inspector that exposes Essentials, Advanced foldouts, WebGL player
  settings, model helpers, and connection testing instead of falling back to the generic serialized field view.
- Switched the restored settings inspector UI text to ASCII-only strings and added an explicit
  `Fallback Backend (secondary)` foldout for the secondary URL, API key, model, and enable toggle.
- Added regression coverage for `CoreAISettingsAsset` URL/model normalization paths introduced by the restored settings
  inspector: HTTP base URL trim/default behavior and `ModelName` fallback in Auto/Local execution modes.
- Removed stale Unity project warning debt from this repo by deleting an empty test asmdef and a missing PathTracing
  resource reference in URP global settings.

#### Package **`2.6.0`** - dependency **`com.neoxider.coreai` `2.6.0`**.

## [2.5.4] - 2026-05-29

### WebGL native SSE callback and Play Mode hardening

- Hardened `CoreAiSseFetch.jslib` so browser-side `open`, `chunk`, `done`, and `error` callbacks into C# are routed
  through guarded wrapper functions. A callback failure is now logged as a bridge warning instead of escaping as a
  browser `Uncaught undefined` / main-loop exception.
- Cancelled browser `fetch` / `ReadableStream` paths no longer call the C# error callback for the expected `cancelled`
  reason, reducing noisy stop-button failures when a WebGL user interrupts generation before the model finishes.
- Hardened `UnityMainThreadLlmAsyncMarshaler` Editor Play Mode detection for WebGL build-target test runs. Worker-thread
  tool invocations now refuse the Edit Mode inline path once runtime Play Mode has entered, even if the volatile editor
  mirror is still stale.
- Restored the serialized `WorldRenderPipelineResources` entry in `UniversalRenderPipelineGlobalSettings.asset`,
  avoiding render-pipeline resource drift after WebGL settings changes.
- Added `CoreAiSseFetchJslibEditModeTests` coverage to pin the safe-wrapper contract and guarded abort path.
- Updated `CoreAISettingsAsset` resource/preset tests for committed blank API keys, keeping provider presets safe to
  publish without embedded secrets.
- Updated WebGL streaming docs with the native bridge callback-safety note.

#### Package **`2.5.4`** - dependency **`com.neoxider.coreai` `2.5.4`**.

## [2.5.3] - 2026-05-27

### WebGL chat stop cancellation

- Hardened `CoreAiChatPanel` user-stop handling: `SendToAIFromUiAsync` now observes user-triggered
  `OperationCanceledException`, and `StopActiveGeneration` / `StopAgent` guard cancellation callback failures.
- This keeps the stop button path aligned with the existing `RunAgentTurnAsync` cancellation handling and avoids
  browser-side `Uncaught undefined` crashes when the user stops a generation around streaming/completion boundaries.
- Cleared `coreai-long-request-hint` as soon as streaming starts and prevented it from reappearing while a streaming
  bubble is active, so the long-wait timer is only shown before the assistant begins responding.
- Hardened `UnityMainThreadLlmAsyncMarshaler` Play Mode detection in the Unity Test Runner by priming the Editor
  play-state mirror from `EditorApplication.update`, not only `Application.onBeforeRender`.
- LLM memory verification tests now report external HTTP backend no-response cases as inconclusive instead of failing
  later memory assertions after the orchestrator returns an empty terminal string.
- Aligned LM Studio local-server documentation, presets, resource assets, and `CoreAISettingsAsset` resource-loading
  tests with the active loopback endpoint `http://127.0.0.1:1234/v1` and `qwen3.5-4b`.

#### Package **`2.5.3`** - dependency **`com.neoxider.coreai` `2.5.3`**.

## [2.5.1] - 2026-05-25

### VContainer prefab registry registration

- Fixed `WorldCommandsInstaller.RegisterWorldCommands` double-registering the same `CoreAiPrefabRegistryAsset` instance.
  Newer VContainer versions reject overlapping concrete/interface registrations with `Conflict implementation type`; the
  installer now keeps the combined `ICoreAiPrefabRegistry` / `CoreAiPrefabRegistryAsset` registration only.
- Added `WorldCommandsInstallerEditModeTests` coverage for building a VContainer with world-command services and
  resolving both prefab registry contracts.

### PlayMode stability

- Fixed `UnityMainThreadLlmAsyncMarshaler` editor Play Mode detection so worker-thread invocations no longer inline
  Unity-bound delegates when `Application.onBeforeRender` has not primed the mirror yet.
- Updated real-backend memory verification tests to report external LLM infrastructure failures (`timeout`, cancelled
  request, unloaded HTTP model) as inconclusive instead of failing memory assertions.
- Updated the crafting memory LLM verification scenario to stop synthesizing `unknown_N` craft names after a missing
  tool result; the test now reports the external-model/tool-call precondition as inconclusive instead of failing a later
  determinism assertion against fake data.

### Tool-call observability API

- Added public `CoreAi` tool lifecycle observability: `OnToolCallStarted`, `OnToolCallCompleted`, `OnToolCallFailed`,
  `SubscribeToolCalls(...)`, `GetToolCallHistorySnapshot()`, and `ClearToolCallHistory()`.
- `MessagePipeToolCallEventPublisher` now mirrors every tool lifecycle event into the public `CoreAi` facade, so
  gameplay code, analytics, QA tools, and PlayMode tests can subscribe without depending on `GlobalMessagePipe`.
- Tightened crafting and multi-agent PlayMode scenarios to assert real completed `execute_lua` tool calls instead of
  accepting assistant prose or synthetic fallback names as successful execution.
- Tightened AINpc and self-service skill PlayMode scenarios to assert real completed `memory`, `read_skill`, and
  `call_skill_tool` lifecycle events plus domain side effects, instead of accepting textual tool-call attempts as
  success.
- Replaced the Unity MEAI tool-binding reflection fallback (`CreateAIFunction` duck typing) with explicit
  `IAIFunctionLlmTool` / `IAIFunctionsLlmTool` contracts for built-in tools.

### Settings preset coverage

- Added focused EditMode regression tests for `CoreAISettingsAsset` resource loading and provider presets in
  `Assets/CoreAiUnity/Tests/EditMode/CoreAISettingsAssetEditModeTests.cs`.
- Added preset smoke coverage for `Assets/Resources/{open,minmaxFree,grok}.preset` application (`Preset.ApplyTo`) and
  kept `COREAI_SETTINGS.md` updated with provider preset guidance.

#### Package **`2.5.1`** - dependency **`com.neoxider.coreai` `2.5.1`**.

## [2.5.0] - 2026-05-24

### Options + ScriptableObject Wrapper Rule

All framework ScriptableObjects now follow the accepted rule: assets are Unity authoring wrappers, while runtime code
should consume options, interfaces or snapshots.

- `CoreAiChatConfig` implements `ICoreAiChatOptions` and exposes `ToOptions()` / `ApplyOptions(...)`.
- `CoreAiChatPanel` accepts `SetRuntimeOptions(...)`, so tests and hosts can configure chat behavior without mutating
  private serialized fields.
- `CoreAISettingsAsset`, `OpenAiHttpLlmSettings`, `GameLogSettingsAsset`, and `AiPermissionsAsset` expose
  `ToOptions()` / `ApplyOptions(...)` wrappers.
- `AgentPromptsManifest` builds `AgentPromptsDefinition` from `TextAsset.text`; prompt providers consume the definition
  snapshot.
- `SkillSetAsset` builds `SkillSetDefinition`; `BuildSkillSet(...)` uses that portable definition plus code-supplied
  tools.
- `LlmRoutingManifest` exposes `ToOptions()` as an alias for the portable `LlmRouteTable` snapshot.
- `CoreAiPrefabRegistryAsset` implements `ICoreAiPrefabRegistry`; consumers depend on the registry interface, not the
  concrete asset type.

### Tests and Migration

- `CoreAiChatPanelBusyApiEditModeTests` no longer writes `_roleId` / `_showToolCallsInChat` via reflection; mutable chat
  setup uses `CoreAiChatOptions`.
- Added targeted wrapper/snapshot EditMode coverage for chat, settings, HTTP, logging, permissions, routing, prompts,
  skills and prefab registry contracts.
- Asset-specific tests remain for Inspector defaults and serialization behavior.

### Documentation

- Added `DOCS_INDEX_RU.md`, `RELEASE_CHECKLIST_RU.md`, and `KNOWN_ISSUES_RU.md`.
- Updated `SCRIPTABLE_OBJECTS.md` with the `Options + ScriptableObject wrapper` rule.
- Updated chat README with runtime options vs config asset guidance.

#### Package **`2.5.0`** - dependency **`com.neoxider.coreai` `2.5.0`**.

## [2.4.0] - 2026-05-08

### ChatPanel — public busy API + tool-round event + scroll/diagnostic fixes

Previously external code (a host's `ChatExternalSubmitUnlock` gate and similar host gates) had to read private
`_isSending` / `_isStreaming` / `_isStopping` / `_isClearing` flags on `CoreAiChatPanel` via reflection. This release
exposes a stable contract — and fixes a long-standing scroll glitch at the end of streamed turns.

#### New public API on `CoreAiChatPanel`

- **`bool IsBusy`** — `_isSending || _isStreaming || _isStopping || _isClearing`.
- **`event Action<bool> BusyStateChanged`** — fires on the UI thread on every transition. Funnelled through
  `UpdateSendButtonVisualState()`, which every state-flag mutation already calls, so the contract holds even when
  subclasses change flags directly.
- **`int CurrentTurnGeneration`** — monotonic counter, incremented at the start of each `RunAgentTurnAsync`. External
  code can compare values across awaits to detect "a newer turn is already in flight".
- **`void ResetBusyStateWithoutCancellation()`** — clears all four busy flags without cancelling the active
  HTTP/streaming request (in contrast to `StopActiveGeneration`). For hosts that know the turn is logically closed and
  just want to unlock input.
- **`event Action<int, string> ToolRoundStarted`** — fires before each LLM iteration inside a turn (after a tool
  result). Args: 1-based iteration index, last executed tool name (or `null`). Lets hosts show "tool X (k/N)" badges
  without reflection.

#### Scroll fix at end of streaming

`FinishStreaming()` removes the `coreai-streaming-active` USS class from the active bubble, which changes `padding` /
`border` and therefore the content height of `ScrollView`. The previous two-pass `schedule.Execute` snap finished before
that style invalidation settled, leaving the tail of the last AI message clipped below the visible area.
`ScrollToBottom()` now schedules a third snap with `StartingIn(80)`ms.

#### Stream-gap diagnostics

`SendStreamingAsync` measures inter-chunk latency and emits a single `Debug.Log` line whenever a gap exceeds 5s, with
`BufferedNoToolBinding` / `ToolHint` / `TextLen` / `IsDone` flags. Helps tell "model is slow on a tool-roundtrip" from
"UI lost a chunk".

#### Tool-name tracking always on

`OnToolExecutedChatDisplay` now subscribes to `CoreAi.OnToolExecuted` regardless of `ShowToolCallsInChat`, because
`ToolRoundStarted` listeners want the tool name even when the tool-call bubble is suppressed. Bubble rendering itself is
still gated by config.

#### Migration

- **No breaking changes.** Reflection-based busy gates continue to work; switch to `BusyStateChanged` / `IsBusy` to drop
  the `BindingFlags.NonPublic` reflection.
- New event handlers can be added safely: `ChatPanel.BusyStateChanged += isBusy => …;` /
  `ChatPanel.ToolRoundStarted += (iter, name) => …;`.

#### Tests

- New `EditMode/CoreAiChatPanelBusyApiEditModeTests`: `IsBusy` reflects each flag, `BusyStateChanged` fires on
  transitions only (not on every mutation), `ResetBusyStateWithoutCancellation` clears all flags, `ToolRoundStarted`
  delivers iteration index and tool name.

#### Package **`2.4.0`** — dependency **`com.neoxider.coreai` `2.3.1`** (no Core changes).

## [2.3.1] - 2026-05-08

### LLMUnity Text-Mode Tool Calling — Lockstep with CoreAI 2.3.1

Local GGUF models (Qwen3.5-4B via LLMUnity/llama.cpp) cannot emit native function calls — they output tool calls as
plain text. This release adds three extraction layers so the full SkillSet pipeline (read_skill → call_skill_tool →
execute) works end-to-end on local backends.

#### Text-Mode Extraction

- **Function-call syntax** — `read_skill("Alchemy")`, `read_skill(Crafting)`,
  `call_skill_tool("brew_potion", '{"secret_code":"ARCANUM-7"}')` are now parsed into `FunctionCallContent` and executed
  by the pipeline.
- **`arguments_json` key** — Qwen3.5 emits `{"name":"read_skill","arguments_json":"{...}"}` instead of `"arguments"`.
  Both keys are now accepted in `LlmToolCallTextExtractor`, `SmartToolCallingChatClient`, and `MeaiLlmClient` (streaming
  path).
- **JObject → string normalization** in `ToolExecutionPolicy.ExecuteSingleAsync` — the single chokepoint where all tool
  calls pass. MEAI's `AIFunctionFactory` cannot convert `Newtonsoft.Json.Linq.JObject` to `System.String`; nested JSON
  objects are now serialized to strings before `AIFunction.InvokeAsync`.

#### Fixes

- **`CallSkillToolLlmTool.InvokeDelegateWithJson`** — when a delegate expects `string` but receives `JObject`/`JArray`,
  serialize to JSON string instead of throwing `InvalidCastException`.
- **`IsValidToolCallJson` / `LooksLikeToolCallJson`** — heuristic checks now accept `"arguments_json"` alongside
  `"arguments"`.

#### Tests

- **8 new EditMode tests** in `ToolCallExtractionParityEditModeTests`: `arguments_json` key extraction, function-call
  syntax (quoted/unquoted/multi-arg), prose-with-parens safety, and end-to-end `SmartToolCallingChatClient` integration.
- **3 PlayMode LLM verification tests** now validate the self-service Skill flow through real tool lifecycle events and
  domain side effects: `SelfService_ModelMustReadSkill`, `SelfService_ModelCallsReadSkill`,
  `Model_ReadsSkill_ThenCallsSkillToolViaProxy`.

#### Package **`2.3.1`** — dependency **`com.neoxider.coreai` `2.3.1`**.

## [2.3.0] - 2026-05-08

### Dual-Backend — Lockstep with CoreAI 2.3.0

- **Dependency:** **`com.neoxider.coreai` `2.3.0`**.
- **Inspector:** New **🔄 Fallback Backend** section in `CoreAISettingsAsset` — `enableFallbackBackend`,
  `secondaryApiBaseUrl`, `secondaryApiKey`, `secondaryModelName`.
- **`FallbackLlmClientDecorator`** — auto-fallback primary → secondary on failure.
- **`LlmPipelineInstaller`** — DI wiring wraps primary client in fallback decorator when secondary is configured.
- **5 EditMode tests** for fallback decorator behavior.

#### Package **`2.3.0`** — dependency **`com.neoxider.coreai` `2.3.0`**.

## [2.2.0] - 2026-05-08

### Lockstep with CoreAI 2.2.0

- **Dependency:** **`com.neoxider.coreai` `2.2.0`**.
- **Inspector:** `MaxToolCallHistoryMessages` field added to **🛡️ Resilience & Safety** foldout (default 20, 0 = no
  limit).
- **`RateLimiterMetrics`** exposed via `IInGameLlmChatService.GetRateLimiterMetrics()`.

#### Package **`2.2.0`** — dependency **`com.neoxider.coreai` `2.2.0`**.

## [2.1.0] - 2026-05-08

### Production Resilience — Lockstep with CoreAI 2.1.0

- **Dependency:** **`com.neoxider.coreai` `2.1.0`** — four runtime guardrails: `MaxToolResultChars`,
  `DefaultToolTimeoutMs`, `MaxResponseChars`, `MaxToolCallRoundtrips`.
- **Inspector:** **`CoreAISettingsAsset`** — new **🛡️ Resilience & Safety** foldout with four fields, tooltips, and
  min-value constraints.
- **Tests:** **`ResilienceFeaturesEditModeTests`** — 8 tests covering truncation, timeout, and roundtrip limits without
  LLM backends.
- **PlayMode prompts:** Anti-thinking instructions added to `CraftingMemoryViaOpenAiPlayModeTests`,
  `MultiToolChainPlayModeTests`, `AgentMemoryOpenAiApiPlayModeTests` for Qwen3.5 compatibility.
- **Docs:** `README.md` resilience row; `AGENT_BUILDER.md` Resilience & Safety section.

#### Package **`2.1.0`** — dependency **`com.neoxider.coreai` `2.1.0`**.

## [2.0.0] - 2026-05-08

### Major — Lockstep with CoreAI 2.0.0 (SkillSet)

- **Dependency:** **`com.neoxider.coreai` `2.0.0`** — **SkillSet** (named tool+instruction groups with per-request
  activation). No Unity-layer API changes; all public SkillSet types live in the portable **`CoreAI.Core`** assembly.
- **Tests:** **`SkillSetEditModeTests`** — tests covering construction, instruction injection, per-request filtering,
  `MergeToolNames`, and `AgentBuilder.WithSkill` integration.

#### Package **`2.0.0`** — dependency **`com.neoxider.coreai` `2.0.0`**.

## [1.7.5] - 2026-05-05

### Chat — optional in-chat tool-call rows

- **`CoreAiChatConfig.ShowToolCallsInChat`** (default **off**) — when enabled, **`CoreAiChatPanel`** subscribes to
  **`CoreAi.OnToolExecuted`**, marshals to the main thread, and appends a muted diagnostic row for **`roleId`** matching
  the panel **`RoleId`**. Not persisted to **`IAgentMemoryStore`**. Override **`FormatToolExecutedForChat`** or reuse
  **`CoreAiToolCallChatFormatter.BuildDisplayText`**.
- **`CoreAiChat.uss`** — **`.coreai-tool-call-row`** / **`.coreai-tool-call-message`** styles.

### Core AI Settings — temperature flag YAML

- **`CoreAISettingsAsset`** — serialized field **`overrideTemperature`** renamed to **`enableTemperatureOverriding`**
  with **`[FormerlySerializedAs("overrideTemperature")]`** (default still **off**). Inspector label **Enable temperature
  overriding**. Public API remains **`OverrideTemperature`** ( **`ICoreAISettings`** ).
- **Resources** sample assets and **`CoreAISettingsAssetEditor`** updated.

### Tests / docs

- **EditMode:** **`CoreAiToolCallChatFormatterEditModeTests`**; **`CoreAiChatConfigEditModeTests`** asserts
  **`ShowToolCallsInChat`** default **false**.
- **`README_CHAT.md`**, **`DEVELOPER_GUIDE.md`**, **`COREAI_SETTINGS.md`**.

#### Package **`1.7.5`** — dependency **`com.neoxider.coreai` `1.7.5`** (lockstep).

## [1.7.4] - 2026-05-05

### LLMUnity — runtime host, GGUF from Core AI Settings, autostart

- **`ConfigurableLlmAgentProvider`** — replaces scene-only **`SceneLlmAgentProvider`** on desktop: if no **`LLMAgent`**
  is found and **`LlmUnityAutoCreateRuntimeHost`** is on (default), creates **`CoreAI_LLMUnity_Runtime`** (`LLM` +
  **`LLMAgent`**, **`remote`** off) and applies **`CoreAISettingsAsset`** (GPU layers, **DontDestroyOnLoad**, GGUF).
- **`LlmUnityHostConfigurator`** + **`TryAssignModelFromGgufHint`** — assigns **`LLM.model`** from **`GgufModelPath`**
  (exact filename vs Model Manager, or full disk path) **before** Model Manager fallback (fixes wrong **0.8B** pick when
  **9B** is set only on the Core AI asset).
- **`LlmUnityAutostartEntryPoint`** — optional warm-up of the local server after DI (**`LlmUnityAutostartLocalServer`**,
  default on); timeout uses **`LlmUnityStartupTimeoutSeconds`**.
- **`LlmUnityAutoDisableIfNoModel`** — tries **`CoreAISettingsAsset.GgufModelPath`** before disabling empty
  **`LLM.model`**.
- **Tests:** **`LlmUnityGgufHintNormalizationEditModeTests`** (`NormalizeGgufHintToFileName`).
- **Docs:** **`LLMUNITY_SETUP_AND_MODELS.md`**.
- **Dependency:** **`com.neoxider.coreai` `1.7.4`** — lockstep semver.

#### Package **`1.7.4`**.

## [1.7.3] - 2026-05-05

### Streaming — hybrid JSON hold for bound tools + suffix after Path 2

- **`MeaiLlmClient.CompleteStreamingAsync`** — when **`Tools`** is non-empty and
  **`BufferFullStreamingIterationWhenToolsDeclared`** is not **`true`**, uses the same **hybrid JSON hold** previously
  applied mainly to unbound iterations: avoids leaking incomplete tool JSON into live UI tokens while still streaming
  safe prefixes. After native **`delta.tool_calls`** (Path 2) or text extraction, any assistant text not yet forwarded
  is reconciled via **`GetCleanedTextSuffixAfterHybridPrefix`** and emitted as trailing **`Text`** chunks.
- **`LlmCompletionRequest.BufferFullStreamingIterationWhenToolsDeclared`** — portable flag (**`com.neoxider.coreai`
  `1.7.3`**): full-iteration buffer vs hybrid (default).
- **Tests:** **`MeaiLlmClientEditModeTests.GetCleanedTextSuffixAfterHybridPrefix_*`**;
  **`MultiToolChainPlayModeTests`** — second **`AiTaskRequest`** if the memory marker is missing after the first hop
  (flaky LLMUnity timing).
- **Docs:** **`STREAMING_ARCHITECTURE.md`**, **`DEVELOPER_GUIDE.md`**, **`TESTING_TOOL_CALLING.md`**.
- **Dependency:** **`com.neoxider.coreai` `1.7.3`** — lockstep semver.

#### Package **`1.7.3`**.

## [1.7.2] - 2026-05-05

### WebGL — IDBFS `FS.syncfs` single-flight (`CoreAiPersistFs`)

- **`CoreAiPersistFs.jslib`** — **`CoreAi_PersistFsSync`** no longer calls **`FS.syncfs`** while a previous sync is
  still in flight. Overlapping calls (e.g. **`FileAgentMemoryStore`** persisting chat JSON and memory in quick
  succession) set a **queued** flag and run **at most one** follow-up sync after the current callback — avoids
  Emscripten’s *“2 FS.syncfs operations in flight”* warning and reduces risk of the main thread / IDBFS getting into a
  bad state after several turns.
- **Docs:** [`TROUBLESHOOTING.md`](Docs/TROUBLESHOOTING.md) (WebGL row in agent-memory table).
- **Dependency:** **`com.neoxider.coreai` `1.7.2`** — lockstep semver.

#### Package **`1.7.2`**.

## [1.7.1] - 2026-05-05

### Chat typing + EditMode coverage

- **`CoreAiChatPanel`** — when a buffered marker uses **`BufferedStreamingUseToolProgressHint`** (static
  **`StreamingToolProgressHint`**) and later a marker **without** that flag arrives **before** any visible assistant
  text, **`ShowTypingIndicator()`** runs unconditionally so the default animated dots return (hint path had stopped the
  animation).
- **Tests:** **`LoggingLlmClientDecoratorEditModeTests.FailedCompletion_BackendUnavailable_RetriesAndSucceeds`** —
  mirrors the v1.7.0 **`RateLimited`** result-retry test for **`LlmErrorCode.BackendUnavailable`**.
- **Docs:** settings guide (**override temperature**, **max LLM request retries**), index / quick start / developer
  guide / agent roles — UPM **`1.7.1`**.
- **Dependency:** **`com.neoxider.coreai` `1.7.1`** — lockstep semver.

#### Package **`1.7.1`**.

## [1.7.0] - 2026-05-05

### Portable streaming marker + chat typing hint (buffered tool iteration)

- **`LlmStreamChunk.BufferedStreamingNoToolBinding`** (**`com.neoxider.coreai`**) — marker chunk (no `Text`) so host UI
  can refresh the typing row during special streaming phases (unbound iteration, tool JSON hold, etc.).
- **`LlmStreamChunk.BufferedStreamingUseToolProgressHint`** — when set with the marker, chat shows the short static line
  from **`CoreAiChatConfig.StreamingToolProgressHint`** (native / text-shaped tool execution, hybrid hold). When the
  marker arrives **without** this flag (e.g. unbound iteration waiting for the model step), **`CoreAiChatPanel`** keeps
  the default animated typing dots.
- **`MeaiLlmClient`** — yields marker(s) for unbound streaming, hybrid JSON hold, native tool deltas, and text-shaped
  tool execute; logs optional hold start.
- **`CoreAiChatConfig`** — **`StreamingToolProgressHint`** (Inspector): short default **`Action...`**; empty falls back
  to **`CoreAiChatPanel`** default.
- **`CoreAiChatPanel`** — applies the short hint only when **`BufferedStreamingUseToolProgressHint`** is true.
- **Tests:** **`CoreAiChatConfigEditModeTests`**, **`StreamingAndPromptsEditModeTests`**
  (`BufferedStreamingNoToolBinding` / `BufferedStreamingUseToolProgressHint` default **false**).
- **Sampling temperature:** **`CoreAISettingsAsset`** — **`overrideTemperature`** (Inspector **Override temperature**,
  default **off**); when on, **`temperature`** is sent via orchestrator (**`LlmCompletionRequest.SendTemperature`**) to
  HTTP and LLMUnity. **`ConfigureHttpApi`** turns the override on. **`MeaiLlmClient`** only assigns MEAI
  **`ChatOptions.Temperature`** when **`SendTemperature`** is true.
- **HTTP retries:** **`LoggingLlmClientDecorator`** retries failed completions with **`RateLimited`** /
  **`BackendUnavailable`** (not only thrown **`LlmClientException`**), matching **`MeaiLlmClient`**’s result-based HTTP
  errors. Default **`maxLlmRequestRetries`** on **`CoreAISettingsAsset`** is **1** (inspector minimum **1**).
- **Dependency:** **`com.neoxider.coreai` `1.7.0`** — lockstep semver.

#### Package **`1.7.0`**.

## [1.6.19] - 2026-05-05

### WebGL — persisted chat / agent memory (`FileAgentMemoryStore`)

- **`CoreAILifetimeScope`** — WebGL **player** now registers **`FileAgentMemoryStore`** as **`IAgentMemoryStore`** and
  **`IConversationTranscriptStore`** (same as desktop). Previously the player used **`NullAgentMemoryStore`**, so
  **`TryGetPersistedChatHistory`** always saw an empty history and nothing was written for session restore.
- **`FileAgentMemoryStore`** — unchanged contract; on WebGL it already calls **`CoreAi_PersistFsSync`** after writes
  (**`CoreAiPersistFs.jslib`** → **`FS.syncfs`**) so IDBFS changes reach IndexedDB when the user reloads or closes the
  tab without **`Application.Quit`**.
- **`CoreAiPersistFs.jslib`** — success-path **`console.log`** removed; warnings remain when **`FS.syncfs`** is missing
  or fails.
- **`CoreAiSseFetch.jslib`** — verbose **`console.log`** (open / response / done) commented by default to reduce browser
  console noise; **`console.warn`** remains for read errors and **`fetch.catch`** (CORS / network / timeout).
- **`CoreAISettingsAsset`** — Editor **`Reset()`** sets **Global streaming** + **WebGL: native SSE (fetch)** to **on**;
  **`CoreAIBuildMenu.EnsureAsset`** applies the same via **`SerializedObject`** after **`CreateInstance`**
  (auto-generated **`CoreAISettings`** and any path that skipped **`Reset()`** / legacy YAML without the fields).
- **`CoreAILifetimeScope.RegisterAgentMemoryStore`** — **`internal`** helper used by **`Configure`** and
  **`CoreAILifetimeScopeConversationStoreEditModeTests`**
  (`RegisterAgentMemoryStore_Resolves_FileAgentMemoryStore_SharedSingleton`).
- **Chat UI (default `CoreAiChat.uxml` / `.uss`):** floating panel defaults **650×910** (~**+30%** vs legacy
  **500×700**); **`CoreAiChatConfig`** default width/height match. **Vertical scrollbar** — strip horizontal inset on
  **`unity-scroll-view__content-and-vertical-scroll-container`** and scroller/slider parts; **move message inset to
  `unity-scroll-view__content-container`** (not padding on the `ScrollView` root) and set **`content-viewport`
  `min-width: 0`** so the track stays **flush to the inner right** (fixes a wide empty strip beside the bar when the old
  `>` selector missed the real DOM). **`coreai-long-request-hint`** — optional `Label` under
  **`#coreai-typing-indicator`**; **`TickLongRequestHint`** uses **`LongRequestHintFormat`** with **`{elapsed}`**; arms
  after **~3 s while the LLM turn is in flight** (`_isSending`, same spirit as a host's activity text); **Stop**
  clears the hint; empty format disables the line. **`LlmStreamChunk.BufferedStreamingNoToolBinding`** /
  **`BufferedStreamingUseToolProgressHint`** — **`MeaiLlmClient`** typing markers; **`CoreAiChatPanel`** shows short
  **`StreamingToolProgressHint`** only when **`BufferedStreamingUseToolProgressHint`** is set, else keeps animated
  typing dots for unbound step wait.
- **Docs:** **`ARCHITECTURE.md`**, **`DGF_SPEC.md`**, **`README_CHAT.md`**, root **`README.md`** / **`README_RU.md`**,
  **`DOCS_INDEX.md`**, **`QUICK_START.md`**, **`TODO.md`**, **`STREAMING_WEBGL_TODO.md`**,
  **`STREAMING_ARCHITECTURE.md`**, **`TROUBLESHOOTING.md`**, **`MemorySystem.md`**, **`HTTP_TRANSPORT_SPEC.md`**,
  **`DEVELOPER_GUIDE.md`** (session restore + WebGL + jslib logging; chat template sizing + scrollbar + long-hint).
- **Dependency:** **`com.neoxider.coreai` `1.6.19`** — lockstep semver.

#### Package **`1.6.19`**.

## [1.6.18] - 2026-05-04

### WebGL `fetch` SSE — single-threaded await + non-blocking stream (fix silent hang after `POST (stream)`)

- **`FetchSseOpenAiTransport.StreamState`** — **`TaskCompletionSource<OpenInfo>`** no longer uses
  **`RunContinuationsAsynchronously`**. WebGL builds have no real thread pool, so `RunContinuationsAsynchronously`
  queued the awaiting continuation onto a scheduler that never ran — the await of **`WaitForOpenAsync`** parked forever
  after `POST (stream)` and the chat UI animated indefinitely with no response. With **synchronous continuations**, the
  C# **`await`** resumes inside the JS **`onOpen`** callback's call stack, on the same Unity main thread, immediately
  after **`fetch().then`** delivers the response headers.
- **`FetchSseStream.ReadAsync`** — true async via **`TaskCompletionSource<int>`**. Previously **`Stream.Read`** blocked
  the calling thread on **`AutoResetEvent.WaitOne`**, which on WebGL froze the JS event loop and prevented further fetch
  chunks from ever being delivered (deadlock: read waits for chunks; chunks wait for the event loop; event loop waits
  for read to return). Now **`ReadAsync`** returns synchronously when bytes are queued and a parked **`Task<int>`**
  otherwise; **`EnqueueChunk` / `SignalDone` / `SignalError`** call **`PumpPendingRead`** to fulfil the parked task from
  the JS callback, so the consumer (**`StreamReader.ReadLineAsync`** in **`MeaiOpenAiChatClient`**) gets data without
  blocking the main thread. **`Read` (sync)** is now non-blocking too — returns 0 instead of waiting — so any caller
  that bypasses **`ReadAsync`** simply observes EOF instead of hanging.
- **`CoreAiSseFetch.jslib`** — added optional **`console.log`** lifecycle traces
  (**`[CoreAiSseFetch] open / response / done`**) for DevTools (**v1.6.18**); **`console.warn`** for read errors /
  **`fetch.catch`** kept. **v1.6.19:** those **`console.log`** lines are commented out by default (uncomment in the
  jslib to trace **`fetch`** / SSE); **`console.warn`** unchanged.
- **Dependency:** **`com.neoxider.coreai` `1.6.18`** — lockstep semver.

#### Package **`1.6.18`**.

## [1.6.17] - 2026-05-04

### WebGL `fetch` SSE — await real HTTP status before returning (fix `HTTP 0`)

- **`FetchSseOpenAiTransport`** — `OpenSseResponseStreamAsync` is now genuinely **`async`**: it waits for the JS bridge
  to deliver the real **`response.status`** + headers (or a CORS / network error) before constructing the
  **`OpenAiHttpSseOpenResult`**. Previously the method returned **`Task.FromResult`** synchronously with the default
  **`StatusCode = 0`**, so **`MeaiOpenAiChatClient`** logged **`stream HTTP 0 FAILED`** and aborted before **`fetch`**
  had even reached the gateway — masking real CORS errors as transport failures and making WebGL chat appear silently
  broken even when the server would have answered.
- **`CoreAiSseFetch.jslib`** — adds an **`onOpen(callId, status, errorBody, headersFlat)`** callback fired right after
  **`fetch().then(response =>)`**. On **`response.ok`** the JS side starts pumping chunks via **`onChunk`** as before;
  on a non-2xx the body is read once and forwarded to **`onOpen`** so C# can populate
  **`OpenAiHttpSseOpenResult.ErrorBodyText`** and surface a proper **`LlmClientException`** with the gateway's actual
  status. **`fetch.catch`** (CORS / DNS / network) signals **`onOpen(callId, 0, message, "")`** + **`onError`** so the
  consumer sees a real diagnostic instead of a 120 ms timeout.
- **`CoreAi_FetchSseAbort`** — now keyed by **`callId`** (was a controller pointer); the JS side keeps a
  **`controllers[callId]`** map and aborts on demand. Aligned with the **`CancellationToken`** registration in C#.
- **`FetchSseStream`** — wraps each JS-extracted delta back into a single
  **`data: {"choices":[{"delta":{"content":"…"}}]}\n\n`** SSE event so the existing **`MeaiOpenAiChatClient`** parser
  can read it via **`StreamReader.ReadLineAsync`** without a special code path. Includes minimal JSON escaping so chunks
  containing quotes / control chars don't corrupt the framed event.
- **Dependency:** **`com.neoxider.coreai` `1.6.17`** — lockstep semver.

#### Package **`1.6.17`**.

## [1.6.16] - 2026-05-04

### WebGL fetch — default `credentials: omit` (OpenRouter / CORS `*`)

- **`FetchSseOpenAiTransport`** + **`CoreAiSseFetch.jslib`** — when **`SameOriginCredentials`** is **off** (default),
  **`fetch`** now uses **`credentials: 'omit'`** instead of **`'include'`**, so providers that respond with
  **`Access-Control-Allow-Origin: *`** (e.g. OpenRouter) no longer fail the browser preflight.
  **`Authorization: Bearer …`** is still sent. **`SameOriginCredentials` on** still maps to **`same-origin`**.
- **`CoreAISettingsAsset`** tooltips, **`CoreAISettingsAssetEditor`**, **`COREAI_SETTINGS.md`**,
  **`TROUBLESHOOTING.md`** — document the behaviour.
- **Dependency:** **`com.neoxider.coreai` `1.6.16`** — lockstep semver.

#### Package **`1.6.16`**.

## [1.6.15] - 2026-05-04

### Inspector — WebGL streaming toggles under Advanced

- **`CoreAISettingsAssetEditor`** — **Essentials → Streaming** keeps only **Global streaming**. **WebGL: native SSE (
  fetch)** and **WebGL: fetch credentials** moved to **Advanced Settings → WebGL player (browser build)** (foldout state
  persisted via `EditorPrefs`). When the active build target is **WebGL** and global streaming is on but native SSE is
  off, **Essentials** still shows a short warning pointing to that foldout.
- **`COREAI_SETTINGS.md`**, **`README_CHAT.md`** — document the new layout.
- **Dependency:** **`com.neoxider.coreai` `1.6.15`** — lockstep semver with this package.

#### Package **`1.6.15`**.

## [1.6.14] - 2026-05-04

### Documentation — WebGL streaming defaults and version drift

- Synced **`WebGlNativeStreaming`** default-**on** story and fetch-bridge wording across **`TODO.md`**,
  **`Docs/WEBGL_SERVER_MANAGED_PLAN_RU.md`** (header + stage 2), **`STREAMING_WEBGL_TODO.md`**,
  **`STREAMING_ARCHITECTURE.md`**, **`HTTP_TRANSPORT_SPEC.md`**, root **`README.md`** / **`README_RU.md`**,
  **`Assets/CoreAiUnity/README.md`**, and the historical WebGL note in **`CHANGELOG`** (**0.25.2**).

#### Package **`1.6.14`**.

## [1.6.13] - 2026-05-04

### CoreAISettings — streaming defaults + Inspector

- **`CoreAISettingsAsset`** — **`webGlNativeStreaming`** defaults to **`true`** (new instances + clearer WebGL-first
  streaming). **`sameOriginCredentials`** tooltip corrected (true → fetch `same-origin`, false → `include`).
- **`CoreAISettingsAssetEditor`** — **WebGL** toggles (**native SSE**, **fetch credentials**) always visible under
  **Streaming** (not only when the active build target is WebGL), with a short note that they apply in the browser
  player.
- **Resources:** **`CoreAISettings.asset`**, **`CoreAISettings 35b.asset`**, **`open.preset`**,
  **`LocalCoreAi.preset`**, **`CoreAISettingsAssetOpenRouter.preset`** — **`webGlNativeStreaming: 1`** for consistency.
- **`COREAI_SETTINGS.md`** — defaults and third-toggle explanation.
- **EditMode:** defaults assert **`WebGlNativeStreaming`** / **`SameOriginCredentials`**.

#### Package **`1.6.13`**.

## [1.6.12] - 2026-05-04

### Inspector — global streaming visible

- **`CoreAISettingsAssetEditor`** — **Essentials** block now draws **`enableStreaming`** (**Global streaming**, default
  on) and, when the active build target is **WebGL**, **`webGlNativeStreaming`** + **`sameOriginCredentials`**, with a
  warning if global streaming is on but native SSE is off.
- **`CoreAISettingsAsset`** — **`[Header(\"Streaming\")]`** on the serialized group for clarity in fallback inspectors.
- **`COREAI_SETTINGS.md`**, **`README_CHAT.md`** — document where the toggles live and the override hierarchy.
- **EditMode:** **`CoreAISettingsAssetEditModeTests.SerializedObject_HasEnableStreaming_ForInspectorBinding`**.

#### Package **`1.6.12`**.

## [1.6.11] - 2026-05-04

### WebGL — why chat is not streaming

- **`CoreAiChatService`** — in the **WebGL player**, when **`WebGlNativeStreaming`** is off but the UI still wants
  streaming, log a **one-time** warning explaining that **`IsStreamingEnabled` is false**, **`LLM ◀`** logs have **no
  `(stream)`**, and replies arrive in one block; point to **`WebGlNativeStreaming`** + **`CoreAiSseFetch.jslib`**.
- **`CoreAIProductionSettingsValidator`** — WebGL preprocess warning when **`EnableStreaming`** is on and
  **`WebGlNativeStreaming`** is off now covers **ClientOwnedApi** and **ClientLimited** (not only **ServerManagedApi**),
  excluding **Offline** / **LocalModel**.
- **`README_CHAT.md`** — WebGL section updated (native fetch bridge vs forced non-streaming).

#### Package **`1.6.11`**.

## [1.6.10] - 2026-05-04

### Docs / sample — WebGL build hygiene

- **`Docs/WEBGL_BUILD_TROUBLESHOOTING.md`** — LLVM **out of memory** during WebGL IL2CPP
  (`Il2CppGenericMethodPointerTable.c`), `IOException` under `ProjectSettings/Packages`, and the CoreAI
  **StreamingAssets** preprocess log; mitigations (stripping, exceptions, RAM, Defender).
- **`Docs/STREAMING_WEBGL_TODO.md`** — cross-link to the troubleshooting doc.
- **Sample:** `Assets/_exampleGame/.../ArenaBootstrap/Infrastructure.meta` — fixed **`guid:`** (was 33 hex chars; Unity
  rejected the folder asset).
- **EditMode:** **`RogueliteArenaInfrastructureMetaEditModeTests`** — asserts the folder `.meta` keeps a valid 32-char
  Unity GUID.

#### Package **`1.6.10`**.

## [1.6.9] - 2026-05-03

### Chat / LLM — visible streaming when the gateway sends one long delta

- **`MeaiLlmClient.CompleteStreamingAsync`** — when live token streaming is enabled, each non-empty visible string from
  the inner client is **split into outward chunks** (default **48** characters, without splitting UTF-16 surrogate
  pairs) if it exceeds that size. Some OpenAI-compatible hosts (e.g. **OpenRouter**) often emit the full assistant text
  in a **single** `delta.content`, which previously produced **`LLM ◀ (stream) … chunks=1`** and no incremental UI
  repaint even though the transport was SSE. Tool extraction still uses the **full** accumulated text per provider
  update; only the consumer-facing stream is fanned out.
- **EditMode:** **`CompleteStreamingAsync_SingleLargeInnerDelta_FansOutToMultipleTextChunks`**.

#### Package **`1.6.9`**.

## [1.6.8] - 2026-05-03

### Portable dependency + EditMode parity

- **`com.neoxider.coreai` `1.6.8`** — **`QueuedAiOrchestrator`** treats **`TaskCanceledException`** from the inner
  orchestrator as cancellation on the public **`RunTaskAsync` / streaming** tasks (fixes
  **`CancelTasks_SpecificScope_CancelsActiveTask`** when the stub completes the gate with **`TrySetCanceled()`**).
- **`ToolCallExtractionParityEditModeTests.Streaming_FailureThenSuccess_ResetsConsecutiveErrorsAndContinues`** — no
  longer requires that concatenated streamed **`Text`** omit raw tool-call JSON; with live deltas and bound tools, that
  JSON can appear before tools run; assertions still cover tool invocation count, terminal chunk,
  **`ExecutedToolCalls`**, and **`All good.`** in the aggregate.

#### Package **`1.6.8`**.

## [1.6.7] - 2026-05-03

### Chat / LLM — real streaming with bound tools (`MeaiLlmClient`)

- **`MeaiLlmClient.CompleteStreamingAsync`** — emit each visible assistant delta **during** `GetStreamingResponseAsync`
  when tools are **not** requested, or when tools are requested **and** AIFunctions are actually bound
  (`aiTools.Count > 0`). Previously the client buffered the entire SSE turn and only yielded after the stream closed, so
  **`LLM ◀ (stream) … chunks=1`** and the chat UI showed one block even when OpenRouter streamed many deltas.
- **Unchanged buffering** when the policy lists tools but **zero** AIFunctions are bound (e.g. missing memory store) so
  text-shaped tool JSON can still be stripped before any outward chunk (see
  **`ToolCallExtractionParityEditModeTests.Streaming_RequestedButNotBound_StripsJsonAndEmitsClean`**).
- **`GetStreamingUpdateText`** — fall back to **`TextContent`** in **`ChatResponseUpdate.Contents`** when **`Text`** is
  empty.
- **EditMode:** **`CompleteStreamingAsync_NoTools_YieldsOneChunkPerInnerUpdateBeforeTerminal`**; relaxed JSON-absence
  assertions on streaming tool tests where live chunks may briefly include raw tool JSON.

#### Package **`1.6.7`**.

## [1.6.6] - 2026-05-03

### Chat — streaming UI thread + clear button label

- **`CoreAiChatPanel.SendStreamingAsync`** — after each streamed chunk (and before final hooks),
  **`await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional`** runs on **all** targets, not only
  `#if UNITY_WEBGL`. The LLM stack resumes on the thread pool via **`ConfigureAwait(false)`**; without this hop, UI
  Toolkit often did not repaint incrementally so streaming looked “broken” in Editor / standalone.
- **`CoreAiChat.uxml`** — header clear control: label **`*` → `C`** (Clear); tooltip **`Clear context (Clear)`**.

#### Package **`1.6.6`**.

## [1.6.5] - 2026-05-03

### Chat — WebGL streaming gate (single source of truth)

- **`CoreAiChatPanel.ShouldUseStreamingForRole`** no longer applies a second WebGL / **`WebGlNativeStreaming`** check
  against **`CoreAISettingsAsset.Instance`** only (that could disagree with DI and force non-streaming even when
  **`CoreAiChatService.IsStreamingEnabled`** would allow SSE).
- **`CoreAiChatService`** — WebGL native-SSE prerequisite now uses **`WebGlNativeStreamingBridgeEnabled`**:
  **`ICoreAISettings`** when it is a **`CoreAISettingsAsset`**, else **`CoreAISettingsAsset.Instance`**, matching the
  panel’s effective settings more reliably in the player.

#### Package **`1.6.5`**.

## [1.6.4] - 2026-05-03

### WebGL player — LLM requests and public API CORS

- **Portable dependency:** **`com.neoxider.coreai` 1.6.4** — **`MeaiOpenAiChatClient`** no longer attaches correlation /
  idempotency / tenant headers in the **WebGL player** build, avoiding browser preflight failures against APIs that do
  not list those headers in **`Access-Control-Allow-Headers`** (typical when calling **OpenRouter** directly from
  **`http(s):…`** game origins).

#### Package **`1.6.4`**.

## [1.6.3] - 2026-05-03

### Editor — file-backed agent memory when build target is WebGL

- **`CoreAILifetimeScope`** — register **`FileAgentMemoryStore`** when **`!UNITY_WEBGL || UNITY_EDITOR`**, so **Editor
  Play Mode** keeps persisted chat / `IAgentMemoryStore` behaviour while the active **Build Target** is **WebGL**
  (previously **`UNITY_WEBGL`** forced **`NullAgentMemoryStore`**, which broke history and host tests).
- **WebGL player** (pre-**v1.6.19**): **`NullAgentMemoryStore`** + **`NullConversationTranscriptStore`** (avoid
  synchronous `File` on IndexedDB). **v1.6.19** registers **`FileAgentMemoryStore`** for the player too, with
  **`CoreAi_PersistFsSync`** after writes.
- **Compile:** **`CoreAiChatService`** / **`CoreAiChatPanel`** — add **`using CoreAI.Infrastructure.Llm`** for
  **`CoreAISettingsAsset`** / **`WebGlNativeStreaming`** checks under **`UNITY_WEBGL && !UNITY_EDITOR`** (fixes
  **CS0246** when building WebGL player).
- **WebGL link:** **`CoreAiSseFetch.jslib`** — use Unity’s documented macro **`makeDynCall`** (lowercase), not
  **`MakeDynCall`**, so Emscripten **6000.3** no longer throws **`ReferenceError: MakeDynCall is not defined`** during
  **`build.js`** / **jsify**.
- **WebGL link:** avoid **`?.` optional chaining** in **`CoreAiSseFetch.jslib`** (Emscripten’s **Node** parser rejects
  it — **`SyntaxError: Unexpected token '.'`**); use plain **`&&`** property access for OpenAI **`delta.content`**
  extraction.
- **Dependency:** **`com.neoxider.coreai` 1.6.3** (lockstep semver; portable assembly unchanged).

#### Package **`1.6.3`**.

## [1.6.2] - 2026-05-03

### Reliability, tests, chat session coverage

- **`UnityMainThreadLlmAsyncMarshaler`** — **`RuntimeInitializeOnLoadMethod` (BeforeSceneLoad / AfterSceneLoad)** primes
  the Editor **`Application.isPlaying` mirror**; off the mirrored main thread, **inline** tool execution runs only when
  the mirror reads **`0`** (confirmed Edit idle), fixing Play Mode tool bodies executing on the CLR thread pool.
- **Play Mode:** **`UnityMainThreadLlmAsyncMarshalerPlayModeTests`** — initial **`yield return null`** so the mirror can
  refresh before the thread-pool assertion.
- **CraftingMemory:** **`CraftingMemoryViaLlmUnityPlayModeTests`** — determinism **`Assert`**, craft-4 prompt injects
  the real weapon name, **`ExtractCraftInfo`** prefers memory-backed craft lines;
  **`CraftingMemoryItemNameExtractor`** — pattern for **`**Weapon crafted**: …`** prose.
- **CraftingMemory OpenAI harness:** prompts require a **numeric** `create_item` quality literal;
  **`AssertExecuteLuaUsesNumericQualityIfPresent`** in **`ExtractCraftInfo`** and the two-craft scenario.
- **Edit Mode:** **`CoreAiChatServiceEditModeTests`** — **`TryGetPersistedChatHistory`** (empty / tail / no store) and
  **`PersistedChat_UiFormattingRoundTrip_MatchesCoreAiChatPanelRules`** (same path as
  **`CoreAiChatPanel.TryAppendPersistedChatHistoryFromStore`** via service + **`FormatPersistedMessageForUi`**).
- **Edit Mode:** **`ConversationContextCompactionEditModeTests`** —
  **`DeterministicManager_MaxRolledSummaryTokens_TruncatesBeforeSave`** and
  **`DeterministicManager_MaxRolledSummaryTokens_TruncatesStoredOnlySnapshot`** assert **`MaxRolledSummaryTokens`**
  truncation and **`InMemoryConversationSummaryStore`** parity for rolled summaries.
- **Docs:** **`README_CHAT.md`** (session-restore test pointers); **`ARCHITECTURE.md`** (v1.6.2 marshaler note).
- **Dependency:** **`com.neoxider.coreai 1.6.2`** (lockstep; no portable code changes in this drop).

#### Package **`1.6.2`**.

## [1.6.1] - 2026-05-03

### CoreAISettings — chat history summarization

- **`CoreAISettingsAsset`** — **`enableConversationHistorySummarization`**,
  **`conversationHistoryRecentTokenBudgetOverride`**, **`conversationRolledSummaryMaxTokens`**;
  **`enableLlmContextCompaction`** moved into the same Inspector group (**Advanced → Chat history summarization**).
- **`CoreAISettingsAssetEditor`** — dedicated foldout + tooltips; LLM compaction toggle removed from the General foldout
  to avoid burying summarization options.
- **Dependency:** **`com.neoxider.coreai 1.6.1`** (portable summarization wiring +
  **`ConversationRolledSummaryLimiter`**).
- **Edit Mode:** **`AiOrchestratorHistoryEditModeTests`**, **`CoreAISettingsAssetEditModeTests`**,
  **`ConversationRolledSummaryLimiterEditModeTests`**.
- **Docs:** **`COREAI_SETTINGS.md`** (table + portable property names).

#### Package **`1.6.1`**.

## [1.6.0] - 2026-05-03

### Minor release — WebGL server-managed LLM (fetch SSE, auth refresh, settings)

- **`CoreAiSseFetch.jslib`** + **`FetchSseOpenAiTransport`** — when **`CoreAISettingsAsset.WebGlNativeStreaming`** is on
  in the **WebGL player**, **`MeaiLlmClient.CreateHttp`** uses **`fetch`** + **`ReadableStream`** for incremental SSE
  (Editor keeps **`HttpClient`**).
- **`SameOriginCredentials`** maps to **`credentials: 'same-origin'`** vs **`'include'`** on the fetch bridge.
- **`RefreshOnUnauthorizedDecorator`** — publishes **`LlmAuthExpired`** only when refresh fails; non-streaming path
  catches **`LlmClientException`** / **`AuthExpired`**; streaming uses **`MoveNextAsync`** for mid-stream auth errors;
  skips unsafe retry after visible text.
- **`LlmClientRegistry`** — per-profile **`ServerManagedApi`** clients wrapped with **`RefreshOnUnauthorizedDecorator`**
  (aligned with **`LlmPipelineInstaller`** fallback).
- **`ServerManagedCoreSettingsAdapter`** — relative **`ApiBaseUrl`** (`/api/...`) resolves against
  **`Application.absoluteURL`**.
- **`CoreAISettingsAsset`** — **`WebGlNativeStreaming`**, **`SameOriginCredentials`**; **`CoreAiChatService`** /
  **`CoreAiChatPanel`** respect native streaming on WebGL when the bridge is enabled.
- **`CoreAIProductionSettingsValidator`** — extended WebGL warnings (keys, streaming without native bridge,
  **`ClientLimited`** key leak).
- Portable **`com.neoxider.coreai`** — **`LlmRequestContext`**, **`LlmAuthContextRegistry`**, **`MeaiOpenAiChatClient`**
  header layering, **`LlmCompletionRequest.IdempotencyKey`**, **`IOpenAiHttpSettings.HeaderProvider`** (see core
  changelog).
- **Edit Mode:** **`MeaiLlmClientEditModeTests`** (idempotency); **`RefreshOnUnauthorizedDecoratorEditModeTests`**.
- **Dependency:** **`com.neoxider.coreai 1.6.0`**.

#### Package **`1.6.0`**.

## [1.5.29] - 2026-05-03

### `CoreAiChatPanel` — pluggable timeout bubble after cancel

- **`ResolveTimeoutMessage(bool stopRequestedByUser)`** — hosts may return **`null`** / empty to skip **`AddMessage`**
  when they already posted contextual diagnostics (e.g. watchdog + external stop).
- **`SendNonStreamingAsync`** — passes **`CancellationToken`** to **`SendMessageAsync`** so HTTP / orchestration
  timeouts can cancel the turn (WebGL non-streaming audit; no behavioral change beyond **`ResolveTimeoutMessage`**
  hook).
- **Dependency:** **`com.neoxider.coreai 1.5.29`** (lockstep).

#### Package **`1.5.29`**.

## [1.5.28] - 2026-05-02

### Drop legacy `PlayerChat` role string

- **Dependency:** **`com.neoxider.coreai 1.5.28`** — removes **`BuiltInAgentRoleIds.PlayerChat`**; use **`PlainChat`**
  or **`SmartChat`**.
- **Defaults:** **`CoreAiChatConfig`** / **`CoreAiChatPanel`** fall back to **`SmartChat`** when **`RoleId`** is unset.
- **Docs:** examples and routing tables updated (**`README_CHAT.md`**, **`COREAI_SINGLETON_API.md`**,
  **`QUICK_START.md`**, etc.).
- **Edit / Play tests:** assertions and routing manifests use **`SmartChat`** instead of **`PlayerChat`**.
- **PlayMode:** fixture renamed to **`SmartChatAndAINpcPlayModeTests`**; **`SmartChat_ClearHistory_Works`** validates
  **`InGameLlmChatService.ClearHistory()`** (replaces a mislabeled duplicate AINpc case).

#### Package **`1.5.28`**.

## [1.5.27] - 2026-05-02

### Two built-in chat agents: PlainChat and SmartChat

- **Dependency:** **`com.neoxider.coreai 1.5.27`** (new built-in chat roles and memory defaults).
- **Demo chat config:** **`CoreAiChatConfig_Demo.asset`** now uses `RoleId = SmartChat` (memory-enabled chat out of the
  box).
- **Docs:** updated chat-role guidance in **`Docs/AI_AGENT_ROLES.md`** and
  **`Runtime/Source/Features/Chat/README_CHAT.md`**.
- **Edit Mode tests:** updated built-in role and memory-policy expectations for `PlainChat` / `SmartChat`.

#### Package **`1.5.27`**.

## [1.5.26] - 2026-05-01

### Dependency: Core 1.5.26 — SSE HttpClient lifetime

- **`HttpClientOpenAiTransport`** streaming path no longer disposes **`HttpClient`** before the SSE body is consumed
  (fixes aborted stream / zero chunks right after HTTP 200).
- **Dependency:** **`com.neoxider.coreai 1.5.26`**.

#### Package **`1.5.26`**.

## [1.5.25] - 2026-05-01

### WebGL HTTP transport + scene guard

- **`UnityWebRequestOpenAiTransport`** — **`IOpenAiHttpTransport`** for **`UNITY_WEBGL && !UNITY_EDITOR`**
  (`UnityWebRequest`, non-SSE); **`MeaiLlmClient.CreateHttp`** selects it vs **`HttpClientOpenAiTransport`**.
- **`CoreAiWebGlLlmUnitySceneGuard`** — optional early-execution component to **`SetActive(false)`** **LLMUnity** roots
  on WebGL player so **LlamaLib** never initializes from scene objects.
- **Docs:** **`HTTP_TRANSPORT_SPEC.md`**, **`ARCHITECTURE.md`** (WebGL HTTP + guard), **`STREAMING_ARCHITECTURE.md`**
  (transports + simulated stream), **`TROUBLESHOOTING.md`** (CORS), **`DOCS_INDEX.md`**.
- **Edit Mode:** **`MeaiOpenAiWebGlTransportEditModeTests`** — non-SSE transport yields assistant text from full
  completion.
- **Dependency:** **`com.neoxider.coreai 1.5.25`**.

#### Package **`1.5.25`**.

## [1.5.24] - 2026-05-01

### Chat layout + docs

- **`CoreAiChatConfig`:** **`UseFullscreenChat`** (default **off**) — stretch the panel to nearly the full viewport with
  margins; **`CoreAiChatPanel`** applies class **`coreai-chat-fullscreen`** and the same stretch behaviour as
  small-screen auto layout. **`CoreAiChatLayoutOptionAttribute`** marks layout options for Inspector clarity / future
  drawers.
- **`CoreAiChat.uss`:** optional **`coreai-chat-fullscreen`** border-radius tweak.
- **Edit Mode:** **`CoreAiChatConfigEditModeTests`** asserts default fullscreen **off**.
- **Docs:** **`README_CHAT.md`**, **`STREAMING_ARCHITECTURE.md`** (HTTP SSE = **`HttpClient`**, paths, WebGL note).
- **Dependency:** **`com.neoxider.coreai 1.5.24`** (SSE parsing + logging in **`MeaiOpenAiChatClient`**).

#### Package **`1.5.24`**.

## [1.5.23] - 2026-05-01

### Portable HTTP client + EditMode coverage

- **Dependency:** **`com.neoxider.coreai 1.5.23`** — **`MeaiOpenAiChatClient`** in **`CoreAI.Core`** uses
  **`System.Net.Http.HttpClient`** (not **UnityWebRequest**).
- **Edit Mode:** **`MeaiOpenAiChatClientHttpEditModeTests`** — non-streaming success, HTTP 429 + **`Retry-After`**, SSE
  aggregation; asserts client assembly is **`CoreAI.Core`**.
- **Docs:** root **`README`**, **`COREAI_SETTINGS`**, **`ARCHITECTURE`**, **`DEVELOPER_GUIDE`**, **`PROJECT_ANALYSIS`**,
  **`CoreAiUnity/README`** — HTTP transport wording updated for **`HttpClient`**.

#### Package **`1.5.23`**.

## [1.5.22] - 2026-05-01

### VContainer — single `IAgentMemoryStore` registration

- **`RegisterCorePortable`:** optional **`suppressDefaultAgentMemoryStore`** (default **`false`**). When **`true`**, the
  portable layer does not register **`NullAgentMemoryStore`** as **`IAgentMemoryStore`**.
- **`RegisterConversationSummaryForCoreAiLifetimeScope`:** passes **`suppressDefaultAgentMemoryStore: true`** for both
  non-WebGL and WebGL branches so **`CoreAILifetimeScope`** remains the only place that registers
  **`IAgentMemoryStore`** for the Unity host (**`FileAgentMemoryStore`** on all players since **v1.6.19**, including
  WebGL; previously WebGL player used **`NullAgentMemoryStore`**). Fixes
  **`VContainerException: Conflict implementation type`** when building **`CoreAILifetimeScope`** (regression after
  **v1.5.21** WebGL memory registration).
- **Edit Mode:** **`CorePortableAgentMemoryRegistrationEditModeTests`** — suppress path yields a single
  **`IReadOnlyList<IAgentMemoryStore>`** entry; without suppress, portable Null + host File yields **two** list entries
  (VContainer does not throw on **Build** for distinct implementation types; duplicate **same** type e.g. WebGL double
  Null still throws). **`CoreAILifetimeScopeConversationStoreEditModeTests`** also asserts **`IAgentMemoryStore`** type.
- **Docs:** **`ARCHITECTURE.md`**, **`DGF_SPEC.md`**, **`COREAI_SETTINGS.md`**.
- **Dependency:** **`com.neoxider.coreai 1.5.22`**.

#### Package **`1.5.22`**.

## [1.5.21] - 2026-05-01

### WebGL, composition, diagnostics

- **`CoreAILifetimeScope`:** **`UNITY_WEBGL`** registers **`NullAgentMemoryStore`** +
  **`NullConversationTranscriptStore`** instead of **`FileAgentMemoryStore`** (avoids sync IndexedDB **`File.*`** for
  agent memory); conversation summaries remain in-memory as in v1.5.20.
- **`CoreAiChatService.IsStreamingEnabled`:** returns **`false`** when **`UNITY_WEBGL && !UNITY_EDITOR`** so HTTP chat
  uses the non-streaming path (see **`STREAMING_WEBGL_TODO.md`**).
- **`CoreAiChatPanel`:** **`ShouldUseStreamingForRole`** (default off on WebGL player).
- **Diagnostics:** **`CoreAi`**, **`CoreAiChatService`**, **`MessagePipeToolCallEventPublisher`** log resolver/publish
  failures with **`Debug.LogWarning`** instead of silent **`catch {}`**.
- **JSON:** **`FileAgentMemoryStore`** transcript JSON uses Newtonsoft; **`System.Text.Json.dll`** removed from
  **`CoreAI.Source`** and test asmdefs.
- **Constants:** **`OpenAiHttpConstants`**, **`CoreAiPersistentPaths`**; **`OpenAiHttpLlmSettings`** /
  **`MeaiOpenAiChatClient`** / **`CoreAISettingsAssetEditor`** use shared defaults.
- **Docs:** **`ARCHITECTURE.md`**, **`DGF_SPEC.md`** (Core asmdef vs VContainer), **`MEAI_TOOL_CALLING.md`** (IL2CPP
  **`CreateAIFunction`**), **`STREAMING_WEBGL_TODO.md`** (Solution C status).
- **Dependency:** **`com.neoxider.coreai 1.5.21`**.

#### Package **`1.5.21`**.

## [1.5.20] - 2026-05-01

### WebGL — `CoreAILifetimeScope` conversation summaries

- **`CoreAILifetimeScope`:** under **`UNITY_WEBGL`**, skips **`FileConversationSummaryStore`** and calls
  **`RegisterCorePortable(suppressDefaultConversationSummaryStore: false)`** so summaries use
  **`InMemoryConversationSummaryStore`**, avoiding synchronous **`File`** I/O on IndexedDB-backed
  **`persistentDataPath`** each chat turn.
- **`RegisterConversationSummaryForCoreAiLifetimeScope`:** internal helper used by **`Configure`** (documented on the
  type).
- **Docs:** **`ARCHITECTURE.md`** — Runtime Context (WebGL vs file-backed registration).
- **Edit Mode:** **`CoreAILifetimeScopeConversationStoreEditModeTests`** — compile-time WebGL contract + non-WebGL
  resolve of **`FileConversationSummaryStore`**.
- **Dependency:** **`com.neoxider.coreai 1.5.20`**.

#### Package **`1.5.20`**.

## [1.5.19] - 2026-05-01

### Context compaction — main system prompt vs auxiliary summarizer

- **Docs:** **[`MemorySystem.md`](Docs/MemorySystem.md)** — *Separation from the main system prompt* for
  **`EnableLlmContextCompaction`**: compaction calls use **`LlmContextCompactionOptions.SystemPrompt`** and transcript
  payload only; **`## Conversation Summary`** is merged into the **primary** turn afterward. **[
  `COREAI_SETTINGS.md`](Docs/COREAI_SETTINGS.md)** — chat history compaction section notes the same for Inspector users.
- **Edit Mode:** **[
  `ConversationContextCompactionEditModeTests`](Tests/EditMode/ConversationContextCompactionEditModeTests.cs)** —
  asserts **`ChatHistory`** null, default vs custom compaction **`SystemPrompt`**, payload headings, and that
  orchestrator-only marker / **`## Tool Contract`** never leak into compaction input.
- **Play Mode (`FastNoLlm`):** **[
  `LlmCompactionPerRolePlayModeTests`](Tests/PlayMode/FastNoLlm/LlmCompactionPerRolePlayModeTests.cs)** — records last
  auxiliary **`__CoreAI_ContextCompaction`** request and asserts **`ChatHistory`** null, **`DefaultSystemPrompt`**, and
  **`UserPayload`** shape.
- **Dependency:** **`com.neoxider.coreai 1.5.19`**.

#### Package **`1.5.19`**.

## [1.5.18] - 2026-04-30

### Offline client and docs

- **`OfflineLlmClient`:** conversational roles use **`OfflineCustomResponse`** only (no **`[Offline] <payload>`** echo);
  generic offline JSON drops the **`echo`** field. Log level **Info** for offline path.
- **Docs:** **`COREAI_SETTINGS.md`** (Offline table), **`DEVELOPER_GUIDE.md`**, **`TROUBLESHOOTING.md`** (offline/stub
  chat symptoms).
- **Edit Mode tests:** **`LlmConversationalRolePolicyEditModeTests`**, **`OfflineLlmClientEditModeTests`** (PlainChat /
  SmartChat / Teacher), **`AiOrchestratorRefactorEditModeTests`** (Chat vs non-chat failure paths, authority denied).
- **Dependency:** **`com.neoxider.coreai 1.5.18`**.

#### Package **`1.5.18`**.

## [1.5.17] - 2026-04-30

### Editor / MEAI — never probe `Application.isPlaying` off script main

- **`UnityMainThreadLlmAsyncMarshaler`:** gate **`Application.isPlaying`** reads with mirrored **`ManagedThreadId`**
  (**`Application.onBeforeRender`**); **`SubsystemRegistration`** no longer primes mirrors (**wrong thread risk**).
- **Dependency:** **`com.neoxider.coreai 1.5.17`**.

#### Package **`1.5.17`**.

## [1.5.16] - 2026-04-30

### Editor / MEAI — main-thread probe from thread pool

- **`UnityMainThreadLlmAsyncMarshaler`:** under **`UNITY_EDITOR`**, probes **`Application.isPlaying`** safely;
  **thread-pool** threads use a **`Application.onBeforeRender`** snapshot so Edit Mode tooling stays **inline** when
  **not playing** / unknown, while **Editor Play Mode** still **marshals** to the player loop (fixes **`get_isPlaying`
  off-main** + **`UnityMainThreadLlmAsyncMarshalerPlayModeTests`** coherence).
- **Edit Mode tests:**
  **`UnityMainThreadLlmAsyncMarshalerEditModeTests.InvokeAsync_FromThreadPool_CompletesWithAsyncAwait_AvoidsIsPlayingOnWorker`**.
- **Dependency:** **`com.neoxider.coreai 1.5.16`**.

#### Package **`1.5.16`**.

## [1.5.15] - 2026-04-30

### Portable Core fix (MEAI `ChatMessage.Contents`)

- Dependency **`com.neoxider.coreai 1.5.15`**: **`SmartToolCallingChatClient`** correctly observes native
  **`FunctionCallContent`** when **`Contents`** is the MEAI **`IList`** model (fixes **three inner iterations → max
  consecutive errors** behaviour in **`SmartToolCallingChatClientEditModeTests`**).

#### Package **`1.5.15`**.

## [1.5.14] - 2026-04-30

### Editor / Test Runner — MEAI tool marshaling without deadlocks

- **`UnityMainThreadLlmAsyncMarshaler`:** under **`UNITY_EDITOR`** when **`Application.isPlaying`** is **false**, skips
  **`UniTask.SwitchToMainThread`** and invokes the MEAI **`AIFunction`** factory **inline** (same thread as the calling
  continuation). Avoids **deadlock** when Edit Mode code blocks the managed **main thread** on **`Task.Wait` /
  `.Result`** while **`SmartToolCallingChatClient`** continuations use **`ConfigureAwait(false)`** on the **thread
  pool**.
- **Edit Mode tests:** **`UnityMainThreadLlmAsyncMarshalerEditModeTests`** (`Task.Run` + main-thread **`Wait`** +
  thread-pool **`InvokeAsync`**; sync-factory thread affinity).
- **Docs:** **`ARCHITECTURE.md`**, **`COREAI_SETTINGS.md`**, **`DEVELOPER_GUIDE.md`**, **`COREAI_SINGLETON_API.md`**;
  **`CoreAi` API** XML on **`AskAsync`** / class summary.
- **Dependency:** **`com.neoxider.coreai 1.5.14`**.

#### Package **`1.5.14`**.

## [1.5.13] - 2026-04-30

### Tests & documentation — threading contract

- **Edit Mode:** **`LlmAsyncMarshalerEditModeTests`**, **`CoreAISettingsToolMarshalerEditModeTests`**, extended
  **`ToolExecutionPolicyEditModeTests`** for **`ToolInvocationMarshaler`**.
- **Play Mode (`FastNoLlm`):** **`UnityMainThreadLlmAsyncMarshalerPlayModeTests`** verifies
  **`UniTask.SwitchToThreadPool`** then marshaler restores the Unity test thread’s **`ManagedThreadId`** inside the tool
  factory (inequality pre-check only when not **`UNITY_WEBGL`**).
- **Docs:** **`ARCHITECTURE.md`**, **`COREAI_SETTINGS.md`**, **`DEVELOPER_GUIDE.md`**, **`Tests/PlayMode/README.md`**.
- **Dependency:** **`com.neoxider.coreai 1.5.13`**.

#### Package **`1.5.13`**.

## [1.5.12] - 2026-04-30

### LLM / tools — main thread for `UnityWebRequest` and MEAI tools

`SmartToolCallingChatClient` keeps **`ConfigureAwait(false)`** on the inner loop (WebGL-friendly). After the first model
response, continuations can run on the **thread pool**, which breaks **`UnityWebRequest`** construction and
GameObject-based tools.

- **`MeaiOpenAiChatClient.GetResponseAsync`** / **`GetStreamingResponseAsync`** —
  **`await UniTask.SwitchToMainThread(PlayerLoopTiming.Update)`** at entry so every HTTP round-trip creates UWR on the
  player loop.
- **`UnityMainThreadLlmAsyncMarshaler`** — implements **`ICoreAISettings.ToolInvocationMarshaler`**;
  **`CoreAISettingsAsset`** returns this instance so tool bodies run on the main thread.
- **Dependency:** **`com.neoxider.coreai 1.5.12`**.

#### Package **`1.5.12`**.

## [1.5.11] - 2026-05-01

### Testing — Play Mode layout (3 suites + support DLLs)

Legacy single assembly **`PlayModeTest`** is replaced by:

| Assembly                                    | Folder                           | Role                                                                                                                                                                                                |
|---------------------------------------------|----------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **`CoreAI.Tests.PlayMode.FastNoLlm`**       | `Tests/PlayMode/FastNoLlm`       | **Fast** runs: stubs, **`CoreAiChatPanel`** smoke, Lua integration, orchestrator built-in roles with **`StubLlmClient`**, compaction gates — **no LLMUnity assembly reference** on this DLL.        |
| **`CoreAI.Tests.PlayMode.LlmVerification`** | `Tests/PlayMode/LlmVerification` | **LLM checks**: streaming/HTTP, tools, memory, chat service, full-pipeline resilience (**`Assert.Ignore`** when no backend). **`AiOrchestratorBuiltInRolesProductionLlmPlayModeTests`** lives here. |
| **`CoreAI.Tests.PlayMode.Scenarios`**       | `Tests/PlayMode/Scenarios`       | **Game-style** multi-step flows (crafting memory, multi-agent workflow, merchant scenario).                                                                                                         |

Support: **`CoreAI.Tests.PlayMode.Shared`** (`PlayModeTestAwait`, **`AiOrchestratorBuiltInRolesPlayModeHarness`**),
**`CoreAI.Tests.PlayMode.LlmInfra`** (`SharedLlmUnity`, **`PlayModeProductionLikeLlmFactory`**, **`TestAgentSetup`**,
teardown). Index: **`Tests/PlayMode/README.md`**.

- **Docs:** **`DEVELOPER_GUIDE.md`**, **`QUICK_START.md`**, **`DGF_SPEC.md`**, **`DOCS_INDEX.md`** (Crafting readme
  path).
- **Editor:** **`FixLlmUnityAsmdefWiring`** targets the three Play Mode asmdefs that include **`COREAI_HAS_LLMUNITY`**
  (not **FastNoLlm** / **Shared**).

#### Package **`1.5.11`**. Dependency **`com.neoxider.coreai 1.5.11`**.

## [1.5.10] - 2026-05-01

### Editor / player — responsive game during LLM HTTP wait

Polling **`UnityWebRequest`** on the main thread with **`await Task.Delay(0)`** could complete too eagerly and
**busy-wait** the player loop: the scene appeared frozen until the HTTP response returned.

- **`MeaiOpenAiChatClient`** — non-streaming and SSE poll loops now
  **`await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken)`** instead of **`Task.Delay(0)`**, so **Update /
  input / rendering** keep running while waiting for **`op.isDone`**.
- **`MeaiOpenAiChatClient`** — poll and retry **`await Task.Delay(...)`** paths stay **without**
  **`ConfigureAwait(false)`** so continuations remain compatible with **WebGL / main-thread UWR** rules.
- **`MeaiLlmClient.CompleteAsync`** / **`RoutingLlmClient.CompleteAsync`** — removed **`ConfigureAwait(false)`** on
  inner completion **`await`**s so post-LLM work stays on the Unity sync context where appropriate.

### UPM / tooling

- **`package.json`** — **`author`** block (`NeoXider` + repo URL) so Package Manager is not **Author unknown**.
- **Roslyn analyzer** **`CAIU001`** — warns on **`ConfigureAwait(false)`** in **`CoreAiUnity` Runtime/Editor** (deployed
  under **`Assets/CoreAiUnity/RoslynAnalyzers`**); **`Tools/build-analyzers.ps1`**,
  **`Tools/CoreAI.UnityAsyncAnalyzer.Tests`**.
- **EditMode** — **`RoslynAnalyzerDeploymentTests`**; test sources use classic namespace blocks for **C# 9**
  compatibility.

#### Package **`1.5.10`**. Dependency **`com.neoxider.coreai 1.5.10`**.

## [1.5.9] - 2026-04-30

### WebGL / single-threaded async — HTTP poll + MEAI completion chain

> **Update:** The **`UnityWebRequest`** poll implementation described in the first bullet below was **replaced in
> 1.5.10** by **`UniTask.Yield(PlayerLoopTiming.Update)`** and **no `ConfigureAwait(false)`** on the poll `await`s (see
> **1.5.10**). Portable Core items (**`SmartToolCallingChatClient`**, orchestrator, queue) from **com.neoxider.coreai
> 1.5.9** are unchanged.

Continuations that always capture `UnitySynchronizationContext` can stall after **`SmartToolCallingChatClient`** returns
a text response (logs show **Text response, stopping** but no **GetResponseAsync completed** in **`MeaiLlmClient`**).

- **`MeaiOpenAiChatClient`** — replace **`Task.Yield()`** in **`UnityWebRequest`** poll loops with
  **`await Task.Delay(0, ct).ConfigureAwait(false)`**; retry backoff **`Task.Delay(...).ConfigureAwait(false)`**
  (non-stream + stream paths).
- **`MeaiLlmClient.CompleteAsync`** — **`ConfigureAwait(false)`** on **`SmartToolCallingChatClient.GetResponseAsync`**.
- **Dependency:** **`com.neoxider.coreai 1.5.9`** (same semver as this package; portable changelog:
  **`SmartToolCallingChatClient`**, **`AiOrchestrator`**, **`QueuedAiOrchestrator`**, tools).

#### Package **`1.5.9`**.

## [1.5.8] - 2026-04-30

### LLM: visible assistant text for WebGL / HTTP completions

Some OpenAI-compatible providers return **no usable `ChatResponse.Text`** even though the JSON body carries text
(multimodal **`content` as an array**, or **`reasoning_content`** with empty **`content`**).
**`MeaiLlmClient.CompleteAsync`** would then return **`EmptyResponse`**, so logs could show
**`[SmartToolCall] Text response, stopping`** while the chat bubble never appeared.

- **`MeaiOpenAiChatClient.ParseResponse`** — parses **`message.content`** as string **or** array of parts (`text`
  fields); if still empty after stripping `<think>` / legacy blocks, uses **`reasoning_content`**. **Parsing uses
  `JObject.Parse`**: `DeserializeObject<Dictionary<string,object>>` left **`choices`** in a shape where **`as JArray`**
  was null, so **assistant text was always empty** in tests and at runtime.
- **`MeaiLlmClient.CompleteAsync`** — if **`response.Text`** is empty, concatenates **`TextContent`** from
  **`response.Messages`** via **`SmartToolCallingChatClient.ConcatenateAssistantTextContents`** (portable Core
  **1.5.6**).
- **EditMode tests:** `ParseCompletion_EmptyContent_UsesReasoningContent`,
  `ParseCompletion_ContentAsTextPartsArray_JoinsText`.
- **Dependency:** **`com.neoxider.coreai 1.5.6`**.

### Meta

- Package **`1.5.8`**.

## [1.5.7] - 2026-04-30

### WebGL: chat stack main-thread affinity (orchestrator `ConfigureAwait(false)`)

Orchestrator / LLM pipeline resumes on thread-pool continuations in several places. In **WebGL** that can leave
**`CoreAiChatPanel`** and **`CoreAi.AskAsync`** callers past `RunTaskAsync` **off** the Unity player loop so logs show
`SmartToolCall` complete but **UI Toolkit** never updates.

- **`CoreAiChatService.SendMessageAsync`** — after **`RunTaskAsync`**,
  **`await UniTask.SwitchToMainThread(PlayerLoopTiming.Update)`** before returning (no-op if already on main thread).
- **`CoreAi.AskAsync`** — removed **`ConfigureAwait(false)`** so the default sync-context capture applies to
  Unity-hosted code.
- **`CoreAiChatPanel.RunAgentTurnAsync`** — **`OperationCanceledException`** / general **`catch`**:
  **`SwitchToMainThread`** before **`AddMessage`**; **`finally`** uses **`PlayerLoopTiming.Update`** explicitly.
- **`CoreAiChatPanel.SendNonStreamingAsync`** — **`SwitchToMainThread`** uses **`PlayerLoopTiming.Update`** +
  **`CancellationToken.None`** for the post-HTTP marshal (avoid spurious cancel while switching); **`finally`**
  unchanged pattern with explicit timing.
- **`CoreAiChatPanel.SendStreamingAsync`** — **`#if UNITY_WEBGL`**: **`SwitchToMainThread`** at **each** streamed chunk
  before UI mutations (and again before **`OnResponseReceived`**); **`finally`** marshals before **`FinishStreaming`** /
  **`HideTypingIndicator`** (all platforms).

### Meta

- Package **`1.5.7`**. Dependency **`com.neoxider.coreai 1.5.5`**.

## [1.5.6] - 2026-04-30

### Fixed / hardening — chat panel main thread (WebGL / async continuations)

- **`CoreAiChatPanel.RunAgentTurnAsync`** — outer `finally` now **`await UniTask.SwitchToMainThread`** (best-effort;
  warning on failure) before **`FinishStreaming`**, **`HideTypingIndicator`**, **`_isSending = false`**, and send-button
  refresh, so the **streaming/agent** path matches the non-streaming marshaling story (UI Toolkit must not be mutated
  from arbitrary thread-pool continuations after HTTP).
- **`CoreAiChatPanel.SendNonStreamingAsync`** — **`try`/`finally`** structure: always
  **`await UniTask.SwitchToMainThread`** in `finally` before a defensive **`HideTypingIndicator`**; empty
  **`FormatResponseText`** result shows the configured **“no response”** line (same as empty raw body) and does not fire
  completion callbacks with empty text.

### Meta

- Package **`1.5.6`**. Dependency **`com.neoxider.coreai 1.5.5`**.

## [1.5.5] - 2026-04-29

### Tests: non-streaming chat panel (WebGL-relevant path)

- **PlayMode:** `CoreAiChatPanelNonStreamingPlayModeTests` — `SubmitMessageFromExternalAsync` with **streaming off**,
  stub `CoreAiChatService` / `IAiOrchestrationService`, **no** `UIDocument`: asserts **`OnAiResponseCompleted`**, return
  text, and **`_isSending == false`** after the turn; second case overrides **`FormatResponseText`** to empty and
  asserts **null** result and **no** completion fire (matches “No response” UI path).
- **Dependency:** unchanged **`com.neoxider.coreai 1.5.5`**.

### Meta

- Package **`1.5.5`**. Dependency **`com.neoxider.coreai 1.5.5`**.

## [1.5.4] - 2026-04-29

### WebGL / browser: chat UI after non-streaming LLM turns

- **`CoreAiChatPanel.RunAgentTurnAsync`** — `finally` now **`await UniTask.SwitchToMainThread`** before
  `HideTypingIndicator`, reset of `_isSending`, and send-button refresh so UI Toolkit updates always run on the Unity
  player loop (WebGL runs inside the browser; continuations after HTTP must not mutate `VisualElement` off-thread).
- **`CoreAiChatPanel.SendNonStreamingAsync`** — after **`SendMessageAsync`**, **`await UniTask.SwitchToMainThread`**
  before hiding typing and appending the assistant bubble; nested `try`/`finally` also switches before a defensive
  **`HideTypingIndicator`**.
- **Empty formatted replies** — if **`FormatResponseText`** yields empty text, show **`No response.`** (same as empty
  raw response) instead of an empty bubble.
- **Dependency:** bumped to **`com.neoxider.coreai 1.5.5`**.

### Meta

- Package **`1.5.4`**. Dependency **`com.neoxider.coreai 1.5.5`**.

## [1.5.3] - 2026-04-30

### LLM-assisted context compaction wiring

- **`ConversationContextManagerFactories.Create`** — wired into **`RegisterCorePortable`** so **`CoreAILifetimeScope`**
  honours **`ICoreAISettings.EnableLlmContextCompaction`** without moving logic out of Core.
- **`SelectingConversationContextManager`** — registered when global compaction is enabled; each request selects LLM vs
  deterministic rollup via **`ConversationContextBuildArgs.UseLlmContextCompaction`** (from
  **`AgentMemoryPolicy.RoleMemoryConfig`**).
- **Per-role defaults:** built-in **`Creator`**, **`Analyzer`**, **`AINpc`**, **`PlainChat`**, **`SmartChat`**,
  **`Merchant`**, **`CoreMechanicAI`** default **on**; **`Programmer`** defaults **off** (deterministic only). Override
  via **`AgentBuilder.WithLlmContextCompaction(bool)`**.
- **EditMode tests:** `ConversationContextCompactionEditModeTests` (factory routing, selecting wrapper, LLM
  skip/invoke), `LlmCompactionPerRoleEditModeTests` (orchestrator per-role gate with `SplitCountingLlm`, `AgentBuilder`
  API).
- **PlayMode tests:** `LlmCompactionPerRolePlayModeTests` (same gates under Unity lifecycle with stub LLM).
- **`ARCHITECTURE.md`** — updated context manager narrative.
- **`README.md`** — documents v1.5.3 features including LLM-assisted compaction and `AgentBuilder` API.
- **Editor onboarding** — **`CoreAI → Setup → Install Git Dependencies`** merges missing Git UPM entries into
  `Packages/manifest.json`; scene menu **`CoreAI → Setup → Create Bare Scene (advanced)`** supersedes the old root
  **`CoreAI → Create Scene Setup`** path; **`CoreAISettingsAsset` Inspector** shows **Essentials** + collapsed
  **Advanced** (global LLM compaction toggle under Advanced → General).
- **README / README_RU** — Quick Start documents the manifest menu shortcut, Chat Demo vs bare scene, and clarifies that
  detailed Markdown guides ship in English.
- **Documentation** — **`EXAMPLES.md`**, **`AGENT_BUILDER.md`**, **`QUICK_START.md`**, **`COREAI_SINGLETON_API.md`**
  steer beginners toward **`WithAction`** before custom **`ILlmTool`**.
- **EditMode tests:** `AgentBuilderEditModeTests` coverage for **`ValidateOnBuild`** / compaction gate / built-in-role
  prompt fallback.
- **Dependency:** bumped to **`com.neoxider.coreai 1.5.3`**.

### Meta

- Package **`1.5.3`**. Dependency **`com.neoxider.coreai 1.5.3`**.

## [1.5.2] - 2026-04-30

### Context & persistence wiring

- **`RegisterCorePortable()`** registers default **`InMemoryConversationSummaryStore`**; **`CoreAILifetimeScope`**
  registers **`FileConversationSummaryStore`**, then
  **`RegisterCorePortable(suppressDefaultConversationSummaryStore: true)`**
  (`persistentDataPath/CoreAI/ConversationSummaries`).
- **`FileAgentMemoryStore`** now exposes **`IConversationTranscriptStore`** (structured transcript JSON + lazy
  migration).
- **`MeaiOpenAiChatClient`** maps HTTP **413** and common context-overload payloads to
  **`LlmErrorCode.ContextLengthExceeded`**.
- **EditMode tests:** `AiOrchestratorHistoryEditModeTests` context-overflow retry
  (`RunTaskAsync_RetriesOnce_OnContextLengthExceeded`), `FileConversationSummaryStoreEditModeTests`.
- **`ARCHITECTURE.md`**, **`MemorySystem.md`** — budget/summary/transcript narrative.
- **Dependency:** bumped to **`com.neoxider.coreai 1.5.2`**.

### Meta

- Package **`1.5.2`**. Dependency **`com.neoxider.coreai 1.5.2`**.

## [1.5.1] - 2026-04-30

### 🛡️ WebGL Stability: UniTask-based timeout + error propagation

- **`CoreAiChatService.SendMessageAsync`** / **`SendMessageStreamingAsync`** — timeout is now enforced at the Unity
  layer via **`CancelAfterSlim`** (`Cysharp.Threading.Tasks`), which uses Unity's `PlayerLoop` and is fully compatible
  with WebGL's single-threaded execution model. Previously, timeout relied on `CancellationTokenSource.CancelAfter`
  (backed by `System.Threading.Timer`), which hangs indefinitely in WebGL/Emscripten.
- **Error propagation** — `SendMessageAsync` no longer swallows exceptions with a `catch` block that returned `null`.
  Errors now propagate to `CoreAiChatPanel`, which displays the error message to the user instead of a generic "No
  response."
- **Dependency:** bumped to **`com.neoxider.coreai 1.5.1`** (retry multiplier fix, `CancelAfter` removal from
  orchestrator and decorator).

### Meta

- Package **`1.5.1`**. Dependency **`com.neoxider.coreai 1.5.1`**.

## [1.5.0] - 2026-04-30

### 🏗️ Architecture: Portable LLM pipeline decoupling

Migrated core LLM pipeline components from `CoreAI.Source` (Unity-dependent) to `CoreAI.Core` (portable,
`noEngineReferences: true`). These classes now run in any .NET host without `UnityEngine`.

#### Moved to `CoreAI.Core` (`CoreAI.Infrastructure.Llm` namespace)

- **`LoggingLlmClientDecorator`** — LLM request/response logging, retry with exponential backoff, prompt budget
  diagnostics. Now uses `ILog` (portable) instead of `IGameLogger` (Unity).
- **`ToolExecutionPolicy`** — duplicate detection, consecutive-error tracking, per-call `[ToolCall]` diagnostics. Now
  uses `ILog`, `IToolCallEventPublisher`, `IToolExecutionNotifier` instead of Unity-specific `IGameLogger`,
  `GlobalMessagePipe`, `CoreAi.NotifyToolExecuted`.
- **`SmartToolCallingChatClient`** — MEAI `IChatClient` wrapper with automatic tool-call loop, text-based extraction
  fallback, and error tracking. Now uses `ILog` and portable `LlmToolCallTextExtractor`.
- **`ClientLimitedLlmClientDecorator`** — per-session request/prompt-size limits (already had no engine dependencies).

#### New portable abstractions (`CoreAI.Core`)

- **`ILlmPreflightAnnotator`** — replaces hard type-check against `RoutingLlmClient` in `LoggingLlmClientDecorator`.
- **`IToolCallEventPublisher`** + `NullToolCallEventPublisher` — portable contract for tool-call lifecycle events.
- **`IToolExecutionNotifier`** + `NullToolExecutionNotifier` — portable contract for tool execution subscriber
  notification.

#### New Unity-side adapters (`CoreAI.Source`)

- **`MessagePipeToolCallEventPublisher`** — bridges `IToolCallEventPublisher` to `GlobalMessagePipe`.
- **`CoreAiToolExecutionNotifier`** — bridges `IToolExecutionNotifier` to `CoreAi.NotifyToolExecuted`.
- **`RoutingLlmClient`** — now implements `ILlmPreflightAnnotator`.

#### Breaking changes

- `LoggingLlmClientDecorator` constructor: `IGameLogger` → `ILog`.
- `ToolExecutionPolicy` constructor: `IGameLogger` → `ILog`, adds optional `IToolCallEventPublisher` +
  `IToolExecutionNotifier`.
- `SmartToolCallingChatClient` constructor: `IGameLogger` → `ILog`, adds optional `IToolCallEventPublisher` +
  `IToolExecutionNotifier`.

#### Tests

- All EditMode tests updated to use `ILog` / `NullLog.Instance` instead of `IGameLogger` stubs.
- **`MessagePipeEventPublishingEditModeTests`** — 12 new tests verifying all 8 MessagePipe event types:
    - Bootstrap & broker smoke (7 event types publish/subscribe roundtrip + idempotency).
    - `ToolExecutionPolicy` → `MessagePipeToolCallEventPublisher` integration (success, fail, throw, not-found, batch).
    - `SmartToolCallingChatClient` end-to-end (non-streaming tool lifecycle).
    - Streaming/non-streaming parity (identical event counts and tool names).
    - VContainer child scope subscription (parent publishes, child receives all 8 types).
    - `ApplyAiGameCommand` roundtrip via VContainer.

#### Documentation

- `ARCHITECTURE.md` — updated MessagePipe boundary to describe `IToolCallEventPublisher` →
  `MessagePipeToolCallEventPublisher` adapter chain.
- `STREAMING_ARCHITECTURE.md` — updated file paths for `ToolExecutionPolicy` and `SmartToolCallingChatClient` (now in
  `CoreAI.Core`); updated notification row.
- `DEVELOPER_GUIDE.md` — updated assembly table, section 3.3 Tool Call Observability, **new section 3.4 Logging
  Architecture** (ILog vs IGameLogger), guide version 1.5.
- `TESTING_TOOL_CALLING.md` — added `MessagePipeEventPublishingEditModeTests`, new "Gotcha: dual logging system"
  section.
- `TOOL_CALL_SPEC.md` — engine-agnostic pattern updated for v1.5.0.
- `GameTemplateGuides/02_AiOrchestration.md` — updated for portable `LoggingLlmClientDecorator`, added tool-call
  lifecycle point.
- `GameTemplateGuides/03_AgentRolesAndProfiles.md` — debugging section updated for `ILog` / MessagePipe events.
- `CoreAI/CHANGELOG.md` — added v1.5.0 entry.

#### Fixes

- `ToolCallStreamingParityPlayModeTests.SpyLogger` — now implements both `IGameLogger` and `ILog`; sets
  `Log.Instance = spy` so `[ToolCall]` diagnostic lines are captured. Added `[TearDown]` to reset `Log.Instance`.
- `LoggingLlmClientDecoratorEditModeTests` — removed dead `AllOnSettings : IGameLogSettings` stub (leftover from
  pre-1.5.0).
- `CoreAI.Core/AssemblyInfo.cs` — added `InternalsVisibleTo("CoreAI.Tests")` for EditMode test access to `internal`
  helpers.
- `CoreAI.Tests.asmdef` — added `MessagePipe.VContainer` assembly reference.

### Meta

- Package **`1.5.0`**. Dependency **`com.neoxider.coreai 1.5.0`**.

## [1.4.1] - 2026-04-30

### 🐛 Fix: `IAgentMemoryStore` not propagated to HTTP clients

- **`LlmPipelineInstaller.BuildHttpClient`** — now accepts and forwards `IAgentMemoryStore` to `OpenAiChatLlmClient` and
  `ServerManagedLlmClient`.
- **Root cause:** `BuildHttpClient` was called without `memoryStore` in all HTTP execution modes (`ClientOwnedApi`,
  `ClientLimited`, `ServerManagedApi`, and `Auto` HTTP fallback). The memory tool's `AIFunction` was never bound in
  `MeaiLlmClient`, causing tool calls to `memory` to be silently stripped from streaming output.
- **Impact:** `memory` tool now works correctly in all LLM execution modes, not just `LocalModel`.
- **`TryResolveHttpApiClient`** — also updated to propagate `memoryStore`.
- **Test:** `LlmPipelineInstallerEditModeTests.BuildHttpClient_PassesMemoryStore_ToOpenAiChatLlmClient`.

## [1.4.0] - 2026-04-30

### 🛡️ Resilience: HTTP retry with Retry-After + exponential backoff

Production-grade HTTP retry at the transport layer, independent of the tool-calling retry loop.

- **`MeaiOpenAiChatClient.BuildHttpException`** — parses `Retry-After-Ms` header (millisecond precision, used by Azure /
  LiteLLM) with priority over `Retry-After` (seconds). Both convert to `LlmClientException.RetryAfterSeconds`.
- **`LoggingLlmClientDecorator`** — new retry loop for `RateLimited` (429) and `BackendUnavailable` (5xx):
    - Attempts: `settings.MaxLlmRequestRetries` (injected via `LlmPipelineInstaller`).
    - Delay: server `Retry-After` header → exponential backoff `2s → 4s → 8s → 16s → 30s` (capped).
    - Log: `LLM ↺ traceId=… | RateLimited — retry 1/2 after 30s`.
    - Tool-call errors are **not affected** — same immediate, count-based retry as before.
- **`LlmPipelineInstaller`** — passes `settings.MaxLlmRequestRetries` to `LoggingLlmClientDecorator`.

### 🔧 Resilience: TryRepairToolName — automatic tool name casing repair

Automatic tool name casing repair — model writes `MEMORY` instead of `memory`, system silently fixes it before
execution.

- **`ToolExecutionPolicy.TryRepairToolName`** — case-insensitive lookup among registered `ILlmTool` names. Returns a new
  `FunctionCallContent` with the corrected name, or `null` if the tool is genuinely unknown.
- Called in `ExecuteSingleAsync` before `AIFunction` resolution — completely transparent to calling code.
- When no tools are registered (e.g. tools only in `ChatOptions`), skips repair and passes through.
- On unknown tool: structured error with available tool names for model self-correction.

### 🧪 Tests

**EditMode (12 new tests):**

- `TryRepairToolName_ExactMatch_ReturnsSameFc` — exact match passes through.
- `TryRepairToolName_WrongCase_ReturnsRepaired` — `MEMORY` → `memory`.
- `TryRepairToolName_MixedCase_ReturnsRepaired` — `Spawn_Quiz` → `spawn_quiz`.
- `TryRepairToolName_UnknownTool_ReturnsNull` — genuinely unknown tool.
- `TryRepairToolName_NullFc_ReturnsNull` — null guard.
- `ExecuteSingle_WrongCaseName_IsRepaired` — end-to-end: `MEMORY` executes successfully.
- `ExecuteSingle_TrulyUnknownTool_ReturnsFailed` — error with available tool list.
- `ComputeBackoff_ExponentialCurve_CappedAt30` — backoff curve: `2→4→8→16→30`.
- `ToolCallInMiddleOfLongText_PrefixAndSuffixPreserved`.
- `CodeBlockFollowedByRealToolCall_OnlyRealCallExtracted`.
- `ToolCallWithArrayArguments_ExtractedCorrectly`.
- `CleanedText_IsTrimmable_NoLeadingTrailingJson`.

**PlayMode (3 new hybrid real-LLM tests — `ToolNameRepairPlayModeTests.cs`):**

- `WrongCasing_Repair_ToolExecuted_RealLlmContinues` — scripted `MEMORY` → repair → tool executes → real LLM responds.
- `UnknownTool_ErrorFedBack_RealLlmSelfCorrects` — scripted unknown tool → error in chat history → real LLM
  self-corrects.
- `MixedCaseWithTextPrefix_ToolRepaired_TextPreserved` — `"Working on it... {\"name\":\"Memory\",...}"` → repair +
  prefix preserved.

### Coverage matrix

All changes work across **every LLM mode**: `Auto`, `Local Model`, `Client Owned Api`, `Client Limited`,
`Server Managed Api`. All modes delegate internally to `MeaiLlmClient` → `SmartToolCallingChatClient` →
`ToolExecutionPolicy`.

### Meta

- Package **`1.4.0`**. Dependency **`com.neoxider.coreai 1.4.0`** (bumped — adds `TryRepairToolName`, retry backoff).

### Tool-calling test coverage: chain, parallel, native+text, fail/success reset

Adds the scenarios that the 1.3.0 fix did not pin down explicitly. Code paths from 1.3.0 are unchanged — these tests
guard the **edges** so future regressions in any one of them surface fast.

- **`ToolCallExtractionParityEditModeTests.NonStreaming_ChainOfTwoToolsThenText_ExecutesBothAndStripsAll`** — model
  emits `tool_a → tool_b → "Done."` across three iterations (text-shape JSON each time). Both tools execute exactly
  once, both traces captured in order, the final assistant text contains `"Done."` and **neither** tool's JSON.
- **`ToolCallExtractionParityEditModeTests.NonStreaming_TwoParallelToolCalls_BothExecuteInSameIteration`** — single
  response returns two native `FunctionCallContent` items. `ToolExecutionPolicy.ExecuteBatchAsync` runs both; trace list
  has both with `source=native`; loop terminates after the second iteration's text reply.
- **`ToolCallExtractionParityEditModeTests.NonStreaming_NativeToolCallWithTextPrefix_NativeWins_TextNotLeaked`** —
  response has both a `TextContent` containing pseudo-JSON and a real `FunctionCallContent`. Native path takes priority
  (text-extraction is gated on `nativeCalls.Count == 0`), so no phantom call is invented from the prefix.
- **`ToolCallExtractionParityEditModeTests.Streaming_FailureThenSuccess_ResetsConsecutiveErrorsAndContinues`** — flaky
  tool fails on iteration 1, succeeds on iteration 2 (different args), text on iteration 3. Confirms
  `ToolExecutionPolicy.RecordSuccess()` resets the counter so the third turn doesn't trip max-errors. Final `IsDone`
  chunk carries `[fail, success]` traces and `Error == null`.

### Meta

- Package **`1.3.1`**. Dependency **`com.neoxider.coreai 1.3.0`** (unchanged — this is a tests-only release).

## [1.3.0] - 2026-04-30

### Tool calling: stream/non-stream parity + diagnostics

Unifies the tool-calling cycle so providers emitting tool calls as **JSON-in-text** (Ollama, llama.cpp, LM Studio, some
Qwen builds) behave identically across streaming and non-streaming paths. Production symptom: `memory` tool emitted as
text after a goodbye line, JSON leaked into the chat panel, no persistence happened.

- **`SmartToolCallingChatClient.GetResponseAsync`** — non-streaming loop now also scans every `MEAI.TextContent` in the
  response for tool-call JSON and feeds the resulting `FunctionCallContent` through the same `ToolExecutionPolicy` path
  as native calls. The cleaned text replaces the raw assistant text on the next iteration so the model does not see its
  own JSON twice. Public read-only **`LastExecutedToolCalls`** mirrors what the streaming path returns.
- **`MeaiLlmClient.CompleteStreamingAsync`** — extraction gate switched from "AIFunction count > 0" to "request.Tools
  count > 0". When a tool was *requested* but no AIFunction was bound (e.g., `MemoryLlmTool` with
  `IAgentMemoryStore == null`), the loop now strips the JSON, logs a warning, and emits cleaned text instead of leaking
  the raw tool call. A startup warning fires once when this mismatch is detected.
- **`MeaiLlmClient.BuildAIFunctions`** — now logs a warning when `MemoryLlmTool` is requested for a role but
  `_memoryStore` is `null`, instead of silently dropping it.
- **`AiOrchestrator`** (defense-in-depth) — both sync and streaming paths now run
  **`LlmToolCallTextExtractor.StripForDisplay`** on the assistant text before persisting to chat history or publishing
  **`ApplyAiGameCommand`**. Logs `tool-call JSON leaked through extraction; stripped for chat/envelope` if the strip
  changed anything.

### Diagnostics: per-call log line + tail summary

- **`ToolExecutionPolicy`** — emits a dedicated `[ToolCall]` log line after every tool invocation (native,
  text-extracted, missing, duplicate). Format:
  `[ToolCall] traceId=… role=… tool=memory status=OK dur=12ms args={…} result=…`. Honours
  **`ICoreAISettings.LogToolCalls`** / `LogToolCallArguments` / `LogToolCallResults` independently of the verbose
  `LogMeaiToolCallingSteps` switch.
- **`LlmToolCallTrace`** (new portable struct in `CoreAI.Ai`) — one `(name, success, durationMs, source)` record per
  call. Source is one of `native` / `text` / `duplicate` / `missing`.
- **`LlmCompletionResult.ExecutedToolCalls`** / **`LlmStreamChunk.ExecutedToolCalls`** — same trace list, populated for
  both paths (final chunk only on streaming).
- **`LoggingLlmClientDecorator`** — appends `tools=[memory(ok,12ms),other(fail,0ms,duplicate)]` to the final `LLM ◀`
  line. Empty tail when no tools fired so plain text turns stay one-line.

### Portable extractor

- **`CoreAI.Ai.LlmToolCallTextExtractor`** (new in `com.neoxider.coreai 1.3.0`) — engine-agnostic `TryExtract` /
  `StripForDisplay`, available to anything that depends on the portable core. Existing
  **`MeaiLlmClient.TryExtractToolCallsFromText`** / `StripEmbeddedToolCallJsonForDisplay` keep their public surface for
  backward compatibility.

### Tests

- **EditMode:** `ToolCallExtractionParityEditModeTests` — non-streaming text-shaped tool execution + strip; missing-tool
  synthetic trace; streaming JSON-strip when AIFunction not bound; pass-through when no tools requested;
  `FormatExecutedTools` rendering; portable-extractor multi-match.

### Meta

- Package **`1.3.0`**. Dependency **`com.neoxider.coreai 1.3.0`** (bumped — adds `LlmToolCallTextExtractor` and
  `LlmToolCallTrace` / `ExecutedToolCalls`).

## [1.2.6] - 2026-04-30

### Composition: `GlobalMessagePipe` in minimal PlayMode fixtures

- **`GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics`** — registers MessagePipe brokers for
  `LlmRequestStarted` / `LlmRequestCompleted` / `LlmUsageReported` / `LlmToolCallStarted` / `LlmToolCallCompleted` /
  `LlmToolCallFailed` / `LlmBackendSelected` and calls **`GlobalMessagePipe.SetProvider`** when no provider exists yet.
  **`ToolExecutionPolicy`** otherwise skips publishing tool-call events (`GlobalMessagePipe.IsInitialized` guard).
- **`TestAgentSetup.Initialize`** — invokes the bootstrap at start so PlayMode tests without `CoreAILifetimeScope` can
  subscribe to **`GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()`** and observe real tool traffic.
- **`TestAgentSetup` orchestrator** — uses **`CoreAISettingsAsset.Instance`** (when present) as **`ICoreAISettings`**
  for `AiOrchestrator` so timeouts and logging flags match the HTTP/MEAI client settings.
- **PlayMode:** `AgentMemoryOpenAiApiPlayModeTests` — verbose LLM logging toggle, explicit `AgentMemoryState.Memory`
  assertions (non-empty write, append preserves baseline + marker, clear removes row), orchestrator reply logging.
- **EditMode:** `GlobalMessagePipeMinimalBootstrapEditModeTests` — idempotent bootstrap + publish/subscribe smoke for
  `LlmToolCallCompleted`.
- **Docs:** `ARCHITECTURE.md`, `DEVELOPER_GUIDE.md` — note bootstrap + PlayMode `TestAgentSetup` behaviour.
- Package **`1.2.6`**. Dependency **`com.neoxider.coreai 1.2.1`** (unchanged).

## [1.2.5] - 2026-04-30

### Chat: hide leaked tool-call JSON in assistant bubble (LLMUnity / text-shaped tools)

- **`MeaiLlmClient.TryExtractToolCallsFromText`** — second pass runs **`FindToolCallJsonSpans`** on **raw** assistant
  text when the first pass (which ignores brace characters inside fenced `` ``` `` blocks ) finds nothing, so JSON
  wrapped as `` ```json ... ``` `` is discoverable again and tools still execute in-stream.
- **`MeaiLlmClient.StripEmbeddedToolCallJsonForDisplay`** — host UI can strip any remaining leaked JSON using the same
  rules (no tool execution).

### Meta

- Package **`1.2.5`**. Dependency **`com.neoxider.coreai 1.2.1`** (unchanged).

## [1.2.4] - 2026-04-29

### Docs + tests: custom chat roles and `ToolsOnly`

- **`README_CHAT.md`** — section *Custom roles — not locked to “one persona”* (`CoreAiChatConfig.RoleId`, registering
  multiple roles, **`AgentMode.ToolsOnly`** expectations, host-only `BuildAiTaskRequest` policy, EN + RU `<details>`
  summary). Cross-links to tool policy and streaming/tool sections.
- **EditMode:** `CoreAiChatPanelBuildRequestEditModeTests` — default `BuildAiTaskRequest` shape (`RoleId`, `Hint`,
  `SourceTag`, `AllowedToolNames` null) and subclass allowlist injection.
- **PlayMode:** `CoreAiChatPanelBuildRequestPlayModeTests` — same checks in a player frame (no LLM; complements EditMode
  for lifecycle/domain differences).
- Package **`1.2.4`**. Dependency **`com.neoxider.coreai 1.2.1`** (unchanged).

## [1.2.3] - 2026-04-29

### Docs: chat host hook for tool policy (`BuildAiTaskRequest`)

- **`CoreAiChatPanel.BuildAiTaskRequest(string, string)`** — clarified in xmldocs: default minimal `AiTaskRequest`
  (`RoleId` + `Hint` + `SourceTag=Chat`); hosts override to inject **tool policy** (`AllowedToolNames`,
  `ForcedToolMode`, `RequiredToolName`, etc.). The same override is used for **typed UI sends** and
  **`SubmitMessageFromExternalAsync`** (both build the request through this method).
- **`README_CHAT.md`** — new subsection *Custom `AiTaskRequest` (tool policy)* describing the override pattern and
  parity with streaming / orchestrator.
- **`IChatRequestConfigurator`** — xmldocs corrected: no longer reference non-existent
  `CoreAiChatExternalSubmitOptions.ConfigureRequest` or claim registration on `CoreAiChatPanel`; the interface remains a
  **preview** contract for future DI-style wiring; until then **`BuildAiTaskRequest`** is the supported extension point.
- Package **`1.2.3`**. Dependency **`com.neoxider.coreai 1.2.1`** (unchanged).

## [1.2.2] - 2026-04-29

### Streaming parity + `AllowedToolNames` empty = no tools

- **`CoreAi.StreamChunksAsync(AiTaskRequest, CancellationToken)`** — forwards to
  `CoreAiChatService.SendMessageStreamingAsync` so hosts pass `AllowedToolNames` / `ForcedToolMode` on streaming turns.
- Depends on **`com.neoxider.coreai 1.2.1`** (orchestrator: empty allowlist strips tools; see Core CHANGELOG).
- **EditMode:** `AiOrchestratorHistoryEditModeTests` — empty allowlist + sync vs streaming tool parity;
  `CoreServicesInstallerEditModeTests` — TearDown no longer calls `SetProvider(null)`.

## [1.2.1] - 2026-04-29

### WebGL packaging + DI regression test

- **UPM `link.xml`** at package root `Assets/CoreAiUnity/link.xml` (the monorepo file `Assets/link.xml` is **not**
  inside `path=Assets/CoreAiUnity`, so consumers need the copy in the package folder).
- **EditMode:**
  `CoreServicesInstallerEditModeTests.RegisterCore_Builds_AndResolves_IAiGameCommandSink_As_MessagePipeSink` — guards
  `RegisterCore` + factory-registered `IAiGameCommandSink` against VContainer constructor-analysis failures on IL2CPP.
- **Docs:** WebGL / IL2CPP note in `DEVELOPER_GUIDE.md` §2.1.
- Package **`1.2.1`**. Dependency **`com.neoxider.coreai 1.2.0`** (unchanged).

## [1.2.0] - 2026-04-29

### WebGL / IL2CPP DI

- **`MessagePipeAiCommandSink`** — registered via an explicit factory in `CoreServicesInstaller` so VContainer does not
  rely on constructor metadata analysis (fixes `VContainerException: Type does not found injectable constructor` on
  WebGL builds). `[Preserve]` on the sink and `link.xml` entry for `CoreAI.Source` avoid managed-code stripping edge
  cases.

### Host-game orchestration support

- Added Unity DI registration for the default tool-call history and no-op agent trace sink.
- Added EditMode coverage for per-role runtime context, allowed tool filtering, chat-only tool suppression, scripted LLM
  responses, structured tool result envelopes, and tool-call history.
- Package **`1.2.0`**. Dependency **`com.neoxider.coreai 1.2.0`**.

## [1.1.0] - 2026-04-29

### Portable LLM routing adapter

- ✨ **Manifest to core route table** — `LlmRoutingManifest` now converts profiles and rules into portable
  `LlmRouteTable`.
- 🔧 **Registry uses core resolver** — `LlmClientRegistry` keeps Unity-specific client construction, but route matching
  now goes through `CoreAI.Core` `LlmRouteResolver`.
- ✨ **Production policy surface** — Unity can now build on core entitlement, usage, auth context, and provider error
  contracts while keeping ScriptableObjects, VContainer, HTTP/SSE, and LLMUnity in the Unity package.
- 🧪 **EditMode coverage:** added route resolver priority, route table validation, manifest conversion, provider error
  mapping, and usage aggregation tests.
- 🔧 Package **`1.1.0`**. Dependency **`com.neoxider.coreai 1.1.0`**.

## [1.0.3] - 2026-04-29

### Chat UX and HTTP model selection

- 🐛 **Stop button availability** — chat Stop is now available for any active request, including non-streaming requests
  and the tail after the final streaming chunk.
- 🔧 **Enter/Shift+Enter default** — new chat configs use `Enter` to send and `Shift+Enter` for a newline. Legacy
  Shift+Enter-to-send remains available through `CoreAiChatConfig.SendOnShiftEnter`.
- ✨ **HTTP model presets** — `CoreAISettingsAssetEditor` keeps the free-form model field and adds a preset dropdown for
  common OpenAI-compatible model ids.
- 🧪 **EditMode coverage:** updated chat config defaults and added hotkey contract regressions.
- 📝 **Docs:** chat README updated for the new send/newline behavior.
- 🔧 Package **`1.0.3`**. Dependency **`com.neoxider.coreai 1.0.3`**.

## [1.0.2] - 2026-04-28

### Long context and tool-call identity

- ✨ **Context compaction in orchestration** — `AiOrchestrator` now asks the portable context manager to prepare chat
  history. Recent turns stay in `ChatHistory`; older turns become a `## Conversation Summary` system section when the
  token budget is tight.
- ✨ **Tool lifecycle identity** — `ToolExecutionPolicy` publishes `LlmToolCallInfo` with `CallId` for
  start/completed/failed events, making async and parallel diagnostics correlate to the exact provider tool call.
- 🧪 **EditMode coverage:** added regressions for deterministic context summary behavior and awaited async tool
  execution.
- 📝 **Docs:** architecture and developer guide updated for context management and tool-call event identity.
- 🔧 Package **`1.0.2`**. Dependency **`com.neoxider.coreai 1.0.2`**.

## [1.0.1] - 2026-04-28

### Production runtime extension points

- ✨ **ServerManagedApi production path** — added `ServerManagedLlmClient` and
  `ServerManagedAuthorization.SetProvider(...)` so WebGL and SaaS projects can call a backend proxy with dynamic
  user/session tokens while keeping provider keys off the client.
- ✨ **Usage and typed error propagation** — `RoutingLlmClient` now publishes `LlmUsageReported`, forwards typed
  `LlmErrorCode` values, and maps HTTP auth/quota/rate-limit/backend failures into stable categories.
- ✨ **Runtime prompt context and scoped memory** — Unity composition can consume the new Core contracts for per-request
  context and user/session/topic memory isolation.
- ✨ **Tool lifecycle observability** — Unity registers brokers and publishes tool start/completed/failed events around
  MEAI tool execution.
- ✨ **Production diagnostics** — `CoreAI/Validate Production Settings` and the settings inspector warn when WebGL is
  configured with `ClientOwnedApi` and a non-empty API key.
- 🧪 **EditMode coverage:** targeted production-extension run passed `12/12` for routing usage events, ServerManaged auth
  hook, scoped memory, and runtime prompt context.
- 📝 **Docs:** architecture, settings, developer guide, and changelogs updated for production extension points.
- 🔧 Package **`1.0.1`**. Dependency **`com.neoxider.coreai 1.0.1`**.

## [1.0.0] - 2026-04-28

### LLM execution modes and routing

- ✨ **Four public LLM modes** — `LocalModel`, `ClientOwnedApi`, `ClientLimited`, and `ServerManagedApi` are now
  first-class runtime concepts over the existing LLMUnity / OpenAI-compatible HTTP / Offline clients.
- ✨ **Single-mode and mixed-mode routing** — `CoreAISettingsAsset` configures a simple global mode, while
  `LlmRoutingManifest` profiles can keep several modes active at once for different roles in the same scene.
- ✨ **ClientLimited guard** — added local request and prompt-size limits through `ClientLimitedLlmClientDecorator`.
- ✨ **MessagePipe observability** — Unity registers brokers for `LlmBackendSelected`, `LlmRequestStarted`, and
  `LlmRequestCompleted`; `RoutingLlmClient` publishes routing diagnostics for UI subscribers.
- 🔧 **Editor UX** — `CoreAISettingsAssetEditor` exposes the public LLM mode field, single-mode vs routing-profile
  guidance, ClientLimited limit fields, and ServerManagedApi key-safety guidance.
- 🧪 **EditMode coverage:** focused tests for settings helpers, routing metadata/events, ClientLimited limits, and
  mixed-mode manifest resolution. Targeted run: 16/16 passed.
- 📝 **Docs:** architecture, settings, quick start, developer guide, docs index, chat README, package READMEs, and
  changelogs updated for the 1.0.0 mode surface.
- 🔧 Package **`1.0.0`**. Dependency **`com.neoxider.coreai 1.0.0`**.

## [0.25.14] - 2026-04-27

### CoreAiChatPanel (streaming, stop, history, display)

- 🐛 **Second message no longer cancels the first** — streaming stays “busy” until the full `RunStreamingAsync`
  enumerator completes (including orchestrator post-work after the last token). Enter no longer triggers the stop path
  while a turn is still finishing; stop remains on the send button (`X`) and Esc (when enabled).
- 🐛 **Per-turn request CTS** — avoids a race where the previous turn’s `finally` could dispose the active linked token
  for a new message.
- 🐛 **Persisted chat UI** — user rows saved as composer JSON (`hint`, `telemetry`, …) hydrate as the **`hint`** text
  instead of raw JSON.
- 🐛 **Assistant bubble layout** — leading whitespace/newlines from the model are trimmed for display so empty gaps do
  not appear above the first line.
- 🧪 **EditMode:** `FormatPersistedMessageForUi`, `NormalizeAssistantDisplayText` regressions.
- 📝 **`README_CHAT.md`** — documents send vs stop semantics, streaming completion, persisted `hint`, display trimming,
  and an in-editor screenshot (`chat-readme-example.png`) with the chat panel next to Unity Console (`[CoreAI] [Llm]`,
  MessagePipe).
- 🔧 Package **`0.25.14`**. Dependency **`com.neoxider.coreai 0.25.14`**.

## [0.25.13] - 2026-04-27

### MEAI compatibility tool binding

- 🐛 **`CompatibilityLlmTool` native argument binding** — the MEAI executor parameter is now named `ingredients`,
  matching the JSON schema. Valid model calls such as `{"ingredients":["Fire","Earth"]}` no longer fail before reaching
  the tool with a missing `ingredientsObj` argument.
- 🧪 **EditMode coverage:** added an `AIFunction.InvokeAsync` regression for `check_compatibility` using the public
  `ingredients` argument name.
- 🧪 **PlayMode stability:** `CoreAiChatServiceIntegrationPlayModeTests` now falls back to the returned task result when
  a streaming callback receives no text chunks, avoiding false failures on providers that emit only terminal chunks for
  short answers.
- 📝 **`MEAI_TOOL_CALLING.md`** — documents that .NET `AIFunction` parameter names must match `ILlmTool.ParametersSchema`
  property names.
- 🔧 Package **`0.25.13`**. Dependency **`com.neoxider.coreai 0.25.13`**.

## [0.25.12] - 2026-04-27

### Queue scheduling stability

- 🐛 **`QueuedAiOrchestrator` latest-wins scopes** — `CancellationScope` now cancels older active and pending work as
  soon as a newer task with the same scope is enqueued, including streaming tasks.
- 🐛 **Queue fairness and cancellation** — equal priorities are FIFO, streaming and non-streaming tasks share one
  effective priority order, and pending tasks observe external cancellation before they start.
- 🧪 **EditMode coverage:** added queue regressions for FIFO priority ties, pending scope supersession, pending external
  cancellation, pending stream supersession, `CancelTasks(scope)` for pending streams, and shared sync/stream priority.
- 📝 **`DEVELOPER_GUIDE.md`** — documents the queue contract: `MaxConcurrent`, `Priority`, `CancellationScope`,
  `CancelTasks(scope)`, and sync/stream scheduling.
- 🔧 Package **`0.25.12`**. Dependency **`com.neoxider.coreai 0.25.12`**.

## [0.25.11] - 2026-04-27

### Tool calling stability + world tool hardening

- ✨ **CoreAI tool contract prompt** — `AiOrchestrator` now injects a concise tool contract whenever a role has
  registered tools, so local models are nudged by the framework to call real tools with structured arguments instead of
  simulating them in prose.
- 🐛 **Structured retry keeps tool context** — structured-response retries preserve registered tools, chat history,
  forced tool mode, required tool name, and response-token budget.
- 🐛 **`WorldLlmTool` main-thread execution** — direct `world_command` tool calls now marshal
  `ICoreAiWorldCommandExecutor.TryExecute(...)` through `UniTask.SwitchToMainThread` instead of forcing `Task.Run`. This
  avoids ThreadPool execution for Unity-facing world executors and aligns direct tool calls with the MessagePipe router
  contract.
- 🔧 **`WorldLlmTool` tool contract hardening** — descriptions now explicitly require `targetName` for animation commands
  such as `list_animations`, and invalid/missing argument responses use one centralized valid-action list plus
  action-specific missing-parameter messages.
- 🧪 **EditMode coverage:** added regressions for orchestrator tool-contract injection, `WorldLlmTool` missing
  `targetName` feedback, and world executor thread handling.
- 📝 **`MEAI_TOOL_CALLING.md` / `WORLD_COMMANDS.md` / `DEVELOPER_GUIDE.md`** — documented the orchestrator-level tool
  contract, direct world-command main-thread execution, and beginner/pro MessagePipe extension points.
- 🔧 Package **`0.25.11`**. Dependency **`com.neoxider.coreai 0.25.11`**.

## [0.25.10] - 2026-04-27

### File-backed memory store + docs

- 🐛 **`FileAgentMemoryStore.ClearChatHistory`** — after dropping in-memory chat for a role, the internal “history
  loaded” flag is reset so the **same store instance** can call `GetChatHistory` / `AppendChatMessage` again without
  `KeyNotFoundException` (regression covered by
  **`FileAgentMemoryStoreEditModeTests.ClearChatHistory_SameStoreInstance_GetChatHistory_IsSafe`**).
- 📝 **`MemorySystem.md`** — notes that `RoleMemoryConfig` defaults treat persisted chat as off unless chat history is
  enabled or set explicitly (see **`com.neoxider.coreai` 0.25.10**).
- 📝 **`MEMORY_STORE_CUSTOM_BACKENDS.md`** — custom `IAgentMemoryStore` implementations should invalidate any per-role
  RAM cache when implementing `ClearChatHistory`, same contract as the reference file store.
- 🔧 Package **`0.25.10`**. Dependency **`com.neoxider.coreai 0.25.10`**.

## [0.25.9] - 2026-04-27

### Per-agent MaxOutputTokens + LLMUnity asmdef wiring helper

- ✨ **Per-agent output budget:** `AgentBuilder.WithMaxOutputTokens(int? tokens)` stores a role-level response token cap
  in `AgentMemoryPolicy.RoleMemoryConfig.MaxOutputTokens`. Orchestrator priority is now `AiTaskRequest.MaxOutputTokens`
  (per-call) → per-agent (`WithMaxOutputTokens`) → global `CoreAISettings.MaxTokens` → provider default.
- 🐛 **LLMUnity package detection:** all CoreAI asmdefs use the real UPM package name **`ai.undream.llm`** in
  `versionDefines` (`COREAI_HAS_LLMUNITY`). The assembly references remain `undream.llmunity.Runtime` / `.Editor`, which
  are the assembly names exposed by the package.
- ✨ **`CoreAISettingsAssetEditor` — LLMUnity status helper.** The LLMUnity foldout now reports whether package
  `ai.undream.llm` is installed and whether `COREAI_HAS_LLMUNITY` is active. If the package is installed but the define
  is missing, **Auto-fix asmdef wiring** updates the four CoreAI asmdefs and refreshes the AssetDatabase.
- 🧪 **EditMode:** added per-agent MaxOutputTokens priority tests in the orchestrator plumbing suite.
- 🔧 Package version **`0.25.9`**. Dependency `com.neoxider.coreai 0.25.9+`; package versions are aligned.

## [0.25.8] - 2026-04-27

### 🎛️ CoreAISettings inspector + unified MaxTokens fallback for both backends

- 🐛 **`CoreAISettingsAssetEditor` — GGUF model picker fixed.** Previously a stray `EditorGUILayout.TextField` rendered
  **below** the popup re-read `ggufPathProp.stringValue` and overwrote the popup's just-applied selection on the same
  frame (symptom: pick a model in the dropdown → it reverts to `[ Auto / Fallback ]` on next repaint). Refactored into
  `DrawGgufModelDropdown(SerializedProperty)`:
    - Popup lists `LLMManager.modelEntries` (already-downloaded GGUF files in LLMUnity Model Manager) plus a leading
      `[ Auto / Fallback ]` entry.
    - **`LLMManager.LoadFromDisk()`** is invoked on first paint (and via the new **↻** refresh button) so the popup is
      populated even when entries were not lazy-loaded yet.
    - **Browse…** opens `EditorUtility.OpenFilePanel` and writes the selected `.gguf` filename to the property.
    - Separate **Manual override** `DelayedTextField` for typing a filename by hand (applies on Enter / focus-loss, no
      longer races with the popup).
    - Empty Model Manager — informative `HelpBox` instead of an empty silent popup.
    - Without the LLMUnity package — graceful fallback to a plain `PropertyField` + `HelpBox`.
- ✨ **`Max Output Tokens` moved from HTTP-only section into General settings** with an explicit tooltip stating it now
  applies uniformly to both HTTP API and LLMUnity. Previously it was hidden under the HTTP API foldout, suggesting it
  was provider-specific — that was misleading once the field actually became consumed by both backends.
- ✨ **Unified `MaxTokens` for HTTP API and LLMUnity.** Previously `CoreAISettings.MaxTokens = 4096` was a read-only
  getter with **no consumer**: visible in the inspector, never applied to either backend (request stayed `null` →
  provider default). Now `MeaiLlmClient.ResolveMaxOutputTokens(perRequest)` back-fills `ChatOptions.MaxOutputTokens`
  from `ICoreAISettings.MaxTokens` (when positive) on **both** non-streaming (`CompleteAsync`) and streaming
  (`CompleteStreamingAsync`) paths. Both `MeaiOpenAiChatClient` (HTTP `req["max_tokens"]`) and `LlmUnityMeaiChatClient`
  (`_unityAgent.numPredict`) consume the same `ChatOptions` value, so behaviour is symmetric.
- ✨ **Per-call override via `AiTaskRequest.MaxOutputTokens` (`int?`)** — symmetric with `ForcedToolMode`/
  `RequiredToolName`. Forwarded by `AiOrchestrator` (`RunTaskAsync`, `RunStreamingAsync`, structured-retry) into
  `LlmCompletionRequest.MaxOutputTokens`. Application code can still call the LLM client directly with
  `LlmCompletionRequest.MaxOutputTokens` for finer control.
- 🔧 **Effective priority:** `LlmCompletionRequest.MaxOutputTokens` (per-request direct call) →
  `AiTaskRequest.MaxOutputTokens` (per-call via orchestrator) → `ICoreAISettings.MaxTokens` (global default in
  `CoreAISettings.asset`) → provider default. Set `MaxTokens = 0` in the asset to opt out of the global fallback.
- 🧪 **`MaxTokensFallbackEditModeTests`** — 4 new tests through `MeaiLlmClient` covering: settings-default fallback
  (non-streaming + streaming), per-request override wins, `MaxTokens=0` leaves provider default. Existing 552 EditMode
  tests continue to pass.
- 🔧 **TODO (next):** dual-backend at runtime (primary + secondary, per-role routing via existing `RoutingLlmClient` +
  `LlmRoutingManifest`). Captured in [`TODO.md`](../../TODO.md).
- 🔧 Package version **`0.25.8`**. Dependency `com.neoxider.coreai 0.25.4+` (new `MaxTokens` interface member with
  default-impl, new `AiTaskRequest.MaxOutputTokens`).

## [0.25.7] - 2026-04-27

### 🔧 Editor bootstrap + PlayMode resilience to HTTP 5xx

- 🔧 **`CoreAIBuildMenu`** — auto-creation of `CoreAISettings.asset` is deferred to **`EditorApplication.delayCall`**:
  avoid duplicating or overwriting the asset in the same frame as domain reload; if the file already exists on disk but
  import has not picked it up yet — **`ImportAsset(ForceSynchronousImport)`** instead of creating a new asset with
  defaults.
- 🧪 **PlayMode (real model):** `AgentMemoryWithRealModelPlayModeTests` — up to **3** recall attempts with
  **`WaitForSecondsRealtime(1s)`** between them; after retries, an empty response (HTTP 5xx from LM Studio, etc.) yields
  **`Assert.Ignore`** with a short hint instead of failing on an empty command sink; orchestrator unchanged.
- 📝 **`TROUBLESHOOTING.md`** — section **PlayMode: HTTP 500 from LM Studio / local API** (symptoms, cause, checklist).
- 🔧 Package version **`0.25.7`**.

## [0.25.6] - 2026-04-27

### 💬 Chat UI — stop during streaming and “fast” backends

- 🐛 **`CoreAiChatPanel`** — busy flag for UI send is set **before** the first `await`; streaming sets `_isStreaming`
  right after `Task.Yield()` (also reset in `finally` / on `Stop`) so the **X** button and `StopActiveGeneration` are
  not lost on stub / zero-delay backends; after cancel, **`FinishStreaming` + `HideTypingIndicator`** run.
- 🐛 **Stop button** — `TrySendInput()` handles the active request first, then the global lock; send stays enabled while
  generating because in that state it is the stop control.
- 📝 **Docs** — updated `README.md`, `CoreAiUnity/README.md`, `README_CHAT.md`, `DEVELOPER_GUIDE.md`,
  `STREAMING_ARCHITECTURE.md`, `DOCS_INDEX.md`.
- 🧪 **PlayMode:** `CoreAiChatPanelStopPlayModeTests` asserts active streaming/request cancels CTS and clears busy state
  via public `StopAgent()`.
- 🔧 Package version **`0.25.6`**.

## [0.25.5] - 2026-04-26

### 💬 Chat UI — header without duplicate Stop, programmatic API

- 🧹 **`CoreAiChat.uxml`** — removed **`coreai-chat-stop`** from the header: stopping generation remains the **send
  button** in **X** mode plus **Esc** (as in 0.22.0), no duplicate header control.
- ✨ **`CoreAiChatPanel.SubmitMessageFromExternalAsync(messageText, options, cancellationToken)`** — for code-driven
  flows (cutscenes, quests, world buttons): **`CoreAiChatExternalSubmitOptions.AppendUserMessageToChat`** (default
  `true`, user bubble), **`SimulatedAssistantReply`** — show assistant text **without calling the LLM**; returns final
  assistant text or `null` when the panel is busy / cancelled / empty text after **`OnMessageSending`**.
- ✨ Shared internal path **`RunAgentTurnAsync`** for UI and external submits; streaming / non-streaming return the final
  string to callers.
- 📝 **`README_CHAT.md`** — programmatic submit section; Stop section no longer references a header button.
- 🧪 **EditMode:** `CoreAiChatExternalSubmitOptionsEditModeTests` (option defaults);
  **`CoreAiChatConfigEditModeTests`** — **`LoadPersistedChatOnStartup`** / **`MaxPersistedMessagesForUi`**.
- 🔧 Package version **`0.25.5`**.

## [0.25.4] - 2026-04-26

### 💬 Chat UI — session restore on startup

- ✨ **`CoreAiChatPanel`** — after `OnEnable` and `InitService`, **`HydrateStartupMessagesFromStore()`** clears the
  message list and loads persisted history from **`IAgentMemoryStore`** for **`CoreAiChatConfig.RoleId`** when
  **`Load Persisted Chat On Startup`** is enabled (default **on**). If history is **non-empty**, the welcome line is
  **not** shown on top; if empty, **`Welcome Message`** shows as before.
- ✨ **`CoreAiChatConfig`** — **“Session / history”** section: **`Load Persisted Chat On Startup`**,
  **`Max Persisted Messages For Ui`** (0 = all messages from the store).
- ✨ **`CoreAiChatService.TryGetPersistedChatHistory`** — reads `ChatMessage[]` for UI/integrations without duplicating
  store access.
- 📝 **`README_CHAT.md`** — session restore section and conditions (persist chat in `AgentMemoryPolicy`,
  `FileAgentMemoryStore` path).
- 🔧 Package version **`0.25.4`**.
- 🐛 **`CoreAiChat.uss` + `ScrollToBottom`** — message list: **`justify-content: flex-end`** and **`min-height: 100%`**
  on the scroll content so short threads **stick to the bottom** (near the input) without the “welcome sat under the
  header then jumped down” effect on first message. Scroll-to-bottom runs **twice** on adjacent schedule ticks to
  account for `highValue` relayout.

### 📊 LLM — prompt budget logs (`LoggingLlmClientDecorator`)

- ✨ **`LLM ▶` / `LLM ◀`** lines include an expanded **`promptBudget`**: **system** split into total / **core** /
  **memory** (`## Memory` marker as in `AiOrchestrator`) / **tools** catalog estimate from `request.Tools`; **chat**
  (user payload); rough **estTok** and **words**; when the API returns **usage**, the same metrics appear in the suffix
  plus **`outWords≈`** for completions.

## [0.25.3] - 2026-04-26

### 💬 Chat UI — C / Esc hotkeys, global poll, UITK focus

- ✨ **`CoreAiChatPanel`** — while **collapsed** (FAB), **C** (Latin, no Ctrl/Cmd/Alt) opens the panel; while
  **expanded**, **Esc** stops active generation if a request/stream is running, otherwise **collapses** chat. **Esc** is
  handled at `TrickleDown` on the root (`OnRootKeyDown`) so `TextField` does not duplicate logic.
- ✨ **`Update()`** runs on **all** platforms: calls `PollChatToggleShortcuts()` (Legacy `Input.*`) when the UITK root
  has **no** focused element (`Root.focusController.focusedElement`) — works with character controls when UI is
  unfocused. On WebGL, `WebGLInput.captureAllKeyboardInput` is still cleared. Subclasses overriding **`Update()`**
  should call `base.Update()` first.
- 🐛 **UITK API compatibility:** use **`Root.focusController.focusedElement`** instead of `IPanel.focusedElement`
  (missing on some Unity versions).
- ✨ **App hook:** `protected virtual void OnCollapsedStateChanged(bool collapsed)` — invoked after each `SetCollapsed`
  (gameplay/cursor wiring stays in your subclass or DI).
- 📝 **`CoreAiChat.uxml`** — tooltips: “Open chat (C)”, “Collapse chat (Esc)”, “Clear history”; clear-history button uses
  **`*`** so it is not confused with chat hotkey **C**.
- 🧪 **Tests:** `CoreAiChatPanelEditModeTests` — `IsOpenChatHotkeyFromKeys` (C / modifiers / other keys).
- ⚙️ **`CoreAiChatConfig`** — **“Hotkeys”** options: enable/disable keyboard open while collapsed, **`OpenChatHotkey`**
  (`KeyCode`, default `C`), enable/disable **Esc** (stop generation / collapse). FAB tooltip and FAB letter refresh from
  config.
- ⚙️ **`CoreAiChatPanel` runtime API** — `SetRuntimeOpenChatKeyboardShortcutEnabled` / `SetRuntimeOpenChatHotkey` /
  `SetRuntimeEscapeChatShortcutsEnabled` (`null` = use config again), `ClearRuntimeHotkeyOverrides()`, **`Effective*`**
  properties for resolved behavior.

## [0.25.2] - 2026-04-26

### 💬 Chat UI — header emoji glyphs replaced with ASCII (empty WebGL buttons fix)

- 🐛 **`Runtime/Source/Features/Chat/UI/CoreAiChat.uxml`** — `coreai-chat-stop` now renders as `■` (Geometric Shapes
  U+25A0, present in LiberationSans / default TMP fallback) instead of `⏹` (Misc Technical U+23F9, missing from default
  WebGL fonts and drew as an empty rectangle).
- **Context:** shipped WebGL players do not load emoji fallbacks (Noto Color Emoji, etc.), so emoji-plane symbols
  (U+1F300–U+1FAFF, parts of U+2600–U+27BF, U+23F0–U+23FF) render as `□` or disappear inside round buttons. ASCII /
  Latin-1 / Geometric Shapes (U+2580–U+25FF) are present in the default font asset — hence the move to `■`.
- **Compatibility:** cosmetic only, no API changes. Projects overriding button text in custom UXML are unaffected.
  Tooltip unchanged (“Stop agent and generation”), so UX stays clear.
- **Known TODO (out of scope for 0.25.2):** on WebGL, `UnityWebRequest` does not deliver SSE incrementally, so
  `OpenAiChatLlmClient.CompleteStreamingAsync` can deliver one terminal chunk instead of a stream — streaming UI appears
  stuck (“no typed reply + endless typing animation”). Details and fix plan: [
  `Docs/STREAMING_WEBGL_TODO.md`](../../dev-docs/WEBGL_SSE_STREAMING_HISTORY.md) (now
  `dev-docs/WEBGL_SSE_STREAMING_HISTORY.md`). *Update (v1.6.0+ / v1.6.13):* use **`WebGlNativeStreaming`** + fetch jslib
  (default **on** for new settings assets). Legacy app workaround (force `CoreAiChatConfig.EnableStreaming = false`
  under `#if UNITY_WEBGL && !UNITY_EDITOR`, e.g. `MyGame/...`) only if you intentionally avoid the fetch bridge.

## [0.25.1] - 2026-04-26

### 💬 Chat UI — WebGL TextField focus persistence (“focus lasts one frame” fix)

- 🐛 **`CoreAiChatPanel.Update()` (WebGL only)** keeps `WebGLInput.captureAllKeyboardInput = false` every frame.
    - **Symptom:** in a WebGL build, clicking the chat `TextField` focuses for exactly one frame, then focus drops and
      typing fails. Not reproduced in the Editor.
    - **Cause:** the WebGL player periodically flips `captureAllKeyboardInput` back to `true` (JS keyboard handler
      re-attach on canvas focus return, scene switches, DOM input churn under UITK `TextField` focus). The previous
      one-shot `ConfigureWebGlKeyboardInput()` in `Awake()` ran only once at panel startup.
    - **Fix:** `CoreAiChatPanel` adds `protected virtual void Update()` under `#if UNITY_WEBGL && !UNITY_EDITOR` that
      compares `WebGLInput.captureAllKeyboardInput` to `false` and resets when it diverges. Cheap (one bool compare;
      write only on change); stripped in Editor / Standalone.
    - **Not restored:** the `FocusOutEvent` loop from 0.21.4 (it fought the caret — see 0.21.6). The Update watchdog
      targets the capture flag, not UITK focus itself.
    - **Override-friendly:** `protected virtual`; subclasses can extend (extra WebGL watchdogs) calling `base.Update()`
      first.

### 🎮 Input compatibility — Legacy Input Manager + new Input System Package

- 🐛 **`OrchestrationDashboard` crashed** with `Active Input Handling = Input System Package (New)`. Direct
  `Input.GetKeyDown()` throws `InvalidOperationException` when the legacy Input Manager is disabled, breaking the
  metrics panel every frame.
- ✅ **New helper `IsToggleKeyPressedThisFrame()`** wraps both stacks via `#if ENABLE_LEGACY_INPUT_MANAGER` /
  `#if ENABLE_INPUT_SYSTEM && COREAI_HAS_INPUT_SYSTEM`. With `Both`, both paths run (legacy first as fast path).
- ✅ **`CoreAI.Source.asmdef`** declares a soft dependency on `Unity.InputSystem` in `references` + `versionDefines`
  (`com.unity.inputsystem >= 1.0.0` → `COREAI_HAS_INPUT_SYSTEM`). If Input System is not installed,
  `using UnityEngine.InputSystem;` and all new-input code strip out cleanly.
- ✅ **`KeyCode → Key` mapping** via `ToInputSystemKey()` covers F1–F12, BackQuote, Tab, Escape, Enter, Space (dashboard
  use; unsupported keys return `Key.None` — extend on demand).
- ⚠️ **Compatibility:** legacy-only projects behave as in 0.25.0. New Input System projects should install
  `com.unity.inputsystem` (versionDefines enable the branch automatically).

## [0.25.0] - 2026-04-26

### Forced Tool Mode (provider tool_choice) — deterministic tool calls

- **`MeaiLlmClient.ApplyForcedToolMode`** maps the new `LlmToolChoiceMode` (introduced in `com.neoxider.coreai 0.25.0`)
  onto Microsoft.Extensions.AI `ChatOptions.ToolMode`:
    - `Auto` → provider default (model decides),
    - `RequireAny` → `ChatToolMode.RequireAny`,
    - `RequireSpecific` → `ChatToolMode.RequireSpecific(name)` (validated against the available `AIFunction` set; falls
      back to `RequireAny` with a warning if the named tool isn't present),
    - `None` → `ChatToolMode.None`.
- **Streaming + forced tools fixed for multi-round loops.** `MeaiLlmClient.CompleteStreamingAsync` applies the forced
  mode only on the **first** iteration; after each tool result is fed back to the model, options are cloned with
  `ChatToolMode.Auto` (`CloneOptionsWithAutoToolMode`), so the model can finalise with text instead of being pinned into
  an infinite tool-call loop.
- **Both code paths supported.** Forced tool mode flows through both `CompleteAsync` (non-streaming, via
  `SmartToolCallingChatClient`) and `CompleteStreamingAsync` (streaming, native + text-based tool extraction).
- **Tool-call JSON stays out of streaming text by default.** The existing native (SSE `delta.tool_calls`) and text-based
  extraction paths already strip tool-call JSON before yielding text chunks; `ForcedToolMode` does not change that.
- 🧪 **Tests:** new `ForcedToolModeEditModeTests` verify forced-mode mapping, RequireSpecific validation, and the
  per-iteration reset in streaming.
- **HTTP SSE `reasoning_content` (Qwen / LM Studio)** — `MeaiOpenAiChatClient.ExtractDeltaUpdate` applies deltas so
  reasoning chains in a separate field do not leak into visible `content`; `ParseResponse` is documented as “
  `message.content` only for assistant text”. EditMode: `MeaiOpenAiChatClientSseEditModeTests`; PlayMode:
  `Streaming_ThinkBlocks_StrippedFromResponse` timing aligned with `RequestTimeoutSeconds` plus margin.
- 🔧 Bumped package versions to `0.25.0`. Dependency: `com.neoxider.coreai 0.25.0+`.

## [0.24.2] - 2026-04-26

### HTTP error diagnostics & policy hardening

- **HTTP 400 response body logging** — `MeaiOpenAiChatClient` now includes the API's response body in error messages for
  both non-streaming and SSE paths. Previously, only the status code was logged (e.g., `HTTP/1.1 400 Bad Request`),
  making it impossible to diagnose *why* the API rejected a request. Now the full rejection reason (e.g.,
  `model not found`, `invalid tool schema`) is visible in the log.
- **`ToolExecutionPolicy` safety normalization** — `maxConsecutiveErrors` is now clamped to `Math.Max(1, value)` in the
  constructor. Passing `0` or negative values previously made `IsMaxErrorsReached` immediately `true`, causing agents to
  abort before executing any tools.
- **Documentation refresh** — both root `README.md` and `Assets/CoreAiUnity/README.md` updated to v0.24.2 with vivid
  "imagine this" descriptions of the AI pipeline, accurate version badges, and production-ready framing.
- Bumped package versions to `0.24.2`.

## [0.24.1] - 2026-04-26

### SSE tool-call accumulation & UI stop fix

- **`SseToolCallAccumulator`** — new stateful accumulator in `MeaiOpenAiChatClient` that properly collects
  `delta.tool_calls` spread across multiple SSE chunks (cloud providers like OpenAI split `id`+`name` in chunk 1 and
  `arguments` fragments across chunks 2..N). Flushed at stream end into `FunctionCallContent`. Removes the "Partial SSE
  tool_calls" known limitation.
- **UI stop deduplication** — removed redundant `AddMessage("Stopped by user")` from `StopAgent()`. The
  `OperationCanceledException` handler in `SendToAI` already displays the stop message via `_stopRequestedByUser` flag,
  eliminating double feedback.
- **New PlayMode tests** — `StreamingToolCallingPlayModeTests`:
    - `Streaming_WithToolCapablePrompt_CompletesSuccessfully` — smoke test for full tool-capable pipeline.
    - `Streaming_EarlyCancellation_StopsCleanly` — validates clean cancellation mid-stream.
    - `Streaming_ThenNonStreaming_NoStateContamination` — verifies no state leaks between streaming and non-streaming
      modes.
- Updated `STREAMING_ARCHITECTURE.md` — removed "not yet implemented" known limitation for partial SSE accumulation,
  documented `SseToolCallAccumulator` lifecycle.
- Bumped package versions to `0.24.1`.

## [0.24.0] - 2026-04-26

### Streaming tool-calling hardening

- **`ToolExecutionPolicy`** — new shared class for tool execution guarantees (duplicate detection, consecutive error
  tracking, `CoreAi.NotifyToolExecuted`). Both streaming (`MeaiLlmClient`) and non-streaming
  (`SmartToolCallingChatClient`) paths now delegate to this single policy, eliminating behavior divergence.
- **Hardened `TryExtractToolCallsFromText`** — pattern-aware JSON parser replaces naive `firstBrace/lastBrace` approach:
    - Supports multiple tool calls in a single text response.
    - Ignores JSON inside fenced code blocks (` ```...``` `) to prevent false positives.
    - Only matches JSON objects containing both `"name"` and `"arguments"` keys.
    - Gracefully skips malformed/partial JSON.
- **Native SSE `delta.tool_calls`** — `MeaiOpenAiChatClient` now parses `choices[0].delta.tool_calls` from cloud
  providers (OpenAI, Anthropic via OpenRouter). Text-based extraction remains the primary fallback for local models
  (Ollama, llama.cpp, LM Studio).
- **Stop/Clear race fix** — unified `StopActiveGeneration()` with `_isStopping` reentrance guard; `StopAgent()` now
  delegates to the same internal path, eliminating potential double-stop from concurrent Escape + button click.
- **New tests:**
    - `ToolExecutionPolicyEditModeTests` — 14 tests: duplicate detection (global, per-tool, reset), error counter, batch
      execution, max errors, safety normalization.
    - `TryExtractToolCallsFromTextTests` — 11 tests: single/multi tool, code block protection, malformed JSON, nested
      braces, edge cases.
- Updated `STREAMING_ARCHITECTURE.md` — new §7 "Streaming tool-calling" documenting dual-path architecture and execution
  policy guarantees.
- Bumped package versions to `0.24.0` (`com.neoxider.coreaiunity` and dependency on `com.neoxider.coreai`).

## [0.23.3] - 2026-04-26

### Composition stability and streaming test coverage

- Fixed duplicate CoreAI bootstrap in `CoreAIGameEntryPoint`: repeated `Start()` calls are now idempotent and do not
  reinitialize `CoreAIAgent`.
- Added graceful duplicate-start warning in Composition logs to make accidental double-container startup visible.
- Added new EditMode tests for composition guard: `CoreAIGameEntryPointEditModeTests`.
- Expanded streaming + tool-calling tests in `MeaiLlmClientEditModeTests`:
    - keeps visible prefix text while suppressing tool JSON from UI;
    - terminates with explicit terminal error when tool-loop iteration limit is exceeded.
- Bumped package version to `0.23.3` and synced dependency to `com.neoxider.coreai` `0.23.3`.

## [0.23.2] - 2026-04-26

### Chat stop reliability

- Fixed non-stream HTTP cancellation in `MeaiOpenAiChatClient.GetResponseAsync`: when `Esc` or stop button cancels the
  active request, UnityWebRequest is now aborted immediately instead of waiting for full response timeout.

## [0.23.1] - 2026-04-26

### Packaging and release pin

- Bumped `com.neoxider.coreaiunity` to `0.23.1`.
- Pinned dependency `com.neoxider.coreai` to `0.23.1` to force package consumers to pick the build with
  streaming/tool-calling reliability fixes.

## [0.23.0] - 2026-04-26

### LLM Streaming + Tool Calling (single cycle)

- Added unified streaming tool-cycle in `MeaiLlmClient.CompleteStreamingAsync`: stream assistant output, detect
  tool-call JSON, execute tools, append tool result messages, continue generation in the same request flow.
- Tool-call JSON is now suppressed from chat UI during streaming; the user sees only human-readable assistant text.
- Added EditMode coverage in `MeaiLlmClientEditModeTests` for scenario:
  `streamed tool JSON -> tool execution -> continued streamed text`.
- Updated agent defaults for tool modes: `ToolsAndChat` and `ToolsOnly` now enable per-role streaming by default (can
  still be overridden with `AgentBuilder.WithStreaming(...)`).
- Strengthened HTTP streaming cancellation in `MeaiOpenAiChatClient`: active request is aborted both on token
  cancellation and on early enumerator disposal.
- Stabilized PlayMode tests: `Streaming_CancellationToken_StopsStream` uses fallback timed cancellation;
  `MemoryTool_AppendsMemory` now retries with strict tool-only prompt before failing.
- Added complex behavior scenario test in dedicated folder:
  `Tests/PlayModeTest/Scenarios/Complex/MerchantBehaviorChatWithToolsPlayModeTests.cs`.
- Updated package versions to `0.23.0` (`com.neoxider.coreaiunity` and dependency on `com.neoxider.coreai`).

## [0.22.0] - 2026-04-25

### ✨ Agent Control API — Full agent lifecycle control

A new level of control over agents: stop, clear memory, subscribe to tool invocations.

### 💬 Chat UI — stop generation from the UI

- 🛑 **Stop via the send button.** While the model is generating a reply, `coreai-chat-send` switches to stop mode (`■`)
  and calls `CoreAi.StopAgent(roleId)` plus cancellation of the active token.
- ⌨️ **Stop via `Esc`.** During active generation, pressing `Esc` in the chat stops the current request the same way as
  the button.
- 🎨 **Busy-state visual cue.** The send button gets a dedicated red style (`.coreai-chat-send-button-stop`) to make it
  clear it now acts as the stop control.
- 🧪 **EditMode tests.** Added `CoreAiChatPanelEditModeTests` (Escape detection and send/stop button state rendering).
- 📝 **Docs.** Updated `README_CHAT.md` and `DEVELOPER_GUIDE.md` (sections on stopping generation from the UI).

#### Stopping the agent (`CoreAi.StopAgent`)

- **`CoreAi.StopAgent(string cancellationScope)`** — atomically cancels all current and pending orchestrator tasks
  (`QueuedAiOrchestrator`).
- Cancels the `CancellationToken` for active generations and clears the internal queue for the given scope (usually
  `roleId`).
- Safe to call from any thread.

#### Clearing context (`CoreAi.ClearContext`)

- **`CoreAi.ClearContext(string roleId, bool clearChatHistory = true, bool clearLongTermMemory = true)`** — granular
  reset of agent memory.
- `clearChatHistory = true` — clears short-term chat history (session context).
- `clearLongTermMemory = true` — clears long-term memory (agent state/facts via `MemoryTool`).
- You can combine flags: chat only, long-term memory only, or both.

#### Subscribing to tools (`CoreAi.OnToolExecuted`)

- **`CoreAi.OnToolExecuted`** — global event fired when the model invokes a tool through the MEAI pipeline.
- Delegate:
  `ToolExecutedHandler(string roleId, string toolName, IDictionary<string, object?> arguments, object? result)`.
- Ideal for: playing sounds, triggering VFX, analytics, logging.
- Wrapped in `try/catch` — subscriber errors do not tear down the LLM pipeline.

#### Chat clear button in the UI

- 🆕 Added a **🗑** button to the `CoreAiChatPanel` header (on the right, before the collapse control).
- By default it clears UI messages and short-term chat history (`ClearChat()` →
  `CoreAi.ClearContext(roleId, true, false)`).
- For a full reset (chat + long-term memory), use `ClearChat(clearChatHistory: true, clearLongTermMemory: true)`.
- **`ClearChat(bool clearChatHistory, bool clearLongTermMemory)`** — new overload with granular control.

#### `SmartToolCallingChatClient` constructor

- Added a required `roleId` parameter — passed to `CoreAi.NotifyToolExecuted` on every tool invocation.
- ⚠️ **Breaking:** all direct `SmartToolCallingChatClient` constructions now require `roleId` before
  `maxConsecutiveErrors`.

### 📝 Documentation

- Updated `DEVELOPER_GUIDE.md`: new "Control API" section with code examples for `StopAgent`, `ClearContext`, and
  `OnToolExecuted`.

### 🧪 Tests

- New EditMode tests: `ClearContext_ClearsOnlyChatHistory`, `ClearContext_ClearsOnlyLongTermMemory`,
  `OnToolExecuted_FiresOnToolCall`.
- All `SmartToolCallingChatClient*` tests updated — `roleId` parameter added.
- Test `CancelTasks_SpecificScope_CancelsActiveAndPendingTasks` for the orchestrator.

## [0.21.9] - 2026-04-25

### ✨ Agent Control API (task cancellation and context clearing)

- Public methods were added to the core (via the `CoreAi` facade) to stop agent work and reset its memory.
- **`CoreAi.StopAgent(string cancellationScope)`**: Cancels the `CancellationToken` for all current generations and
  clears the `QueuedAiOrchestrator` internal queue for tasks with the given scope.
- **`CoreAi.ClearContext(string roleId)`**: Programmatically clears chat history (`IAgentMemoryStore.ClearChatHistory`)
  and internal memory (`MemoryTool`) for the specified agent role.
- Documentation updated (`DEVELOPER_GUIDE.md`).

## [0.21.8] - 2026-04-25

### 🔧 LLMUnity — automatic package detection (`COREAI_HAS_LLMUNITY`)

- 🐛 **Fixed compile error `CS0246: MeaiLlmUnityClient` in projects without LLMUnity.** Code depending on
  `undream.llmunity` was previously gated behind `#if !COREAI_NO_LLM`, which was never defined automatically. As a
  result, if LLMUnity was not installed (and `COREAI_NO_LLM` was not set manually), `LLMUnity` type references still
  compiled and then failed.
- ✨ **`versionDefines` in asmdefs.** All four assembly definition files (`CoreAI.Source`, `CoreAI.Editor`,
  `CoreAI.Tests`, `PlayModeTest`) now include a `versionDefines` block that defines `COREAI_HAS_LLMUNITY` automatically
  when the `ai.undream.llm` package is present in the project.
- ♻️ **Preprocessor guard refactor.** All LLMUnity-dependent `#if` conditions were changed from
  `!COREAI_NO_LLM && !UNITY_WEBGL` to `COREAI_HAS_LLMUNITY && !UNITY_WEBGL`:
    - `MeaiLlmUnityClient.cs`, `LlmUnityModelBootstrap.cs`, `LlmUnityMeaiChatClient.cs`,
      `LlmUnityAutoDisableIfNoModel.cs` — entire file wrapped.
    - `MeaiLlmClient.cs` — `using LLMUnity` and `CreateLlmUnity()` method.
    - `ILlmAgentProvider.cs` — `SceneLlmAgentProvider`.
    - `LlmPipelineInstaller.cs` — fallback when LLMUnity is absent → `StubLlmClient`.
    - `RoutingLlmClient.cs` — inner client type resolution.
    - `LlmClientRegistry.cs` — `LlmBackendKind.LlmUnity` case.
    - `CoreAISettingsAssetEditor.cs` — Editor-only `LLMManager` / `LLMAgent` checks.
    - `CoreAIBuildMenu.cs` — `TryCreateLlmUnityObjects`.
    - **PlayMode tests:** `AllToolCallsPlayModeTests`, `PlayModeLlmUnityTestHarness`,
      `PlayModeProductionLikeLlmFactory.LlmUnityWarmup`, `MeaiLlmClientPlayModeTests`, `SharedLlmUnity`,
      `PlayModeProductionLikeLlmTestSupport`, `LlmUnityGlobalSetup`, `TestAgentSetup`.
    - **EditMode tests:** `MeaiToolCallsEditModeTests` — `#if` guard for
      `LlmUnityMeaiChatClient.TryParseToolCallFromText`.
- 📝 **`COREAI_NO_LLM` remains** as a manual opt-out to disable all LLM functionality (HTTP + LLMUnity).
  `COREAI_HAS_LLMUNITY` is the new automatic environment detection.

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.21.8**

## [0.21.7] - 2026-04-23

### 💬 Chat UI — collapse to a floating action button (FAB)

- ✨ **Chat collapse.** The `CoreAiChatPanel` header now includes a `coreai-chat-collapse` (`—`) button. When collapsed,
  the container is hidden via the `.coreai-collapsed` class and a round floating `coreai-chat-fab` appears in the
  bottom-right corner — clicking it expands the chat again and returns focus to the `InputField`.
- 📱 **Auto-collapse on small screens.** On startup, when the screen is `≤ 720×560`, the chat starts collapsed by default
  so it does not cover the game world; the user opens it by tapping the FAB. User choice (collapsed vs expanded) is
  persisted in `PlayerPrefs` and overrides the default on later launches.
- 🧩 **API.** Public method `SetCollapsed(bool collapsed, bool persist = true)` plus `IsCollapsed` — for programmatic
  control from game code or gameplay (for example, collapse the chat during a cutscene).
- 🎨 **USS.** New classes: `.coreai-chat-header-btn` (round header button), `.coreai-chat-container.coreai-collapsed`
  (hidden state), `.coreai-chat-fab` / `.coreai-chat-fab-icon` (floating button + icon).
- 📦 **UXML.** Added `coreai-chat-collapse` (in the header) and `coreai-chat-fab` (on the root panel, default
  `display: none`).
- ✅ Linter clean; existing WebGL input-focus fixes from `0.21.6` preserved.

## [0.21.6] - 2026-04-23

### 💬 Chat UI — removed forced focus (WebGL caret flicker fix)

- 🐛 **Removed `PointerDown`/`PointerUp` force-focus on `InputField`.** Forcing focus to the inner `unity-text-input` on
  every click/tap in WebGL fought UI Toolkit’s own focus management. Focus bounced between the outer `TextField` and its
  inner editor every frame, which caused:
    - border flicker (focused/unfocused every frame),
    - missing caret (`|` invisible because re-focus reset cursor position),
    - broken combos like `Ctrl+A` (selection cleared),
    - dropped characters when typing fast.
- 🐛 **Removed the `FocusOutEvent` loop.** Auto-restore on any `FocusOut` created a loop: “focus left → force back → left
  again”. UITK now handles focus on clicks.
- ✅ **Kept only what WebGL needs:**
    - `WebGLInput.captureAllKeyboardInput = false` — Unity does not steal keyboard from the browser;
    - `SendButton.focusable = false` — send does not steal focus after click;
    - one-shot `InputField.Focus()` in `TrySendInput` / `SendToAI.finally` so you can type the next message immediately.
- ♻️ **`FocusInputField()` simplified** to plain `InputField.Focus()` — manual inner `unity-text-input` lookup was
  unnecessary and harmful.

## [0.21.4] - 2026-04-23

### 💬 Chat UI — WebGL input focus hardening

- 🐛 **`WebGLInput.captureAllKeyboardInput = false`** on chat `Awake`. In WebGL builds Unity defaults to capturing all
  keyboard events from the browser, so UITK `TextField` inside the runtime panel lost focus and “ate” characters.
- 🐛 **PointerDown/PointerUp on `InputField`:** force focus to the inner `unity-text-input` on any click/tap. Focus no
  longer sticks to the outer `TextField` composite.
- 🐛 **`FocusOutEvent` auto-restore:** if focus drops for a reason other than send (common for multiline `TextField` on
  WebGL), it returns on the next tick.
- 🐛 **No focus stealers:** message-history `ScrollView`, header title, and header icon are `focusable = false` so clicks
  do not pull focus off the `TextField`.

## [0.21.3] - 2026-04-23

### 💬 Chat UI — WebGL typing stability

- 🐛 **Fixed focus loss after send-button submit.** `CoreAiChatPanel.BindUI()` sets `SendButton.focusable = false` so
  keyboard focus does not stick on send and the next keystrokes go to the `TextField`.
- 🐛 **Stabilized typing the next message.** Explicit `FocusInputField()` plus non-focusable send removes the WebGL case
  where some characters failed after the first send.

## [0.21.2] - 2026-04-23

### 💬 Chat UI — input focus

- 🐛 **Focus returns to the text field after send.** `CoreAiChatPanel.TrySendInput` / `SendToAI.finally` now focus the
  inner `unity-text-input` (not the outer `TextField` shell). Previously, after the first send in multi-line mode focus
  stayed on the outer shell and keystrokes did not reach the editor until you clicked again.
- ✨ **`CoreAiChatPanel.FocusInputField()`** — private helper wrapping `TextField.textInputUssName` lookup. Used when
  clearing the field after send and in `SendToAI` `finally` so you can keep typing after the assistant finishes.

## [0.21.1] - 2026-04-23

### 💬 Chat UI polish & layout stability

- 💅 **ScrollView layout:** overlap/shrink fix — `ScrollView` shrinks correctly in the column (`min-height: 0`);
  header/input/typing no longer squash when content is huge (`flex-shrink: 0`).
- 💅 **Scrollbar theming (UI Toolkit / Unity 6):** explicit `Scroller` styles (`.unity-scroll-view__vertical-scroller`,
  `.unity-scroller__tracker`, `.unity-scroller__dragger`); arrow buttons hidden (`.unity-scroller__low-button` /
  `.unity-scroller__high-button`) so the default bright bar no longer bleeds through.
- 💅 **InputField readability:** stronger selectors for inner `TextField` classes across Unity versions; caret/selection
  colors tuned so player input stays readable on dark theme.
- 🔧 **Scroll bottom padding:** last bubble no longer hides under typing/input.

### ⏱️ Timeouts

- ⏱️ **`CoreAISettingsAsset.LlmRequestTimeoutSeconds`:** default raised from **15s → 120s** (streaming/tool-calling on
  local/slow models often needs more time).

### 🧪 Tests (PlayMode)

- 🧪 **`CraftingMemoryViaLlmUnityPlayModeTests`:** test no longer fails when the backend ran tool calls but never
  returned a final `AiEnvelope` — item name is recovered from memory (prompt contract).
- 🧪 **`CraftingMemoryViaOpenAiPlayModeTests`:** determinism check is now asserted (craft #4 must match craft #2), not
  only logged. Prompt memory uses canonical `Craft #N - Name made from X + Y` so the model can repeat by ingredients.
- 🧪 **`CraftingMemoryItemNameExtractor`:** more tolerant of free-form model text (quotes, “crafted with quality”, bold
  markdown, etc.).

## [0.21.0] - 2026-04-23

### 🎯 `CoreAi` singleton — unified one-line entry point

Previously, calling the LLM from game code meant knowing VContainer (`container.Resolve<CoreAiChatService>()`), rolling
your own singleton, or calling `CoreAiChatService.TryCreateFromScene()` every time. Now there is one static class that
covers the common paths.

- ✨ **`CoreAI.CoreAi`** (static facade, `Assets/CoreAiUnity/Runtime/Source/Api/CoreAi.cs`) — lazy thread-safe singleton
  auto-resolved from the first `CoreAILifetimeScope` in the scene.
    - `CoreAi.TryGetChatService(out CoreAiChatService?)` / `CoreAi.TryGetOrchestrator(out IAiOrchestrationService?)` —
      **non-throwing**, handy for UI buttons and optional AI (unlike `Get*` which throws `InvalidOperationException`).
    - `CoreAi.AskAsync(message, roleId, ct)` → `Task<string>` — simple chat.
    - `CoreAi.StreamAsync(message, roleId, ct)` → `IAsyncEnumerable<string>` — streamed text chunks.
    - `CoreAi.StreamChunksAsync(message, roleId, ct)` → `IAsyncEnumerable<LlmStreamChunk>` — stream with metadata
      (`IsDone`, `Error`, usage).
    - `CoreAi.SmartAskAsync(message, roleId, onChunk, uiStreamingOverride, ct)` — chooses stream vs sync from the flag
      hierarchy, returns full text, invokes `onChunk` per fragment.
    - `CoreAi.OrchestrateAsync(AiTaskRequest, ct)` — full orchestrator pipeline (snapshot → prompt composer →
      authority → queue → structured policy → publish `ApplyAiGameCommand` → metrics).
    - `CoreAi.OrchestrateStreamAsync(AiTaskRequest, ct)` — streaming variant of the same pipeline.
    - `CoreAi.OrchestrateStreamCollectAsync(task, onChunk, ct)` — stream + accumulate full text + `onChunk`, returns
      `string`.
    - `CoreAi.IsReady` / `CoreAi.Invalidate()` / `CoreAi.GetChatService()` / `CoreAi.GetOrchestrator()` /
      `CoreAi.GetSettings()` — cache control and direct service access.
- ✨ **`QueuedAiOrchestrator.RunStreamingAsync`** — streaming through the orchestrator queue honoring `MaxConcurrent` and
  `CancellationScope`. Portable producer/consumer queue on `SemaphoreSlim + ConcurrentQueue` (no
  `System.Threading.Channels`, which is not available in this Unity build).

### 🧪 Tests

- ✅ **`AiOrchestratorStreamingEditModeTests`** (new file, 5 tests):
    - `DefaultFallback_EmitsSingleTextChunkThenDone` — default interface implementation yields exactly 2 chunks (text +
      terminal).
    - `DefaultFallback_EmptyResult_EmitsErrorChunk` — empty result → terminal with `Error="empty result"`.
    - `QueuedAiOrchestrator_Streaming_DelegatesRealChunks` — 4 deltas → 5 chunks (4 + terminal), not 1 (fallback).
    - `QueuedAiOrchestrator_Streaming_RespectsMaxConcurrent` — two parallel streams with `MaxConcurrent=1` both
      complete.
    - `QueuedAiOrchestrator_Streaming_ExternalCancellation_EmitsCancelledTerminal` — cancel mid-stream → terminal with
      `Error="cancelled"`.
- ✅ **`CoreAiFacadeEditModeTests`** (new file, 7 tests):
    - `IsReady_WithoutLifetimeScope_ReturnsFalse`.
    - `Invalidate_DoesNotThrow_WhenCalledMultipleTimes`.
    - `GetSettings_WithoutLifetimeScope_ReturnsNull`.
    - `GetChatService_WithoutLifetimeScope_ThrowsInvalidOperation` — clear message.
    - `GetOrchestrator_WithoutLifetimeScope_ThrowsInvalidOperation`.
    - `TryGetChatService_WithoutLifetimeScope_ReturnsFalse` / `TryGetOrchestrator_WithoutLifetimeScope_ReturnsFalse`.

### 📚 Docs

- ✨ **`Assets/CoreAiUnity/Docs/COREAI_SINGLETON_API.md`** — full facade reference: **beginner block** (3 steps + FAQ),
  **method cheat sheet**, **pro stack** (when to keep static vs DI), `TryGet*`, threading, extensions.
- 🔧 **`STREAMING_ARCHITECTURE.md`** — new §`6. Orchestrator streaming` comparing
  `CoreAiChatService.SendMessageStreamingAsync` vs `IAiOrchestrationService.RunStreamingAsync` (authority, structured
  validation, queue, publish command, metrics).
- 🔧 **`QUICK_START.md`** — “One-line alternative — `CoreAi` singleton” section.
- 🔧 **`DOCS_INDEX.md`** — link to `COREAI_SINGLETON_API` under Chat & Streaming.
- 🔧 **`README_CHAT.md`** — programmatic usage documented both via `CoreAi` (recommended) and direct `CoreAiChatService`.

## [0.20.3] - 2026-04-23

### 🐛 Chat panel & streaming hotfix

- 🐛 **Streaming was invisible in the UI (regression).** In the chain `LoggingLlmClientDecorator` → `RoutingLlmClient` →
  `OpenAiChatLlmClient` / `MeaiLlmUnityClient`, no link overrode `CompleteStreamingAsync`. The `ILlmClient` default
  fallback always ran: it called `CompleteAsync` and emitted **one** terminal chunk after generation finished — users
  saw “Typing…” then the full answer with no streaming effect.
    - **`OpenAiChatLlmClient.CompleteStreamingAsync`** → delegates to `MeaiLlmClient.CompleteStreamingAsync` (SSE via
      `UnityWebRequest`, `ThinkBlockStreamFilter`).
    - **`MeaiLlmUnityClient.CompleteStreamingAsync`** → delegates to `MeaiLlmClient.CompleteStreamingAsync` (LLMUnity
      callback → `ConcurrentQueue`).
    - **`RoutingLlmClient.CompleteStreamingAsync`** → picks inner client by `AgentRoleId` and forwards chunks with
      `await foreach`.
    - **`LoggingLlmClientDecorator.CompleteStreamingAsync`** → forwards chunks without buffering while appending to
      `StringBuilder` for the final log (`LLM ◀ (stream) … chunks=N | tokens … | content …`). `LlmRequestTimeoutSeconds`
      applies to the whole stream and becomes a terminal chunk `Error = "LLM stream timeout (Ns)"`.
- 🐛 **Shift+Enter in multi-line `TextField` did not send.** `KeyDownEvent` used the Bubble phase (default), so UITK’s
  multiline `TextField` consumed Enter as newline before our handler. Callback is now `TrickleDown.TrickleDown`, and key
  handling includes `KeyCode.KeypadEnter` and `character == '\n' | '\r'` for IME/keyboard mappings.

### 💅 Typing indicator

- 💅 **Typing animation is plain dots `...`** instead of a long “typing…” prefix. `CoreAiChatConfig.TypingIndicatorText`
  defaults empty; dots animate `. → .. → ... → .` every 400 ms with padded width so the bubble does not jump. Classic
  prefix text can be set in the Inspector if desired.

### 🧪 Tests

- ✅ **`LoggingLlmClientDecoratorEditModeTests`** extended:
    - `Streaming_DelegatesRealChunks_NotSingleShotFallback` — four real delta chunks from a mock yield five user-visible
      chunks (4 + terminal), not one fallback shot.
    - `Streaming_LogsStartAndFinish` — asserts log contains `LLM ▶ (stream)`, `LLM ◀ (stream)`, `chunks=2`, and
      `traceId`.
- ✅ **`RoutingLlmClientEditModeTests`** (new file, 3 tests):
    - `Streaming_RoutesToInnerClient_ForRole` — router picks the right client and hits the streaming path (not
      `CompleteAsync`).
    - `Streaming_UsesFallbackClient_ForUnknownRole` — unknown role → legacy fallback.
    - `Streaming_NullRequest_YieldsErrorChunk` — null request yields one terminal error chunk without breaking
      `IAsyncEnumerable`.

## [0.20.2] - 2026-04-23

### 🗨️ Chat & Streaming

- ✨ **Streaming works for both backends** — HTTP API (SSE) and LLMUnity (`LLMAgent.Chat(callback)` + `ConcurrentQueue`
  with delta diff under lock). Duplicate regex `<think>` filtering removed from `LlmUnityMeaiChatClient`; single
  `ThinkBlockStreamFilter` at `MeaiLlmClient`.
- ✨ **`CoreAISettingsAsset.enableStreaming`** — global Inspector toggle (“General settings”). Turn off to force
  non-streaming (debugging or backends without streaming).
- ✨ **`CoreAiChatService.IsStreamingEnabled(roleId, uiFallback)`** — effective flag from hierarchy: UI
  (`CoreAiChatConfig.EnableStreaming`) → per-agent (`AgentBuilder.WithStreaming`) → global
  (`CoreAISettings.EnableStreaming`).
- ✨ **`CoreAiChatPanel`** honors all three layers; disabling any layer forces non-streaming for the panel.

### 🎬 Demo Scene

- ✨ **`CoreAI → Setup → Create Chat Demo Scene`** — new menu item; creates
  `Assets/CoreAiUnity/Scenes/CoreAiChatDemo.unity` with:
    - `Main Camera`, `Directional Light`, `EventSystem`;
    - `CoreAILifetimeScope` wired to `CoreAISettings`, `AgentPromptsManifest`, `LlmRoutingManifest`, `PrefabRegistry`,
      `GameLogSettings`;
    - `UIDocument` with `CoreAiChat.uxml` + `CoreAiChat.uss` and `PanelSettings` (1920×1080, ScaleWithScreenSize);
    - `CoreAiChatPanel` + demo asset `CoreAiChatConfig_Demo.asset`.
- ✨ **`CoreAI → Setup → Open Chat Demo Scene`** — opens the created scene in one click.

### 🧪 Tests

- ✅ **`ThinkBlockStreamFilterEditModeTests`** — full coverage of `CoreAI.Ai.ThinkBlockStreamFilter`: split tags (one
  char at a time), multiple blocks, `Flush()` / `Reset()`, case insensitivity, pseudo-tags (`<b>`, `2 < 3`), unclosed
  `<think>`, long reasoning (50+ chunks).
- ✅ **`CoreAiChatServiceEditModeTests`** — `IsStreamingEnabled` hierarchy (UI → per-agent → global) for both overloads
  (`uiFallback` / `uiOverride`), `SendMessageAsync` / `SendMessageStreamingAsync` / `SendMessageSmartAsync` with fake
  `ILlmClient`.
- ✅ **`CoreAiChatConfigEditModeTests`** — ScriptableObject defaults (including `EnableStreaming == true`).
- ✅ `CoreAISettingsAssetEditModeTests` — default `EnableStreaming` assertion added.
- ✅ **`SecureLuaSandboxEditModeTests`** — `SecureLuaEnvironment.StripRiskyGlobals` per removed global (`io`, `os`,
  `debug`, `load`, `loadfile`, `dofile`, `require`), plus `LuaExecutionGuard` (timeout / max steps / fast code /
  non-function argument) and `LuaCoroutineHandle` (Resume/Kill/budgetPerResume).
- ✅ **`LuaToolEditModeTests`** — `LuaTool.ExecuteAsync` (success, empty code, null code, executor throws, cancellation),
  `CreateAIFunction`, constructor null-arg validation, `LuaLlmTool` metadata (`Name`, `AllowDuplicates`, `Description`,
  `ParametersSchema`).
- ✅ `SmartToolCallingChatClientEditModeTests` — duplicate detection (`allowDuplicateToolCalls=false`), per-tool
  `AllowDuplicates=true`, `tool not found`, `tool throws exception`.
- ✅ `InGameLlmChatServiceEditModeTests` — rate limiter: window overflow, `maxRequestsPerWindow=0` (disabled), rejected
  request not stored, sliding window.

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.20.2**

## [0.20.1] - 2026-04-23

### 🐛 Streaming Fixes

- 🐛 **Fixed `Create can only be called from the main thread`** in `StreamingPlayModeTests`.
  `Streaming_ReturnsChunks_WithDoneFlag`, `Streaming_CancellationToken_StopsStream`,
  `Streaming_ThinkBlocks_StrippedFromResponse`, and `ThreeLayerPrompt_AllLayersApplied` used to wrap `await foreach` in
  `Task.Run`, so `UnityWebRequest` / `DownloadHandlerBuffer` were created on the thread pool and failed. Streaming and
  `CompleteAsync()` now run as async methods on the Unity main thread via `UnitySynchronizationContext`.
- 🐛 **Stream cancellation:** `MeaiOpenAiChatClient.GetStreamingResponseAsync()` now calls `webReq.Abort()` when
  `CancellationToken.IsCancellationRequested`, not only throwing `OperationCanceledException` (important for
  OpenRouter/remote HTTP where sessions may keep billing).
- 🔧 **`MeaiLlmClient.CompleteStreamingAsync()`** rewritten around stateful `ThinkBlockStreamFilter` (old per-chunk regex
  missed split `<think>` / `</think>` across SSE chunks). Guarantees a final `IsDone=true` chunk.
- 🔧 **`CoreAiChatPanel`** — local state machine replaced with shared `ThinkBlockStreamFilter` (DRY between UI and LLM
  layers).

### Tests

- ✅ All four `StreamingPlayModeTests` pass (previously all four failed).
- ✅ 27 EditMode tests (`ThinkBlockFilterEditModeTests` + `StreamingAndPromptsEditModeTests`) pass.

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.20.1**

## [0.20.0] - 2026-04-23

### 🗨️ Universal Chat Module (NEW)

- ✨ **`CoreAiChatConfig`** — ScriptableObject chat settings in Inspector (`Assets → Create → CoreAI → Chat Config`):
  roleId, title, welcome, icons, streaming on/off, sizes, input limits.
- ✨ **`CoreAiChatPanel`** — MonoBehaviour + UI Toolkit controller: works out of the box, streaming + non-streaming,
  think-block filtering, virtual hooks (`OnMessageSending`, `OnResponseReceived`, `FormatResponseText`,
  `CreateMessageBubble`).
- ✨ **`CoreAiChatService`** — chat without UI: streaming, history, 3-layer prompts. `TryCreateFromScene()` for DI
  resolve.
- ✨ **UXML/USS template** — `CoreAiChat.uxml` + `CoreAiChat.uss` dark theme, `coreai-` class prefix.
- ✨ **Think-block filtering** — streaming state machine hides `<think>...</think>`; typing indicator while the model
  “thinks”.
- 📚 **`README_CHAT.md`** — quick start, extension, programmatic API, custom styles.

### Streaming API

- ✨ **Real SSE streaming in `MeaiOpenAiChatClient`** — `stream: true`, parsing `data:` lines and `delta.content` chunks.
- ✨ **`MeaiLlmClient.CompleteStreamingAsync()`** — streams via `IChatClient.GetStreamingResponseAsync()` with automatic
  `<think>` filtering.
- 🔧 **DRY `MeaiOpenAiChatClient`** — `BuildMessagesPayload()` and `BuildToolsPayload()` shared by `GetResponseAsync` and
  `GetStreamingResponseAsync`.

### 3-Layer Prompt Architecture

- 🔧 **`AiPromptComposer`** — constructor extended with `AgentMemoryPolicy` and `ICoreAISettings` for 3-layer prompt
  build.

### Tests

- 🧪 **EditMode**: `StreamingAndPromptsEditModeTests` (13 tests: 3-layer composition, AgentMemoryPolicy, LlmStreamChunk,
  default streaming fallback).
- 🧪 **EditMode**: `ThinkBlockFilterEditModeTests` (10 tests: regex + state machine for `<think>` blocks).
- 🧪 **PlayMode**: `StreamingPlayModeTests` (4 tests: streaming chunks, cancellation, think-block stripping, 3-layer
  prompt with a real LLM).

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.20.0**

## [0.19.1] - 2026-04-14

### Fixes & Stability

- 🐛 **Duplicate tool-call protection:** clarified how `MeaiLlmClient` resets failed-call counters within a session.
  Per-request `executedSignatures` fully isolates each call.
- 🔧 **Test harness `Agent.cs`:**
    - Test phrases exposed in the Inspector `[TextArea]` for live scenario tweaks and to avoid the LLM looping on
      identical prompts.
    - Added `ClearMemory()` to deliberately clear history (reset bot context between button presses so the model does
      not anchor on prior mistakes).
- 📝 **Docs:** clarified `SceneLlmAgentProvider` with `DontDestroyOnLoad` — you need an `LLMAgent` component in the scene
  or a registered `LlmUnityAgentName`.

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.19.1**

## [0.19.0] - 2026-04-10

### Crafting & Validation

- ✨ **`CompatibilityChecker`** — ingredient compatibility checks (2/3/4+ item rules, groups, custom validators)
- ✨ **`CompatibilityLlmTool`** — `ILlmTool` wrapper for function calling
- ✨ **`JsonSchemaValidator`** — validates JSON from the LLM (types, ranges, enums)
- 🧪 **45+ EditMode tests** (`CompatibilityAndSchemaEditModeTests.cs`)
- 🧪 **3 PlayMode tests** (`CompatibilityToolPlayModeTests.cs`) with a real LLM

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.19.0**

## [0.18.0] - 2026-04-10

### Architecture — LifetimeScope Decomposition & DI Cleanup

- 🔧 **`CoreAILifetimeScope.Configure()`** — split from 200+ lines into modular installers:
    - `LlmPipelineInstaller` — LLM clients, routing, logging decorator, orchestrator metrics.
    - `WorldCommandsInstaller` — Lua bindings, prefab registry, world executor, game config store.
    - `Configure()` is now ~40 lines with clear sections.
- ✨ **`ILlmAgentProvider` / `SceneLlmAgentProvider`** — abstraction for resolving `LLMAgent` with lazy caching. Removed
  `FindFirstObjectByType<LLMAgent>` from the DI composition root.
- 🔧 **`CoreAISettings.Instance = settings`** — replaces the 17-line `SyncToStaticSettings()` block. The static
  `CoreAISettings` proxy now delegates to the DI instance automatically.
- ❌ **`SyncToStaticSettings()`** — removed (replaced by `CoreAISettings.Instance = settings`).
- 🧪 **Tests**:
    - `CoreAISettingsSyncEditModeTests` — rewritten for `Instance` delegation (4 tests instead of 1).
    - `LuaAiEnvelopeProcessorEditModeTests` — cleanup updated via `ResetOverrides()`.

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.18.0**

## [0.16.0] - 2026-04-09

### PlayMode Tools & Editor

- ✨ **`SceneLlmTool`** — runtime scene inspection tool. Lets the LLM search/analyze hierarchy and adjust `Transform` on
  `GameObject`s safely on the main thread via UniTask.
- ✨ **`CameraLlmTool`** — vision tool for PlayMode screenshots (`capture_camera`) returning a Base64 JPEG `dataUri`.
- 🛠 **`CoreAiPrefabRegistryAsset` automation** — `OnValidate` fills `Key` from AssetDatabase GUID and syncs `Name` when
  prefabs are assigned in the Inspector.

## [0.15.0] - 2026-04-09

### Tool Calling Engine

- ✨ **Robust JSON extraction** — rewrote tool-call parsing in `LlmUnityMeaiChatClient.TryParseToolCallFromText`. Fragile
  regex removed; flexible brace scanning (`IndexOf('{')`).
- ⚙️ **Reasoning-mode stripping** — preprocess responses before tool parsing: strips `<think>...</think>` chains so JSON
  parsing does not break on “thinking aloud” (DeepSeek/Qwen).

### Editor UX

- ✨ **Auto asset bootstrap** — `[InitializeOnLoadMethod]` in `CoreAIBuildMenu` ensures required `ScriptableObject`
  assets exist when the project loads.
- ✨ **Quick Settings menu** — **CoreAI → Settings** jumps to the global `CoreAISettings.asset`.

## [0.13.0] - 2026-04-09

### Action / Event System

- ✨ `DelegateLlmTool`, `CoreAiEvents`, and `AgentBuilder` extensions (via `com.neoxider.coreai 0.13.0`).
- 📝 Updated `TOOL_CALL_SPEC.md` and `AGENT_BUILDER.md` with examples and trigger prompting.
- 🧪 **EditMode tests** for `CoreAiEvents` and `AgentBuilder.WithAction`.
- 🧪 **PlayMode test** `CustomAgentsPlayModeTests.CustomAgent_Helper_WithAction` for `DelegateLlmTool`.

## [0.12.0] - 2026-04-08

### Unified Logger (`ILog`)

- 🔧 **UnityLog** — `ILog` implementation from CoreAI.Core; maps `LogTag` → `GameLogFeature`
- 🔧 **CoreServicesInstaller** — registers `ILog` (`UnityLog`) as DI singleton and sets `Log.Instance`
- 🔧 **GameLoggerUnscopedFallback** — automatic `Log.Instance` fallback before DI init
- 🔧 **CoreAIGameEntryPoint** — migrated from `IGameLogger` to `ILog`
- 🔧 **WorldTool** — logging migrated to `ILog` with `LogTag.World`
- ❌ Removed manual `Log.Instance` wiring from `CoreAILifetimeScope`
- 🔧 **`MemoryToolAction` unification** (Core 0.12.0) — single enum; `AgentBuilder.WithMemory()` applies correctly via
  `policy.ConfigureRole()`.
- ℹ️ `IGameLogger` kept as an internal Unity-layer interface (`FilteringGameLogger`, `GameLogSettingsAsset` unchanged)

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.12.0**

---

## [0.11.0] - 2026-04-07

### Universal System Prompt Prefix

- ✨ **`CoreAISettingsAsset.universalSystemPromptPrefix`** — Inspector field (“General settings”)
- ✨ **`CoreAISettings.UniversalSystemPromptPrefix`** — static property for programmatic override
- ✨ **`SyncToStaticSettings()`** — synced on startup from `CoreAILifetimeScope`
- ✨ Prefix applies automatically to all agents (built-in and custom)

### Temperature (shared across backends)

- ✨ **`CoreAISettingsAsset.temperature`** — default changed from `0.2` to `0.1`
- ✨ **`CoreAISettings.Temperature`** — static property (default `0.1`)
- ✨ Temperature applies to LLMUnity and HTTP API
- ✨ **`AgentBuilder.WithTemperature(float)`** — per-agent override
- ✨ **`AgentConfig.Temperature`** — config property
- ✨ Inspector field “Temperature” under “General settings”

### MaxToolCallIterations (no longer hard-coded)

- ✨ **`CoreAISettingsAsset.maxToolCallIterations`** — Inspector field (default 2)
- ✨ **`CoreAISettings.MaxToolCallIterations`** — static property
- ✨ **`MeaiLlmClient`** reads from settings instead of hard-coded `MaximumIterationsPerRequest = 2`

## [0.7.0] - 2026-04-06

### Unified MEAI tool-calling format (MAJOR)

**All tool calls now use one MEAI function-calling shape**

#### Added

- ✨ **`LuaTool`**: MEAI `AIFunction` for Programmer Lua execution
- ✨ **`LuaLlmTool`**: `ILlmTool` wrapper for Lua
- ✨ **`InventoryTool`**: MEAI `AIFunction` for Merchant inventory reads
- ✨ **`InventoryLlmTool`**: `ILlmTool` wrapper for inventory
- ✨ **Merchant agent**: NPC merchant with tools (`get_inventory` + memory)
- ✨ **`AgentBuilder`**: fluent builder for custom agents/tools
- ✨ **`AgentMode`**: `ToolsOnly`, `ToolsAndChat`, `ChatOnly`
- ✨ **`WithChatHistory()`**: session dialog context in RAM
- ✨ **`WithMemory()`**: persistent memory across sessions (JSON file)
- ✨ **Tool-call retry**: up to 3 automatic attempts on failed tool calls with error feedback
  (`CoreAISettings.MaxToolCallRetries`)

#### Changed

- 🔧 **`LlmUnityMeaiChatClient.TryParseToolCallFromText`**: normalized to `{"name": "...", "arguments": {...}}`
- 🔧 **All tools via MEAI**: Memory + Lua flow through `FunctionInvokingChatClient`
- 🔧 **`ProgrammerResponsePolicy` simplified**: no fenced-block checks
- 🔧 **`AgentMemoryPolicy.SetToolsForRole()`**: attach custom tools to a role
- 🔧 **Prompts updated**: Programmer + Merchant use the unified format

#### Removed

- ❌ **`AgentMemoryDirectiveParser`**: removed — MEAI pipeline only
- ❌ **Fallback parsing in `AiOrchestrator`**: memory via `FunctionInvokingChatClient`
- ❌ **Fenced blocks** (```memory, ```lua): not used for tool calls

#### Breaking changes

- **Programmer** now calls the `execute_lua` tool instead of fenced ```lua blocks
- **Memory tool** shape: `{"tool": "memory", ...}` → `{"name": "memory", "arguments": {...}}`
- **`MaxLuaRepairRetries`** (formerly `MaxLuaRepairGenerations`) changed from 4 → 3

#### Tests

- ✨ **`AgentBuilderEditModeTests`** — 8 builder tests
- ✨ **`CustomAgentsPlayModeTests`** — 3 custom-agent tests (Merchant, Analyzer, Storyteller)
- 🔧 **`MeaiToolCallsEditModeTests`** — MemoryTool, LuaTool, JSON parsing
- 🔧 **`LuaExecutionPipelineEditModeTests`** — expected retries updated (4→3)
- 🔧 **`RoleStructuredResponsePolicyEditModeTests`** — Programmer allows any text
- 🔧 All PlayMode tests updated for unified tool format v0.7.0

#### Documentation

- 📝 **`AGENT_BUILDER.md`** — full builder guide
- 📝 **`TOOL_CALL_SPEC.md`** — updated tool spec
- 📝 **`CHAT_TOOL_CALLING.md`** — Merchant NPC tool calling
- 📝 **`DEVELOPER_GUIDE.md`** — refreshed sections

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.7.0**

---

## [0.6.1] - 2026-04-06

### Tool-calling fallback for LLMs without structured `tool_calls`

- 🔧 **`LlmUnityMeaiChatClient.TryParseToolCallFromText`**: fallback parses JSON tool calls from plain model text
- 🔧 **Qwen3.5-2B support**: model returns tool JSON as text, not structured `tool_call` — now detected and converted to
  `FunctionCallContent` for MEAI
- 🔧 **Recognized shapes:**
    - `{"tool": "memory", "action": "write", "content": "..."}`
    - `{"name": "memory", "arguments": {...}}`
    - ```json\n{...}\n``` fenced blocks

### Fixes

- ✅ **Memory tool works**: `FunctionInvokingChatClient` recognizes the call and runs `MemoryTool.ExecuteAsync()`
- ✅ **Memory persists across calls**: Craft 2 sees Craft 1 memory

### Documentation

- Troubleshooting sections updated in `LLMUNITY_SETUP_AND_MODELS.md`

---

## [0.6.0] - 2026-04-05

### Microsoft.Extensions.AI full integration

- ✨ **`MeaiLlmUnityClient`**: full Microsoft.Extensions.AI integration for LLMUnity
- ✨ **`FunctionInvokingChatClient`**: MEAI automatic tool calling
- ✨ **`IChatClient` implementation**: internal wrapper over `LLMAgent`
- ✨ **`MemoryTool.CreateAIFunction()`**: builds MEAI `AIFunction`

### Removed

- ❌ **`LlmUnityLlmClient`**: replaced by `MeaiLlmUnityClient`
- ❌ **`MeaiChatClientAdapter`**: removed — integration is `MeaiLlmUnityClient`

### Documentation

- Updated: `MemorySystem.md`, `DEVELOPER_GUIDE.md`, `DGF_SPEC.md`, `LLMUNITY_SETUP_AND_MODELS.md`

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.6.0**

---

## [0.5.0] - 2026-04-05

### LLM response validation

- ✨ **Role-specific validation policies**: six classes validating each role’s output
- ✨ **`CompositeRoleStructuredResponsePolicy`**: routes validation by `roleId`
- ✨ **20 new EditMode tests**: broad policy coverage
- ✅ **Automatic retry**: failed validation triggers a follow-up request with hints

### GameConfig system

- ✨ **`UnityGameConfigStore`**: `IGameConfigStore` backed by ScriptableObjects
- ✨ **DI wiring**: registered in `CoreAILifetimeScope`
- ✨ **EditMode tests**: nine tests (policy, read, update, round-trip)
- ✨ **PlayMode tests**: three tests (AI read/modify/write, no access, multi-key)
- ✨ **`GAME_CONFIG_GUIDE.md`**: developer guide

### Analyzer tests

- ✨ **`AnalyzerEditModeTests`**: ten tests (prompts, telemetry, validation, orchestrator)

### Tests

- ✨ **`RoleStructuredResponsePolicyEditModeTests.cs`**: 20 policy tests
- ✨ **`GameConfigEditModeTests.cs`**: nine tests for `GameConfigTool` / `GameConfigPolicy`
- ✨ **`GameConfigPlayModeTests.cs`**: three tests with a real AI
- ✨ **`AnalyzerEditModeTests.cs`**: ten Analyzer-role tests

### Dependencies

- Bumped dependency on `com.neoxider.coreai` to **0.5.0**

---

## [0.4.0] - 2026-04-05

### Tool calling support

- ✨ **`LlmUnityLlmClient.SetTools()`**: LLMUnity tool calling
- ✨ **Tools in system prompt**: tools appended to the model system prompt
- ✨ **`OpenAiChatLlmClient` tools**: OpenAI-compatible `tools` array support

### Architecture

- Shared **`ILlmClient`** surface for:
    - **OpenAI HTTP** (CoreAI) — tools in JSON body
    - **LLMUnity** (CoreAI Unity) — tools in system prompt
- **`CoreAILifetimeScope`** registers tool-capable clients

### Tests

- ✨ Tests updated for tool calling
- PlayMode coverage for LLMUnity + memory tool

---

## [0.3.0] - 2026-04-04

### MEAI integration

- Updated for **Microsoft.Extensions.AI** function calling
- Agent system prompts use the MEAI format
- Tests updated for the MEAI pipeline

### Tests

- ✨ **`MemoryToolMeaiEditModeTests.cs`**: eight MEAI integration tests
- ✅ PlayMode tests updated for JSON/MEAI format
- ✅ Removed legacy `AgentToolCallParser` tests
- **+50 tests** overall for MEAI coverage

### Documentation

- **`AI_AGENT_ROLES.md`**: roles updated for MEAI
- New MEAI function-calling guides

## [0.2.0] - 2026-04-04

### Layout

- **CoreAI.Source** sources live under **`Assets/CoreAiUnity/Runtime/Source/`** (previously under
  `Packages/com.neoxider.coreai/Runtime/Source/`). UPM dependencies for this package: **MessagePipe**,
  **MessagePipe.VContainer**, **UniTask**, **LLMUnity** (plus **`com.neoxider.coreai`** transitively).

### Logging (release requirement)

- **Editor:** menu/setup messages go through **`CoreAIEditorLog`** (single `Debug.*` choke point for the Editor layer).
- **Tests:** version stores and LLM helpers use **`NullGameLogger`** or **`GameLoggerUnscopedFallback`** — no raw
  **`Debug.Log`** in core test logic.

### Other

- Version aligned with **`com.neoxider.coreai` 0.1.3** (`package.json` dependency).

## [0.1.2] - earlier

Baseline Unity host package. See git history.
