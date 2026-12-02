# WebGL build troubleshooting (IL2CPP / LLVM / Editor)

Symptoms and mitigations when **Player → WebGL** fails in a large sample project (e.g. this repo with Roguelite
example + CoreAI).

## `CS0103: The name 'WebGLInput' does not exist in the current context`

**Switch the active build target to WebGL *first*, then build.** This is the single most common way
to lose an hour here.

`UnityEngine.WebGLInput` lives in `UnityEngine.WebGLModule.dll`, and Unity adds that assembly to the
compilation reference set **only when the editor's active build target is already WebGL**. A
`#if UNITY_WEBGL` guard does not save you: the define is on while building for WebGL, so the code is
compiled, but the reference is absent when the build was started from a different active target (Android, Standalone…).
The result is `CS0103` on a symbol that plainly exists.

**Fix:** switch the platform to WebGL (also make sure the selected build target *group* is WebGL),
let the domain reload and recompilation finish, and only then start the build. Do **not** work around
it in source with reflection — that hides a real project-configuration error.

## `Error building Player because scripts are compiling`

Starting a build right after a platform switch races the recompilation that switch triggers. Wait
until both `EditorApplication.isCompiling` and `EditorApplication.isUpdating` are false, confirm the
console is error-free, then build. Automated build scripts must poll for this explicitly.

## Managed stripping and DI (what is actually verified)

CoreAI ships WebGL as **IL2CPP** with managed stripping level **Medium** and
`il2cppCodeGeneration = OptimizeSize` (**Faster (smaller) builds**), compressed **Brotli** with the JS
decompression fallback on — hence the `*.unityweb` file names, which a plain static HTTP server can serve
as-is. Player settings cannot ship in a package, so set **Managed Stripping Level = Medium** (not High)
and **IL2CPP Code Generation = Faster (smaller) builds** in your own project.

At that stripping level the VContainer registrations, `RbxWorldHost` instance binding, bundled-mod
seeding, the Lua VM and mod-driven `Instance.new` part spawning are all **verified working in a real
WebGL player**. The protection comes from the `link.xml` at the root of `com.neoxider.coreaiunity`
(`Assets/CoreAiUnity/link.xml`), which preserves the Lua VM, the CoreAI assemblies, the Rbx API
assemblies and VContainer. Unity picks up package `link.xml` files automatically, so a consumer project
needs no `link.xml` of its own for CoreAI.

**If DI or reflection resolves types from your own assemblies, add them to your project's own
`link.xml`** — CoreAI's covers CoreAI's assemblies only. A container that builds in the editor but
fails to resolve only in the WebGL player is almost always this.

## `[CoreAI] Build aborted: … API key` (BuildFailedException)

CoreAI refuses to build a player that would ship a provider key. Two guards throw `BuildFailedException` before
compilation starts:

- **`CoreAIResourcesApiKeyBuildGuard`** — **any platform**: a `CoreAISettings` asset under a `Resources/` folder
  (default `Assets/Resources/CoreAISettings.asset`) has a non-empty `apiKey` or `secondaryApiKey`. Even a local
  placeholder (`lm-studio`) fails. `Resources` assets are packed into the player and the string is recoverable.
- **`CoreAIProductionSettingsValidator`** — **WebGL only**: a non-empty `ApiKey` combined with `ClientOwnedApi`,
  `ClientLimited`, or `ServerManagedApi`. Every `CoreAISettings` asset in the project is checked, not just one.

**Fix:** clear the key field on the committed asset(s) and supply it at runtime — `CoreAiBackend.SetApiKey`, an
environment variable, or secure storage — or move to `ServerManagedApi` with no client-side key. The message names the
offending asset path. Run `CoreAI/Validate Production Settings` to see the same findings without starting a build.

## `LLVM ERROR: out of memory` (clang on `Il2CppGenericMethodPointerTable.c`)

The WebGL toolchain compiles huge generated C files with **clang**. **32-bit** `clang.exe` is limited to ~2–4 GB address
space; **Il2CppGenericMethodPointerTable.c** is often very large, so the compiler can exhaust memory even if the machine
has free RAM.

**Mitigations (try in order):**

1. **Close other heavy apps** (browsers, IDEs on the same drive) and retry; ensure **page file** is not disabled on
   Windows.
2. **Player Settings → Publishing Settings → Enable Exceptions** — use **Explicitly Thrown** or **None** instead of
   **Full** to reduce generated code size where acceptable.
3. **IL2CPP Code Generation = Faster (smaller) builds** (`OptimizeSize`) and **Managed Stripping Level = Medium** — the
   verified CoreAI setup above. `OptimizeSize` shrinks the generic-method tables (Lua-CSharp produces many); do not go
   to **High** stripping, which the CoreAI preserve rules are not verified for.
4. **Reduce managed code in the WebGL build** — disable optional **assemblies** / define constraints so test-only or
   Editor-only code is not referenced from player code.
