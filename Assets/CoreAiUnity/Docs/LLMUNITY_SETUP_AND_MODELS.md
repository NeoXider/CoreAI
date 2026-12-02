# LLMUnity: editor verification, models in builds, OpenAI-compatible API

**Goal:** Quickly confirm **LLMUnity + CoreAI** work; which **GGUF** files to include in builds; how to switch to
**OpenAI-compatible HTTP** (cloud, LM Studio, vLLM, etc.).

**From scratch:** [QUICK_START.md](QUICK_START.md). **Demo scene in the
Inspector:** [../../_exampleGame/Docs/UNITY_SETUP.md](../../_exampleGame/Docs/UNITY_SETUP.md).

Related docs: [DEVELOPER_GUIDE.md](DEVELOPER_GUIDE.md) (core data flow), [AI_AGENT_ROLES.md](AI_AGENT_ROLES.md) (roles
and model sizes), `CoreAILifetimeScope` (LLM backend selection).

**LLMUnity is optional.** CoreAI works with OpenAI-compatible HTTP APIs alone. To run a GGUF model on
the player's machine:

1. Install the package: **CoreAI → Setup → Modules → LLMUnity → Enable + Update to latest** (adds or updates
   `ai.undream.llm` from its Git URL; its presence sets `COREAI_HAS_LLMUNITY`). **Remove package** in the same
   menu takes it out again.
2. Enable the provider module: **CoreAI → Setup → Modules → LLM Providers → Enable Providers** (`COREAI_LLM`).
   Without it the local-model client compiles out, as do the HTTP clients.
3. Local models run on Windows, macOS, Linux, Android, iOS and visionOS. They are not available on WebGL.

**CoreAI → Setup → Modules → Report module status** shows the defines and the installed LLMUnity version.

Since 5.9, a local model is a named runtime endpoint rather than a global exclusive backend. CoreAI waits
for both the LLMUnity native `started/failed` state and its OpenAI-compatible HTTP socket before publishing
it as Ready. External HTTP endpoints prefer `GET {BaseUrl}/models`; when that optional route returns
`404`/`405`, CoreAI falls back to a minimal `POST {BaseUrl}/chat/completions` and requires a handler-level
response. Authentication, missing completion routes, server errors, and network failures still fail
readiness. LLMUnity does not implement
`/v1/models`, so after native startup CoreAI probes `POST /v1/chat/completions`; an HTTP response proves the
socket and route accept connections, except `401`/`403`, which remain failures when authentication is
configured. A request that arrives during startup awaits the shared activation rather than bypassing
readiness. This permits an LLMUnity agent and one or more HTTP agents to work concurrently.

Both normal autostart and hot endpoint activation use the same injected
`UnityWebRequestOpenAiReadinessProbe`. Its contract and status policy live in portable CoreAI; non-Unity .NET
hosts can use `HttpClientOpenAiReadinessProbe`. Only the HTTP check is shared—LLMUnity model lifecycle stays
inside CoreAiUnity.

CoreAI writes structured `[CoreAI.LLMUnity]` lifecycle logs for both runtime endpoints and the legacy
autostart path. `phase=native_startup` measures the llama.cpp/GGUF warmup itself; `phase=http_readiness`
measures the following OpenAI-compatible route probe. Completed phases include `durationMs` plus endpoint
id/display name, model filename, LLMAgent name, and port. Failures include the exception type and a
single-line message. API keys and full local model paths are never included.

For more than one local endpoint, create a distinct, named `LLMAgent`/`LLM` host for each endpoint and give
each host a unique port. Point `LlmEndpointDescriptor.UnityAgentName` at the corresponding GameObject.
Changing a running host's model or port in place is intentionally rejected: it would tear down the host used
by the currently published generation and violate zero-downtime switching. Stage the replacement on a
separate host, wait for Ready, then change the agent/profile assignment.

### Official LLMUnity documentation (Undream AI)

