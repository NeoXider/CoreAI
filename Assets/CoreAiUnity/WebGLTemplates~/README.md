# CoreAI web template

The loader uses Unity's `PRODUCT_VERSION`. Before a CoreAI release build, set the one `bundleVersion:` line in
`ProjectSettings/ProjectSettings.asset` to the release version in
`Assets/CoreAIMods/Runtime/Infrastructure/ProjectArchiveBuildInfo.cs`. For this checkout the setting is
`bundleVersion: 7.56.2`.

The page around a CoreAI WebGL player: the canvas fills the browser window (or the host's iframe), a loading screen
shows a progress bar with percent and stage, and a failed load or a crash ends in a readable message with a Reload
button instead of a frozen bar or an `alert()`. Plain HTML, CSS and JavaScript, no external requests, about 22 KB.

This README sits next to the template folder on purpose: Unity copies every file inside a template folder into the
build output (only `thumbnail.png` stays behind), so documentation inside `CoreAI/` would ship with every game.

## Install and select

**CoreAI → Setup → Install WebGL Template** copies `WebGLTemplates~/CoreAI` from this package into
`Assets/WebGLTemplates/CoreAI` and selects it (`PlayerSettings.WebGL.template = PROJECT:CoreAI`). Unity lists only
templates in `Assets/WebGLTemplates` and in the editor installation, so the copy is the mechanism. Re-run the menu
item after a package update to take the new version (it replaces the folder, local edits included).

| File | Ships in the build | Purpose |
|---|---|---|
| `index.html` | yes (preprocessed) | page, loader configuration and page script |
| `TemplateData/style.css` | yes (preprocessed) | page and loading-screen styles |
| `thumbnail.png` | no | the picture in Player Settings → Resolution and Presentation → WebGL Template |

The favicon and the loading-screen mark are inline SVG; there are no image files.

## Shader warm-up

In the repository's fast and final WebGL builds, an empty scene named `<game>.Warmup.unity` next to the first
game scene is inserted before it. The Web player loads a collection from any
`Resources/CoreAIShaderWarmup/<game>.shadervariants` path and opens the game scene after warm-up. This also
works with a custom Build Profile that lists the empty scene first and its game scene second.

Add `CoreAiShaderWarmupLoader` to a dedicated root object in an empty first scene in the Build Profile. Include the game scene
in the same profile and set the component's **Next Scene** to its name or asset path. Assign a
`ShaderVariantCollection` to **Collection** and leave that collection out of Graphics Settings'
**Preloaded Shaders** so it runs through the loading screen. Without a collection the loader opens
the next scene directly. With **Next Scene** empty, the host controls the transition. The root object
retains the collection across scene loads so Unity can keep the warmed variants in memory.

The CoreAI page shows **Warming shaders**, with progress by warmed variant count, then **Opening game**, on
the same bar the download filled to 60 % (shaders 60-85 %, the scene 85-95 %, a holding game the rest).
**Variants Per Frame** defaults to one. Other hosts can use the C# `ProgressChanged` event for their own
loader. Each progressive warm-up call can still block inside a driver link, timed by
`CoreAI.Look.WarmShaderVariants` in the Unity Profiler.
[Unity 6000.6 progressive warm-up](https://docs.unity.com/en-us/engine/6000.6/script-reference/unityengine/shadervariantcollection/warmupprogressively).

Unity 6000.6 exposes no Web player setting or `PlayerSettings.WebGL` option to request non-blocking
shader link checks. A browser can support `KHR_parallel_shader_compile` while the Unity backend
still queries `LINK_STATUS` synchronously. [Web Player settings](https://docs.unity.com/en-us/engine/6000.6/manual/platform-specific/webgl/develop/class-player-settings-web-gl),
[`PlayerSettings.WebGL`](https://docs.unity.com/en-us/engine/6000.6/script-reference/unityeditor/playersettings/webgl),
[Khronos extension](https://registry.khronos.org/webgl/extensions/KHR_parallel_shader_compile/).

## What the page does

- **Full window.** The canvas fills the viewport, follows resizes and orientation changes (`100dvh`, safe areas via
  `viewport-fit=cover` and `env(safe-area-inset-*)`), and the page never scrolls. The engine keeps the drawing
  buffer matched to the canvas (`matchWebGLToCanvasSize`, Unity's default) at the device pixel ratio, capped at **2**
  by default: a phone at DPR 3 would otherwise draw 2.25 times the pixels for little visible gain. The cap follows
  browser zoom and monitor changes.
- **Loading screen.** Title (the product name), version, a bar and percent from Unity's progress callback, and a
  stage line inferred from it: *Downloading* (the loader reports downloads as 0-90 %), *Preparing the engine*
  (90 %: WebAssembly compiles), *Starting* (100 %: the first scene loads), *Ready*. The loader names no stages itself.
  The screen fades out two frames after the instance resolves, so the first engine frame is already on the canvas.
  It is the game's default loading screen: a scene that builds its first view behind it holds it with
  `CoreAiDefaultLoadingScreen.Hold()` (C#, before the scene finishes loading), shows its own stage with
  `CoreAiDefaultLoadingScreen.Report(text, progress)`, and lifts it with Lua
  `ReplicatedFirst:RemoveDefaultLoadingScreen()`; the holder calls `LiftIfOverdue()` every frame, so a hold ends
  after `CoreAiDefaultLoadingScreen.MaxHoldSeconds` (60 s) at the latest. A hold that arrives after the screen
  lifted is ignored.
  With no progress for 45 seconds a note and a Reload button appear (loading continues).
- **Errors.** A loader error banner (for example a build served without the right `Content-Encoding`), a rejected
  start (no WebGL 2, no WebAssembly, out of memory) or a missing loader script shows the message, a hint and Reload.
  An error after the start shows the same panel with **Continue**; after Continue further runtime errors go to the
  console only. Warnings (a wrong `Content-Type` for the `.wasm`) appear as toasts for eight seconds. Opened from
  `file://`, the page says it needs a web server (CoreAI ships `tools/webgl-launcher`).
- **Input.** After the first frame the canvas has keyboard focus, and a press on the canvas focuses it again. While the
  canvas has focus, Tab, the arrows, Page Up/Down, Home, End, Space, F1, F3, F6, F7, F10 and a lone Alt no longer
  scroll the page or the host page or move focus away; `/` and `'` no longer open Firefox's quick find. Nothing with
  Ctrl, Alt or Meta is touched, and neither are F5, F11 and F12, so reload, close tab, fullscreen and dev tools keep
  working. Space, `/` and `'` are cancelled on `keypress`, not `keydown`, so the engine still receives the typed
  character. The mouse wheel (without Ctrl, which is browser zoom), the context menu, dragging and text selection are
  blocked on the game; `touch-action: none` stops pan and pinch on the canvas.
- **Pointer lock** stays the game's decision; the template never requests it. Unity drops the promise of
  `requestPointerLock()`, and a refusal (a background tab, Esc pressed quickly) used to reach Unity's error handler as
  an unhandled rejection and stop the player; the template catches it and the game stays unlocked.
- **Fullscreen button** in the bottom-right corner: it makes the whole page fullscreen (`#coreai-app`, also the
  `fullscreenElementID` Unity uses for `Screen.fullScreen`), hides itself in fullscreen, while the pointer is locked
  and where fullscreen is unavailable (iPhone Safari, an iframe without `allow="fullscreen"`).
- **URL untouched.** The page reads `?maxDpr` and never rewrites the address, so parameters the game reads itself
  (`?coreaiMcp=8591#coreaiMcpKey=...`) arrive intact. The "Leave site?" guard is the game's, not the template's.
- **Development builds** add a Profile button to the corner toolbar, and *Show Diagnostics Overlay* adds a Diagnostics
  button.

### Keyboard and `WebGLInput.captureAllKeyboardInput`

Unity's default (`true`) makes the engine read keys typed anywhere on the page. CoreAI's chat panel sets it to
`false` (`CoreAiChatPanel`, so HTML text fields keep their keys); the engine then reads keys only while the canvas has
focus, which is why the template gives the canvas focus after the first frame, on every press on it and when the window
regains focus with nothing focused. The template's key filters are attached to the canvas, so they act only while it
has focus in both modes. Which keys the engine itself cancels is the engine's decision.

## Settings without editing HTML

**Player Settings → Resolution and Presentation**, below the template list, shows one field per custom variable of
the selected template. Empty fields use the default.

| Field (variable) | Default | Meaning |
|---|---|---|
| `COREAI_LOADING_TITLE` | the product name | Title on the loading screen |
| `COREAI_LOADING_BACKGROUND` | dark gradient | Any CSS `background` value for the loading screen; an invalid value is ignored |
| `COREAI_MAX_DPR` | `2` | Cap on the device pixel ratio the game renders at, 0.5 to 8 |
| `COREAI_FULLSCREEN_BUTTON` | shown | `off`, `false`, `no`, `0` or `hide` hides the button |

Unity's own settings still apply: **Product Name**, **Version** and **Company Name** (title, version, cache key),
**Splash Image → Background Color** (page and canvas colour, also the mobile browser's theme colour) and the WebGL
**Background Image** (loading-screen background unless `COREAI_LOADING_BACKGROUND` is set).

### At run time

- URL parameter `?maxDpr=1.5` overrides the cap for one visit (`?maxDpr=1` for a slow phone, `?maxDpr=3` for full
  sharpness on a DPR 3 screen).
- `window.coreaiPage` (for a `.jslib` or the console): `setMaxDevicePixelRatio(value)` (returns `false` for a value
  outside 0.5-8), `maxDevicePixelRatio`, `setFullscreenButtonVisible(bool)`, `setShaderLoaderProgress(stage, progress,
  text)` (the loader stages: 0 lifts it, 1 shaders, 2 the scene, 3 a holding game; `progress` is the bar position,
  `text` the stage line), and `instance` (the Unity instance once started). Changes apply from the next frame.

## Embedding in an iframe (itch.io and similar)

The page assumes nothing about the top-level window: Reload reloads the frame, and nothing navigates `top`. The host
grants browser features with the iframe's `allow` attribute:

```html
<iframe src="https://example.com/game/" allow="fullscreen; gamepad; microphone; clipboard-read; clipboard-write; autoplay"></iframe>
```

`fullscreen` for the button and `Screen.fullScreen`, `gamepad` for controllers, `microphone` for the planned voice
input, `clipboard-read`/`clipboard-write` for copy and paste, `autoplay` for sound before the first click. A sandboxed
iframe also needs `allow-scripts allow-same-origin allow-pointer-lock` (same origin for IndexedDB, where CoreAI keeps
memory, mods and worlds). Browsers partition storage by the top-level site, so a game embedded on two sites keeps two
separate sets of saved data. Keys reach the game once the player has clicked into the frame; when the page starts
without focus it shows "Click the game to use the keyboard."

## Serving

A WebGL build does not run from `file://`. Serve the build folder over HTTP with `Content-Encoding: gzip` for `.gz`
and `br` for `.br` files (or build with Decompression Fallback) and `application/wasm` for the `.wasm`. Not every
browser decodes Brotli over plain HTTP; use HTTPS or gzip there. CoreAI's `tools/webgl-launcher` serves a local build.

## Changing the template

The page script must keep `config.autoSyncPersistentDataPath = true;` on a line of its own:
`CoreAIWebGlPersistentDataSyncBuildGuard` fails the build without it, because it is the only channel that persists
CoreAI's data to IndexedDB. Keep `index.html` free of `/*`: the guard strips block comments before it looks for the
line. In the CoreAI repository the package copy is the source: edit `WebGLTemplates~/CoreAI`, copy it over
`Assets/WebGLTemplates/CoreAI`, then run `node tools/webgl-template-preview/preview.mjs` (renders the template with
Unity's preprocessor, checks it and writes previews with a simulated loader) and `python tools/check_format_safety.py`.