5. **IL2CPP additional arguments** (Project Settings → Player → Other Settings) — e.g. limit parallel compile jobs to
   lower peak memory (Unity documents vary by version; search Unity manual for *IL2CPP additional arguments* and *max
   parallel jobs* for your editor).
6. **Build on a machine with more free RAM** or use a **CI** agent sized for WebGL IL2CPP.

This is **not** a CoreAI package defect; it is a toolchain / project-size constraint.

## `IOException: … com.unity.dedicated-server` (“insufficient system resources”)

Often appears alongside **FileSystemWatcher** stacks while Unity or the OS enumerates `ProjectSettings/Packages`.
Typical causes:

- **Handle / thread exhaustion** during a long WebGL build (many file watchers).
- **Antivirus / sync** (OneDrive, Defender real-time scan) locking paths under `ProjectSettings`.

**Mitigations:** pause sync on the repo folder, add Unity + project path to Defender exclusions, reboot and rebuild with
fewer parallel tools. Removing unused **Dedicated Server** / Multiplayer packages if you do not need them can reduce
churn under `ProjectSettings/Packages`.

## `[CoreAI] WebGL build: temporarily excluded … StreamingAssets`

Comes from **`CoreAIWebGlStreamingAssetsGuard`** (Editor preprocess). LLMUnity cannot run in the browser, so the guard
moves its StreamingAssets folders (`LlamaLib*`, `LLMUnity*`) out of the WebGL build after LLMUnity's own preprocess and
restores them when the build ends (or, after a crashed or cancelled build, on the next domain load or editor quit).
**Informational**, not an error.

## `[CoreAI] WebGL build: EnableStreaming is ON but WebGlNativeStreaming is OFF`

A warning from **`CoreAIProductionSettingsValidator`** (build preprocess and **`CoreAI/Validate Production Settings`**).
With the fetch bridge off, the player uses `UnityWebRequest`, which cannot deliver SSE incrementally, so chat replies
arrive in one block. Turn on **Native SSE (fetch)** (`WebGlNativeStreaming`) under **Advanced Settings → WebGL** on the
settings asset, or turn global streaming off on purpose. Transport details and the player tests that verify
streaming: [STREAMING_ARCHITECTURE — Transport details](STREAMING_ARCHITECTURE.md#2-transport-details).

## `[CoreAI] Build aborted: the WebGL template … never sets config.autoSyncPersistentDataPath = true`

Comes from **`CoreAIWebGlPersistentDataSyncBuildGuard`** (Editor preprocess), and it is a real error,
not a nag.

Since Unity 6.3 the manual `JS_FileSystem_Sync()` path is deprecated and its `FS.syncfs` completion
callback does not fire, so CoreAI stopped driving it: `config.autoSyncPersistentDataPath = true` in
`createUnityInstance()` is now the **only** thing that carries `Application.persistentDataPath` into
IndexedDB. Without it, agent memory, skills, Lua mods, Lua version history and world packages are
written into the tab's in-memory filesystem and vanish on reload — silently, because every write
"succeeds".

Unity's stock templates contain the line **commented out**. Fix it in **your** project, in one of
three ways:

1. Add `config.autoSyncPersistentDataPath = true;` next to the other `config.` assignments in your own
   template, before `createUnityInstance(canvas, config, ...)`.
2. Run the menu item **`CoreAI/Setup/Install WebGL Template`**. It copies the template shipped inside
   `com.neoxider.coreaiunity` (`WebGLTemplates~/CoreAI`, a `~` folder Unity does not import) into
   `Assets/WebGLTemplates/CoreAI` and selects it in **Project Settings → Player → Web → Resolution and
   Presentation → WebGL Template**. Unity only lists templates from `Assets/WebGLTemplates` and from
   the editor installation, so a package cannot publish a selectable template — the copy is the
   mechanism, not a workaround.
3. If this player deliberately ships **without** CoreAI's persistent storage, add the scripting define
   symbol **`COREAI_WEBGL_NO_PERSISTENCE`** to **Project Settings → Player → Web → Other Settings →
   Scripting Define Symbols**. The build then proceeds and CoreAI logs one warning per build naming
   what is given up; it is a stated decision, not a silent one.

At runtime the same misconfiguration is reported once as
`[CoreAiWebGlPersistence] This page did not enable automatic persistentDataPath synchronization…`,
and every store write then fails visibly instead of claiming a durability it does not have.

## Invalid folder `.meta` GUID

Unity requires **`guid:`** to be **exactly 32 hexadecimal characters**. A typo (33rd character) makes Unity ignore the
folder asset and log **“does not have a valid GUID”**. Fix the line or delete the `.meta` and let Unity regenerate it.
## Keyboard access to the page controls

The CoreAI WebGL template keeps game Tab navigation available while its toolbar is visible. Release
pointer lock, then press **F8** to focus the toolbar. Press **F8** again to return to the canvas. When
the toolbar is hidden and the pointer is unlocked, **Tab** follows the browser's page focus order.