- Overview and API: [undream.ai/LLMUnity](https://undream.ai/LLMUnity)
- Repository (README, Quick start, **LLM model
  management**): [github.com/undreamai/LLMUnity](https://github.com/undreamai/LLMUnity)

**Quick start (short):** GameObject → **LLM** component → **Download model** or **Load model** (.gguf) → separate (or
same) object → **LLMAgent** → in the Inspector, **LLM** reference to the server → in code
`await llmAgent.Chat("...")`.
Before the first request in builds with **Download on Start**, the docs recommend `await LLM.WaitUntilModelSetup();`. In
CoreAI, **`LlmUnityAutostartEntryPoint`** waits for the native `LLM` to start and then probes its OpenAI-compatible
route before declaring it ready; runtime endpoints make an early request await the same shared activation. CoreAI itself
never calls `LLMAgent.Chat`: it talks to LLMUnity's built-in OpenAI-compatible server (`LlmUnityServerPort`, default

13333) through `OpenAiChatLlmClient` over `LlmUnityServerHttpSettings` (`POST /v1/chat/completions`).

**Model Manager (LLM Inspector):** the model list is copied into the build; the **Build** checkbox excludes a specific
model from the build; the **radio** selection writes the path into **`LLM.model`** (save it **in the scene**). If
several models have files on disk and `model` is empty, CoreAI may **auto-pick** one (see `LlmUnityModelBootstrap`:
priority to entries with **Build** checked).

**Core AI Settings (recommended):** set **GGUF Model** (and optional **Manual override**) on **`CoreAISettingsAsset`**.
At runtime, **`LlmUnityHostConfigurator`** applies that hint **before** Model Manager fallback, so the loaded server
matches the asset even when the scene **`LLM.model`** field was left empty. Enable **Auto-create LLM host** to spawn
**`CoreAI_LLMUnity_Runtime`** (`LLM` + `LLMAgent`) when no agent exists in loaded scenes; enable **Autostart local
server** to warm up llama.cpp shortly after play (first chat is faster; uses **Startup Timeout**).

**CoreAI on top of LLMUnity:** when `LLM.model` is empty, the early guard **`LlmUnityAutoDisableIfNoModel`** also tries
**`CoreAISettingsAsset.GgufModelPath`** before disabling LLMUnity; if still unresolved, it disables LLMUnity so the
console is not spammed with “No model file provided!”; DI then uses **`StubLlmClient`**.

---

## 1. What should be on the scene (local LLMUnity)

**Option A — minimal:** only **`CoreAILifetimeScope`** + **`CoreAISettingsAsset`** with **LLM Mode** = **LocalModel**,
or **LLM Backend** = **Llm Unity** / **Auto** (LLMUnity first). Turn on **Auto-create LLM host** and set **GGUF Model**;
CoreAI creates **`CoreAI_LLMUnity_Runtime`** at runtime. Optionally add **Autostart local server** to load GGUF at play
start.

**Option B — classic manual setup** (**CoreAI → Setup → Create LLMUnity Objects (LLM + LLMAgent)** creates the two
objects in the current scene):

1. GameObject with **`LLM`** (server/inference): a **Qwen3.5 2B** (or other) GGUF model selected; optionally **Num GPU
   Layers** &gt; 0 on GPU.
2. Child (or linked) object with **`LLMAgent`**: Inspector references this **`LLM`**, **Remote** off for a purely local
   setup.
3. **`CoreAILifetimeScope`** on the composition root with **Core AI Settings** → **LLM Backend** = **LLM Unity** (or
   **Auto** with LLMUnity first) — then the routed `ILlmClient` is **`OpenAiChatLlmClient`** over
   **`LlmUnityServerHttpSettings`**, talking to your `LLM`'s local server (the `LLMAgent` is resolved by **Agent Name**
   to find that `LLM`). The tool channel comes from `LlmUnityToolChannel` (see §4.1).

CoreAI still applies **GGUF Model** from **`CoreAISettingsAsset`** to the resolved **`LLM`** when **`LLM.model`** is
empty, so the Inspector asset and the scene stay aligned.

**Check:** Play Mode → console without model load errors; orchestrator/chat call `ILlmClient` (see AI-level logs).

**LLMUnity logs:** on the **LLM** component set **Log Level = All** while debugging.

**CoreAI logs (model request/response, agent role):** `CoreAILifetimeScope` registers `ILlmClient` via
**`LoggingLlmClientDecorator`**. In the console look for **`[Llm]`** inside **`[CoreAI]`**:

- **`LLM >`** — `traceId`, role, `backend`, preview of **system** / **user** (length in characters); `LLM > (stream)` on
  the streaming path;
- **`LLM <`** — same `traceId`, **`wallMs`**, tokens and **tok/s** when the response carries `usage`; when the backend
  returns no usage (common for streaming and local servers) the line shows `tokens n/a`;
- **`LLM x`** — a failed request; **`LLM ~`** — a retry, or a cancelled stream;
- the next **`ApplyAiGameCommand`** line in **`[MessagePipe]`** carries the **same `traceId`** — trace “model → in-game
  command”.

Long text is truncated — limits are in `LoggingLlmClientDecorator.cs`. Legacy **Game Log Settings** without the **Llm**
bit: opening the asset in the Inspector runs `OnValidate` migration (adds **Llm**), or enable it manually.

**Bottom line:** `JsonPayload` in the router is the visible assistant text after tool-call JSON and reasoning were
stripped, so it may differ from the raw **`LLM <`** content preview.

**Model request timeout:** **`CoreAISettingsAsset`** → **Advanced Settings → General → LLM Timeout (sec)** (default
**120**; **0** disables). `CoreAiChatService` runs it as an idle deadline and `TimeoutLlmClientDecorator` bounds calls
outside the chat service; both pass a linked `CancellationToken`, and the HTTP request to the local server is cancelled
with it. The per-call HTTP limit is **Timeout (sec)** on the HTTP tab, capped by the LLM timeout.

---

## 2. Model recommendations (Qwen 3.5 GGUF)

| Profile                     | Model (guideline)                  | Build                                     | Notes                                                                     |
|-----------------------------|------------------------------------|-------------------------------------------|---------------------------------------------------------------------------|
| **Minimum / weak hardware** | **Qwen3.5 2B** Q4_K_M (or similar) | **Include in build** as the main default  | Fast, low VRAM/RAM; enough for JSON and simple lines with strict prompts. |
| **Balanced**                | **Qwen3.5 ~4B** Q4_K_M             | Optional: second preset or DLC asset pack | Better dialogue and **Analyzer** / **AINpc** reports.                     |
| **Quality**                 | **Qwen3.5 ~9B** Q4_K_M             | Optional: “High quality” profile only     | Heavier memory; raise **GPU layers**.                                     |

**Build:** in LLMUnity each model has a **Build** flag — for production usually **one** primary (2B) plus optional
separate “HD” builds with 4B/9B without forcing every model into one distribution.

**Download:** **Download on Start** is handy in development; for release prefer **models bundled** with **Build**
(StreamingAssets/resources) so offline behavior is predictable.

---

## 3. LLMUnity Remote mode (do not confuse with OpenAI HTTP)

On **`LLM`**, **Remote** means “host a server that clients connect to” (port and key in the Inspector).

On **`LLMAgent`**, **Remote** + **host/port** — client to an **LLMUnity-compatible** server (same UndreamAI/llama
stack), **not** raw `https://api.openai.com`.

For **OpenAI-compatible** (`/v1/chat/completions`) use section 4.

---

## 4. OpenAI-compatible API (replace or complement local)

**Project-wide (one backend):** on **`CoreAISettingsAsset`** (the **Core AI Settings** field of `CoreAILifetimeScope`):

1. **LLM Backend** = **OpenAiHttp** (or **LLM Mode** = **ClientOwnedApi** / **ClientLimited** / **ServerManagedApi**).
2. **Base URL** (no trailing slash), for example:
    - `https://api.openai.com/v1`
    - `http://127.0.0.1:1234/v1` (typical LM Studio)
3. **API Key** — required for OpenAI; often empty for a local proxy. Do not commit it: a key on an asset under
   `Resources/` fails the build; inject it at runtime.
4. **Model** — server-side model name (`gpt-4o-mini`, …). Required; there is no built-in default.

Or call `CoreAISettingsAsset.ConfigureHttpApi(...)` / `CoreAiBackend.ApplyHttpApi(...)` from code
([RUNTIME_BACKEND_SWITCHING.md](RUNTIME_BACKEND_SWITCHING.md)).

**Per role:** create **Create → CoreAI → LLM → OpenAI-compatible HTTP** (`OpenAiHttpLlmSettings`), reference it from an
**`LlmRoutingManifest`** profile's `httpSettings`, map roles to that profile, and assign the manifest to
**`CoreAILifetimeScope` → Llm Routing Manifest**. Runtime endpoints (`ILlmEndpointRegistry`, Hub **AI Settings**) are
the newer alternative.

Then the routed **`ILlmClient`** is **`OpenAiChatLlmClient`**; a scene `LLMAgent` is **not** used for those roles.

**Wire-level parity:** LLMUnity and external servers go through the same **`MeaiOpenAiChatClient`** HTTP path
(role-separated `messages`, native `tools` when the channel allows, SSE streaming). An external llama.cpp / LM Studio /
Ollama shim is simply another base URL such as **`http://127.0.0.1:1234/v1`**.

**Important:** do not store keys in a public repository.

---

## 4.1. Tool-call channel of the local server (llama.cpp / LLMUnity)

**Fact about llama.cpp.** On its OpenAI-compatible `/v1/chat/completions` route llama.cpp supports
native tool calls: `tools` schemas are converted into a GBNF grammar, calls are parsed by the server and
returned in `tool_calls` (including as SSE deltas). There is a single condition — the server must run with a jinja
template
that supports tool-use. A server **without** jinja rejects any request with `tools` with the error
`tools param requires --jinja flag` (HTTP **500**, `server_error`; in other builds — 400). The capability
is determined by the **server**, not by which client connected to it.

**Fact about LLMUnity 3.0.3.** The `LLM` component starts the server via `llmService.StartServer("", port, APIKey)`
with signature `StartServer(string host, int port, string apiKey)` — the first parameter is the host; command-line
arguments cannot be passed through the component. The model is created via `LLMService.CreateLLM(...)` with a
fixed parameter set (server command: `-m … -t -1 -np N -c … -b … --context-shift -fa off`). In the
`UndreamAI.LlamaLib` binding there is `LLMService.FromCommand(string paramsString)`, which accepts a llama.cpp parameter
string, but the `LLM` component does not use it.

**Behaviour of the bundled server (checked with a live run).** The built-in **LlamaLib v2.0.5** server (bundled with
LLMUnity 3.0.3),
started with the same `LLMService_Construct` + `LLM_Start_Server` as the `LLM` component, **accepts `tools` and
returns native `tool_calls`** (`finish_reason: "tool_calls"`, SSE streaming with `tool_calls` deltas) —
its llama.cpp is built with jinja by default. `/v1/models` still answers 404. So for stock LLMUnity, native calls
**already work**; a build with a different LlamaLib version may behave differently, which is exactly why
the channel is not hard-coded.

**How CoreAI determines the channel.**

- `LlmEndpointDescriptor.ToolChannel` (`Auto` / `Native` / `Text`) — for runtime endpoints.
  An explicit value takes priority and needs no capability probe. With `Auto`, the factory
  `LlmEndpointClientFactory` for **LlmUnity and HttpOpenAi** performs a single probe after the readiness check:
  `POST /v1/chat/completions` with a declared tool and `max_tokens: 1`. Accepted — `native`;
  rejected with a jinja error — `text`; transport/other error — `text` with a warning.
  This probe checks server acceptance of the parameter, not the call quality of a specific model.
  Caller cancellation stays a cancellation and does not turn into a successful activation.
- In `Text`, the local MEAI handler keeps executing extracted calls, but outgoing HTTP requests
  do not contain `tools`, `tool_choice`, `parallel_tool_calls`, including retries and values from `ExtraBodyJson`.
  Therefore the fallback after a jinja rejection does not repeat the same unsupported request.
- `CoreAISettingsAsset.LlmUnityToolChannel` — for the legacy path (`LlmPipelineInstaller`, profiles
  `LlmClientRegistry`): the client there is built before the server starts, so there is no probe; `Auto` = `native` per
  the established
  fact about the specific bundled LlamaLib v2.0.5. This is the boundary of the synchronous DI adapter, not a rule for an
  arbitrary server. Explicit `Native`/`Text` are preserved; for a different build use an explicit setting
  or runtime registration with a probe after readiness.
- The choice **is never silent**: `[CoreAI.LLMUnity] phase=tool_channel status=native|text … reason="…"` for
  runtime endpoints and `[CoreAI.LLM] tool channel for endpoint "…" = native|text — …` for the other paths.

**If you need the native channel but the server does not provide it** (a different LlamaLib build, your own llama.cpp):
start
llama.cpp yourself — `llama-server -m model.gguf --jinja --port 8080` (add `--chat-template …` with
tool-use if needed) — and connect it as a regular HTTP endpoint `http://127.0.0.1:8080/v1` (section 4), or set
`ToolChannel` explicitly.

---

## 5. Default system prompts

Chain: manifest (if set) → `Resources/AgentPrompts/System` → **built-in** strings in
`BuiltInDefaultAgentSystemPromptProvider` / `BuiltInAgentSystemPromptTexts` (already registered in
`RegisterAgentPrompts`).

Roles: **Agent, Analyzer, AINpc, PlainChat, SmartChat** (`BuiltInAgentRoleIds.AllBuiltInRoles`) — see
`AgentRolesAndPromptsTests`. The example **Creator** also has a built-in prompt (`ExampleAgentRolePrompts`), answered once
a game registers the role (`ExampleAgentRoles.Apply(policy)`). Any other role brings its own prompt; a request for a
role nothing defines is refused ("Unknown agent role 'X': nothing registers it. ...").

---

## 6. Pre-release checklist

- [ ] One primary model profile chosen (**2B** in build recommended).
- [ ] For API: OpenAI asset, key not in git, HTTPS for production.
- [ ] EditMode agent tests run; Play Mode smoke for chat and orchestrator.
- [ ] **Num GPU layers** and **context size** aligned with minimum target hardware.

---

## 7. Play Mode tests (runtime in the editor)

**How to test end-to-end behavior:** (1) **Play:** Play Mode, console filter `[Llm]` — what went to the model and what
came back; `[MessagePipe]` — what was published to the game. (2) **No GPU/model:** EditMode orchestrator/parser tests
(`AgentMemoryConcurrencyEditModeTests`, `AgentRolesAndPromptsTests`, …) with **Stub**. (3) **Real model in Play Mode:**
shared helper **`PlayModeProductionLikeLlmFactory.TryCreate`** — the backend is an explicit test preference if the test
passes one, otherwise the **`CoreAISettingsAsset`** backend type (`Auto` follows the asset's `AutoPriority`: HTTP first
or LLMUnity first). **HTTP** uses **`OpenAiChatLlmClient`** against the endpoint resolved from env (see below);
**LLMUnity** uses the runtime **LLM + LLMAgent** (GGUF from Model Manager: the asset's **GGUF Model** first, then a file
with **qwen** + **4b** in the name, then **qwen** + **2b**, then any model `LlmUnityModelBootstrap` can resolve). Auto
with no live backend makes `TryCreate` return `false` (the test is ignored) unless the test passes
`allowOfflineFallback: true`. **`COREAI_PLAYMODE_LLM_BACKEND`** = `auto` | `http` | `llmunity` | `offline` is read only
when **no** settings asset is loaded, so with the project asset present it does not change the backend. (4) **Prompt
regression:** after changing system/user templates, run the matching EditMode tests.

PlayMode assemblies are **`CoreAI.Tests.PlayMode.FastNoLlm`** (stubs, no model) and
**`CoreAI.Tests.PlayMode.LlmVerification`** (live model; helpers in **`CoreAI.Tests.PlayMode.LlmInfra`**):

| Test                                                                     | Meaning                                                                                                                                                        |
|--------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `AiOrchestratorBuiltInRolesStubPlayModeTests` (FastNoLlm)                | **`Orchestrator_EachBuiltInRole_PublishesEnvelope_WithStub`** — **StubLlmClient**.                                                                             |
| `AiOrchestratorBuiltInRolesProductionLlmPlayModeTests` (LlmVerification) | **`Orchestrator_EachBuiltInRole_PublishesEnvelope_WithProductionLikeLlm_Auto`** — same scenario via **`PlayModeProductionLikeLlmFactory`** (HTTP or LLMUnity). |
| `AgentMemoryWithRealModelPlayModeTests` (LlmVerification)                | **`Creator_WritesMemory_ThenRecalls_ViaAuto`** — memory of the example Creator role via the factory (**Auto**).                                                |
| `UniversalAgentLiveChecklistPlayModeTests` (LlmVerification, [Explicit]) | The Agent's live checklist: plain question, small Lua build, skill read, delegated task, background job; one Markdown row per case.                            |

**LM Studio / OpenAI-compatible (PowerShell, before Play Mode tests):**

```powershell
$env:COREAI_TEST_BASE_URL = "http://<LM_STUDIO_HOST>:1234/v1"
$env:COREAI_TEST_MODEL = "<id from GET http://<LM_STUDIO_HOST>:1234/v1/models>"
# if needed:
# $env:COREAI_TEST_API_KEY = "..."
```

`PlayModeOpenAiTestConfig` resolves each field from environment variables (the canonical `COREAI_TEST_*` names; the
older `COREAI_OPENAI_TEST_*` names are still read), then the project's `CoreAISettingsAsset`, then the gitignored
`coreai-live-tests.local.json`. The legacy opt-in `COREAI_OPENAI_TEST_USE_PROJECT_DEFAULTS=1` falls back to the
hard-coded `FallbackLmStudioBaseUrl` / `FallbackLmStudioModelId` constants (do not enable it in CI). Full
guide: [RUNNING_LIVE_TESTS.md](RUNNING_LIVE_TESTS.md).

Choose the backend for tests by calling `TryCreate(null, …)` (no explicit preference) and setting **LLM Backend** on the
`CoreAISettingsAsset` (`OpenAiHttp` / `LlmUnity` / `Auto` / `Offline`). The environment variable below is a fallback
that applies only when no settings asset is loaded; `TestAgentSetup` never reads it and switches on the asset's backend
type alone:

```powershell
$env:COREAI_PLAYMODE_LLM_BACKEND = "http"    # or llmunity, auto - only without a CoreAISettingsAsset
```

Then **Window → General → Test Runner → PlayMode** → run **CoreAI.Tests.PlayMode.LlmVerification**.

**Important:** base URL must end with **`/v1`** (LM Studio OpenAI-compatible API).

---

## 8. Agent and Lua (runtime execution)

- The Agent runs Lua through the **`execute_lua`** tool (and persistent mods through **`manage_mods`**) of
  `com.neoxider.coreaimods`; the tool result, including any Lua error, goes back to the model in the same turn.
- The orchestrator publishes **`ApplyAiGameCommand`** with **`CommandTypeId`** = `AiEnvelope` and **`JsonPayload`** =
  the visible LLM response plus **`SourceRoleId`**, **`SourceTaskHint`**, **`LuaRepairGeneration`**, **`TraceId`**
  (correlation id for logs). **`AiGameCommandRouter`** only runs world commands and raises `CommandReceived`; it does
  not execute Lua from the envelope.
- Opt-in envelope path: **`LuaCsAiEnvelopeProcessor`** takes Lua from the envelope (fenced `lua` block or JSON
  **ExecuteLua**), runs it in **`LuaCsSecureEnvironment`**, publishes **`LuaExecutionSucceeded`** /
  **`LuaExecutionFailed`** and, for **Agent**, re-runs the orchestrator with **`lua_error`** / **`fix_this_lua`**
  in the user payload (bounded by `MaxLuaRepairRetries`, default **3**). It is not registered by default — construct it
  and call `Process` from your own `ApplyAiGameCommand` subscriber.
- Limits: `LuaCsExecutionGuard` applies wall-clock, step and allocation limits so infinite Lua loops cannot hang
  forever; the per-resume coroutine budget is the game's to set (`LuaCsCoroutineBudgetSettings` on
  `CoreAiModsLifetimeScope`).
- **EditMode:** `AiLuaPayloadParserEditModeTests`; **PlayMode (live provider):** `AgentLuaModsLivePlayModeTests`.
- Sample game: **`CoreAiLuaHotkey`** on the object with **`ExampleRogueliteEntry`** — **F9** queues a Agent task.
