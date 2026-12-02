# CoreAI Developer Guide

**What this is.** A practical map of the codebase for people who wire CoreAI into their own game or
change this repository: which assembly owns what, how a request flows from UI to model to tool to
world, where the extension points are, and the recipes for the tasks that come up most.

**What this is not.** Not a first-run guide — that is [QUICK_START](QUICK_START.md) and
[the Unity package README](../README.md). Not the normative spec — that is [DGF_SPEC](DGF_SPEC.md).
Not the architectural rationale — that is [ARCHITECTURE](ARCHITECTURE.md).

**Find your task:**

| I want to…                                                       | Go to                                                                                                                  |
|------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------|
| Know what to read, in order                                      | [§1 Where to start](#1-where-to-start-reading-order)                                                                   |
| Know which assembly my code belongs in                           | [§2 Assemblies and responsibility boundaries](#2-assemblies-and-responsibility-boundaries)                             |
| Understand what works with no configuration, and what I can tune | [§2.1 Default behavior](#21-default-behavior-out-of-the-box-and-tuning-points)                                         |
| Route logs into Serilog or my own sink                           | [§2.2 Logging](#22-logging-igamelogger-tagsfeatures-and-external-libraries-serilog-etc)                                |
| Trace a request end to end                                       | [§3 Data flow](#3-data-flow-how-everything-connects)                                                                   |
| Understand the queue, long context, or tool observability        | [§3.1](#31-queue-semantics) · [§3.2](#32-long-context-management) · [§3.3](#33-tool-call-observability)                |
| See exactly what the model receives                              | [§3.5 Prompt Layers](#35-prompt-layers-what-the-model-actually-sees)                                                   |
| Pick or switch an LLM backend at runtime                         | [§4 Execution modes and routing](#4-llm-execution-modes-and-routing)                                                   |
| Add a role or edit prompts                                       | [§5 Prompts and roles](#5-prompts-and-roles)                                                                           |
| React to CoreAI events from my own systems                       | [§5.1 MessagePipe extension points](#51-messagepipe-extension-points-beginner--pro)                                    |
| Expose a new API to AI-written Lua                               | [§6 Lua for the Agent](#6-lua-for-the-agent)                                                     |
| Write tests that will not be deleted as brittle                  | [§7 Tests](#7-tests) and [ARCHITECTURE §Test Integrity Rule](ARCHITECTURE.md#test-integrity-rule)                      |
| Stop an agent, clear context, hook tool execution                | [§9.1 Agent control](#91-agent-control-control-api)                                                                    |
| Simplify a pipeline that got heavy                               | [§9.2 Where CoreAI is often "heavy"](#92-where-coreai-is-often-heavy-and-how-to-simplify-the-pipeline-recommendations) |
| Open a PR here                                                   | [§10 PR checklist](#10-pr-checklist)                                                                                   |

## 0. Runtime LLM routing in one screen

CoreAI 7.0 uses endpoint/profile/role separation for runtime LLM routing. Prefer
`ILlmEndpointRegistry` plus `AgentBuilder.WithLlmProfile(...)` over mutating one global backend. Legacy
`CoreAiBackend.Apply*` remains available as the `legacy/default` compatibility path.

Runtime routing is deliberately not a singleton-provider design. A project may persist zero, one, or many
endpoint descriptors and independently assign profiles to built-in or custom agent roles. **Automatic**
routing means “no per-request override”: request profile, agent default, role assignment, route default, and
legacy fallback keep their normal precedence. `Active` endpoints accept new work; `KeepWarm` endpoints may
stay initialized without being routable.

The Unity registry persists endpoint descriptors, profiles, and role assignments under persistent data, but
never session API keys. Passing `null` as the update key preserves the in-memory credential; passing `""`
clears it. A `SecretReference` is resolved by `ILlmEndpointSecretProvider` during activation (the default
uses the reference as an environment-variable name). External HTTP activation prefers a successful
`GET {BaseUrl}/models`; `404`/`405` falls back to a minimal `POST {BaseUrl}/chat/completions` probe, while
authentication, missing-route, server, and network failures remain failures. LLMUnity has no `/v1/models`: activation
waits for native startup, then verifies that
`POST /v1/chat/completions` accepts a connection (`401`/`403` remain authentication failures). Use separate
named `LLMAgent` objects and unique ports for parallel local endpoints; same-host model/port mutation is
rejected so an active generation is never torn down beneath in-flight requests.

The HTTP readiness boundary is portable. `CoreAI.Core` defines `ILlmEndpointReadinessProbe`, its request,
result, and status policy, and (with `COREAI_LLM`) provides `HttpClientOpenAiReadinessProbe` for ordinary .NET
hosts. With `COREAI_LLM`, CoreAiUnity registers `UnityWebRequestOpenAiReadinessProbe` for players and WebGL and
injects it into both runtime endpoint activation and normal LLMUnity autostart. Native `LLMAgent` lookup,
`LLM.WaitUntilReady()`,
ownership leases, and llama.cpp unload remain Unity-only.

---

## 1. Where to start (reading order)

**From zero in ~10 minutes:** [QUICK_START.md](QUICK_START.md) → RogueliteArena scene, LLM, F9. **Index of all
Docs:** [DOCS_INDEX.md](DOCS_INDEX.md).

| Step | Document / location                                                                                                | Why                                                              |
|------|--------------------------------------------------------------------------------------------------------------------|------------------------------------------------------------------|
| 0    | [QUICK_START.md](QUICK_START.md), [../../_exampleGame/Docs/UNITY_SETUP.md](../../_exampleGame/Docs/UNITY_SETUP.md) | Quick start and step-by-step Example Game setup in Unity         |
| 1    | [DGF_SPEC.md](DGF_SPEC.md) §1–5, §8–9 (**§9.4** — main Unity flow after LLM)                                       | Core goals, LLM/stub, Lua, threading                             |
| 2    | [AI_AGENT_ROLES.md](AI_AGENT_ROLES.md)                                                                             | Agent roles, placement, model selection                          |
| 3    | [LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md)                                                       | LLMUnity, LM Studio / OpenAI HTTP, Play Mode tests, Lua pipeline |
| 4    | [../README.md](../README.md) (host **`CoreAiUnity`**)                                                              | Builds, folders, DI, prompts, MessagePipe                        |
| 5    | [GameTemplateGuides/INDEX.md](GameTemplateGuides/INDEX.md)                                                         | Short recipes for your title                                     |
| 6    | [../../_exampleGame/README.md](../../_exampleGame/README.md)                                                       | Example game and entry points                                    |

---

## 2. Assemblies and responsibility boundaries

**Principle:** **`CoreAI.Core`** is portable **C#** with no engine-specific implementation; **`CoreAI.Source`** is the
**Unity** layer (DI, scene, LLM adapters). Normatively fixed in **[DGF_SPEC §3.0](DGF_SPEC.md)**.

| Assembly                                  | Folder                                                       | Constraint                                                                                                                                                                                                                                                                                                                                                                                                                                              |
|-------------------------------------------|--------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **CoreAI.Core**                           | `Assets/CoreAI/Runtime/Core/`                                | **No Unity** (`noEngineReferences`). AI contracts, orchestrator, queue, session snapshot, LLM policy, memory, tools, and portable extension points. Lua VM/sandbox implementations live in **CoreAI.Mods**, not Core.                                                                                                                                                                                                                                   |
| **CoreAI.Source**                         | `Assets/CoreAiUnity/Runtime/Source/`                         | Unity: VContainer, MessagePipe, LLM routing (**`RoutingLlmClient`**, **`LlmRoutingManifest`**), LLMUnity/OpenAI HTTP, logging, command router, world commands. Unity-side adapters: **`MessagePipeToolCallEventPublisher`**, **`CoreAiToolExecutionNotifier`**. Package **`com.neoxider.coreaiunity`**. The Lua sandbox and its bindings (`report` / `add` from **`LuaCsLoggingRuntimeBindings`**) live in **CoreAI.Mods** (`com.neoxider.coreaimods`). |
| **CoreAI.Benchmarking**                   | `Assets/CoreAI/Runtime/Core/Features/Benchmarking/`          | Engine-free benchmark report/scoring helpers (`noEngineReferences`, no references).                                                                                                                                                                                                                                                                                                                                                                     |
| **CoreAI.Editor**                         | `Assets/CoreAiUnity/Editor/`                                 | Editor only: `CoreAI/...` menus, inspectors, setup wizards, module manager, WebGL build guards.                                                                                                                                                                                                                                                                                                                                                         |
| **CoreAI.Mods**                           | `Assets/CoreAIMods/Runtime/`                                 | Package **`com.neoxider.coreaimods`**: Lua-CSharp sandbox, `execute_lua` / `manage_mods`, mod runtime, `CoreAiModsLifetimeScope`. Engine-free satellites **`CoreAI.RbxApi.Datatypes`**, **`CoreAI.RbxApi.Instances`**, **`CoreAI.LuauDownlevel`**; Unity-side **`CoreAI.RbxApi.Binding`**, **`CoreAI.RbxApi.Unity`**; **`CoreAI.Mods.Hub`** compiles only when the Hub package is installed (automatic `COREAI_HAS_HUB`).                               |
| **CoreAI.Hub.UI**                         | `Assets/CoreAIHub/Runtime/`                                  | Package **`com.neoxider.coreaihub`**: runtime UI Toolkit Hub window with registered pages (editor part: **`CoreAI.Hub.UI.Editor`**).                                                                                                                                                                                                                                                                                                                    |
| **CoreAI.Mcp**                            | `Assets/CoreAIMcp/Runtime/`                                  | Package **`com.neoxider.coreaimcp`**: in-game MCP server (references Core, Source, Mods).                                                                                                                                                                                                                                                                                                                                                               |
| **CoreAI.Net.Mirror**                     | `Assets/CoreAIMirror/Runtime/`                               | Package **`com.neoxider.coreaimirror`**: Mirror transport behind `INetworkBridge`; compiles only with `MIRROR`.                                                                                                                                                                                                                                                                                                                                         |
| **CoreAI.Core.Tests**                     | `Assets/CoreAI/Tests/EditMode/`                              | Edit Mode tests of the portable core that reference only `CoreAI.Core`.                                                                                                                                                                                                                                                                                                                                                                                 |
| **CoreAI.Tests**                          | `Assets/CoreAiUnity/Tests/` (Edit Mode tests in `EditMode/`) | Edit Mode NUnit for the Unity host (includes `UnityMainThreadLlmAsyncMarshalerEditModeTests`, the Edit Mode deadlock regression).                                                                                                                                                                                                                                                                                                                       |
| **CoreAI.Tests.PlayMode.FastNoLlm**       | `Assets/CoreAiUnity/Tests/PlayMode/FastNoLlm/`               | Fast Play Mode: stubs, orchestrator smoke, UITK/chat panel, Lua (**no loaded model / no HTTP LLM dependency** where avoidable).                                                                                                                                                                                                                                                                                                                         |
| **CoreAI.Tests.PlayMode.LlmVerification** | `Assets/CoreAiUnity/Tests/PlayMode/LlmVerification/`         | Live-model probes (**Ignore** without backend/env).                                                                                                                                                                                                                                                                                                                                                                                                     |
| **CoreAI.Tests.PlayMode.Scenarios**       | `Assets/CoreAiUnity/Tests/PlayMode/Scenarios/`               | Long multi-step game scenarios (crafting workflows, merchants). Supports DLLs **`CoreAI.Tests.PlayMode.Shared`** + **`CoreAI.Tests.PlayMode.LlmInfra`**.                                                                                                                                                                                                                                                                                                |
| **CoreAI.Demos**                          | `Assets/CoreAI.Demos/`                                       | First-party demo scenes and scripts (Core, Source, Mods, Hub).                                                                                                                                                                                                                                                                                                                                                                                          |
| **CoreAI.ExampleGame**                    | `Assets/_exampleGame/RogueliteArena/`                        | Demo arena; depends on Core, Source and Mods.                                                                                                                                                                                                                                                                                                                                                                                                           |

**Verification:** compile with `dotnet build` on generated `*.csproj` (Unity/Rider) or build from the IDE; **NUnit Edit
Mode / Play Mode** — in **Unity Test Runner** (`Window → General → Test Runner`). The source of truth for scenarios
involving `UnityEngine` and test assets is Test Runner, not bare `dotnet test` without Unity.

**Rule:** title gameplay logic should not “leak” into Core unless necessary. New **game** APIs for Lua go through
**`CoreAI.Ai.LuaCs.ILuaCsGameRuntimeBindings`** (functions registered on **`LuaCsApiRegistry`**) in the game assembly,
not by editing the sandbox outside the whitelist — see [§6](#6-lua-for-the-agent).
Guide: [LUA_BEST_PRACTICES.md](../../CoreAI/Docs/LUA_BEST_PRACTICES.md).

---

## 2.1 Default behavior (out of the box) and tuning points

The template is meant to **work sensibly by default**, while still allowing targeted tuning without rewriting the core.

### What works out of the box

- **DI + MessagePipe + log:** `CoreAILifetimeScope` registers `IGameLogger`, `ApplyAiGameCommand` broker,
  `IAiGameCommandSink`.
- **Orchestration:** default `IAiOrchestrationService` is `QueuedAiOrchestrator` around `AiOrchestrator`.
- **Command routing:** `AiGameCommandRouter` marshals each `ApplyAiGameCommand` to the main thread, runs
  `ICoreAiWorldCommandExecutor.TryExecute` and raises `CommandReceived`. It does **not** execute Lua from the
  `AiEnvelope`.
- **Lua (with `com.neoxider.coreaimods`):** the model runs Lua through the `execute_lua` / `manage_mods` tools.
  `LuaCsAiEnvelopeProcessor` (Lua from the envelope plus Agent repair) is not registered by default —
  see [§6](#6-lua-for-the-agent).
- **Lua limits:** `LuaCsExecutionGuard` caps wall-clock, steps and total allocation per guarded call; the per-resume
  coroutine budget it arms is the game's (`LuaCsCoroutineBudgetSettings` on `CoreAiModsLifetimeScope`) —
  see [LUA_SANDBOX_SECURITY](../../CoreAI/Docs/LUA_SANDBOX_SECURITY.md).
- **Prompts:** system/user chain from manifest → Resources → built-in fallback.
- **Agent versions (Lua + data overlays):** in the Unity layer they are persisted to disk by default (File* store).
- **World Commands:** Lua API `coreai_world_*` publishes world commands to the bus; execution runs on the main thread
  (see [WORLD_COMMANDS.md](WORLD_COMMANDS.md)).
- **WebGL / IL2CPP:** `CoreServicesInstaller` registers **`IAiGameCommandSink`** with an explicit factory
  (`MessagePipeAiCommandSink`), not `Register<MessagePipeAiCommandSink>().As<…>()`, so VContainer does not depend on
  constructor metadata analysis (avoids `Type does not found injectable constructor` in player builds). The Unity
  package includes **`link.xml`**, which preserves the whole `CoreAI.Source` assembly (`MessagePipeAiCommandSink`
  included) and `VContainer`. EditMode coverage: **`CoreServicesInstallerEditModeTests`**.

### What you configure on `CoreAILifetimeScope`

- **LLM backend:** `Core AI Settings` (`CoreAISettingsAsset`: backend, HTTP connection, timeouts; when empty,
  `Resources/CoreAISettings` is used and the scope fails fast if neither exists) and `Llm Routing Manifest` (per-role
  routing; a profile's `httpSettings` can reference an `OpenAiHttpLlmSettings` asset).
- **Prompts:** `Agent Prompts Manifest` (system/user overrides and custom roles).
- **Logs:** `Game Log Settings` (`GameLogSettingsAsset`, feature and level filter).
- **World Commands:** Inspector button **Add Lua / World Commands Module**, then assign the prefab registry (spawn
  prefab whitelist) on the child `CoreAiLuaWorldModule` — see [WORLD_COMMANDS.md](WORLD_COMMANDS.md).
- **Skills:** `Role Skills` binds `SkillSetAsset`s to a role id for on-demand `read_skill`.
- **Network / AI authority:** `Ai Network Execution Policy` and an optional `CoreAiNetworkPeerBehaviour` (empty =
  standalone host).
- **Memory isolation:** `Agent Memory Persistence Mode` (`Persistent` / `SessionOnly`), an optional
  `AgentMemoryScopeProviderBehaviour`, and per-key chat/transcript caps —
  see [ARCHITECTURE §Runtime Context And Memory Scope](ARCHITECTURE.md#runtime-context-and-memory-scope).

Recommendation for a title: keep settings in one or two ScriptableObject assets and version them in git (no secrets).

### 2.2 Logging: `IGameLogger`, tags/features, and external libraries (Serilog, etc.)

- **In the CoreAI core** use **`IGameLogger`** and **`GameLogFeature`** — built-in subsystem “tags” and level filtering
  via **`GameLogSettingsAsset`** (structured categories without a separate NuGet). Unity console output goes through
  **`FilteringGameLogger` → `UnityGameLogSink`**; avoid scattering **`Debug.Log`** across business code.
- **Serilog / NLog / Microsoft.Extensions.Logging** in Unity are wired separately if you need files, Seq, Elasticsearch,
  etc. They are **not** required for **core** code: implement your own **`IGameLogger`** or replace the sink
  (**`IGameLogSink`**) to mirror into Serilog without mixing two logging styles in one layer.
- **Changing the filter while the game runs:** **`GameLogFilter`** (static, thread-safe, works in a player).
  `GameLogFilter.MinimumLevel = GameLogLevel.Debug`,
  `GameLogFilter.EnabledFeatures = GameLogFeature.Llm | GameLogFeature.Metrics`,
  `GameLogFilter.SetFeatureEnabled(GameLogFeature.Llm, false)`, `GameLogFilter.Snapshot()`,
  `GameLogFilter.ResetToAuthored()`.
  Prefixes can also be changed independently: set `GameLogFilter.IncludeCoreAiPrefix` and
  `GameLogFilter.IncludeFeaturePrefix`, or use the two omission checkboxes on `GameLogSettingsAsset` when
  an application logging facade already identifies the message. Both default to `true` for compatibility.
  **`CoreAILifetimeScope`** copies **`GameLogSettingsAsset`** into that filter while building the container and
  registers the
  copy as **`IGameLogSettings`**, so the scoped logger **and** **`GameLoggerUnscopedFallback`** obey the same live rules
  and the **`.asset`** is never mutated at runtime. Without an assigned asset the scope warns **once** and falls back to
  every category
  at level **Info** (**`GameLogDefaults`**).
- **Filtering in the Unity console:** by message prefix (category from **`GameLogFeature`**), by **`TraceId`** in the
  orchestrator/command chain (see host README), plus minimum level in the log asset.
- **Editor** (menus, setup without DI): **`CoreAIEditorLog`** — single entry point for editor messages.

---

## 3. Data flow (how everything connects)

Simplified runtime diagram:

```mermaid
flowchart LR
  Game["Game: IAiOrchestrationService.RunTaskAsync"]
  Orch["AiOrchestrator"]
  LLM["ILlmClient"]
  Tools["ToolExecutionPolicy<br/>(execute_lua, world_command, memory, ...)"]
  Sink["IAiGameCommandSink → MessagePipe"]
  Router["AiGameCommandRouter"]
  World["ICoreAiWorldCommandExecutor"]
  Subs["CommandReceived / your subscribers"]
  Game --> Orch
  Orch --> LLM
  LLM --> Tools
  Orch --> Sink
  Sink --> Router
  Router --> World
  Router --> Subs
```

1. The **game** calls **`IAiOrchestrationService.RunTaskAsync(AiTaskRequest)`** (role, hint, **`Priority`**,
   **`CancellationScope`**, optional Lua repair fields, **`TraceId`**).
2. The default implementation is **`QueuedAiOrchestrator`** (concurrency limit, priority, canceling the previous task
   with the same **`CancellationScope` within the current `AgentMemoryScope`**) around **`AiOrchestrator`**.
   **`AiOrchestrator`** assigns **`TraceId`**, assembles prompts, asks **`IConversationContextManager`** to prepare long
   chat history, then obtains a completion — **streaming by default** (drives **`ILlmClient.CompleteStreamingAsync`**
   and collapses the stream to a result when **`ICoreAISettings.EnableStreaming`** is on, the same execute-as-you-stream
   tool path as chat), falling back to **`ILlmClient.CompleteAsync`** only when streaming is off; with
   **`IRoleStructuredResponsePolicy`** for a role, **one** retry is allowed with a **`structured_retry:`** hint in
   user/hint. Then **`ApplyAiGameCommand`** is published (**`AiEnvelope`**, **`TraceId`**, …). Metrics —
   **`IAiOrchestrationMetrics`**: **`LoggingAiOrchestrationMetrics`** (log under **`GameLogFeature.Metrics`**) when
   **`CoreAISettingsAsset.LogOrchestrationMetrics`** is on, otherwise in-memory **`InMemoryAiOrchestrationMetrics`**
   (read by the Hub statistics page).
3. In DI (composed by **`LlmPipelineInstaller`** as `Timeout( Logging( RetryingStreaming( routed ) ) )` with
   `COREAI_LLM`, or `Logging( routed )` without it), **`ILlmClient`** is **`TimeoutLlmClientDecorator`** →
   **`LoggingLlmClientDecorator`** → **`RetryingStreamingLlmClientDecorator`** around **`RoutingLlmClient`**: inside —
   **`OpenAiChatLlmClient`** (HTTP APIs, and LLMUnity through its local OpenAI-compatible server),
   **`ServerManagedLlmClient`** (backend proxy), **`OfflineLlmClient`** / **`StubLlmClient`** per
   **`LlmRoutingManifest`** and role, or the legacy primary client (the optional secondary backend adds
   **`FallbackLlmClientDecorator`** around the primary). Log **`GameLogFeature.Llm`**: `LLM >` request sent, `LLM <`
   response, `LLM x` failure (including transport timeouts), `LLM ~` retry or cancelled stream, with a `(stream)` marker
   on the streaming path; `backend=` names the client type the logging decorator wraps (plus `->profileId` when a
   routing profile applied). For “is this stub?” — read **`CoreAiBackend.Status`** or subscribe to
   **`LlmBackendSelected`** (`ClientType`, `ExecutionMode`). Tools the model calls (`execute_lua`, `world_command`,
   `memory`, …) run inside this step through **`ToolExecutionPolicy`**.
4. Subscriber **`AiGameCommandRouter`** receives **`ApplyAiGameCommand`** from MessagePipe and **marshals handling to
   the Unity main thread** (`UniTask.SwitchToMainThread`), then calls **`ICoreAiWorldCommandExecutor.TryExecute`** and
   raises the static **`CommandReceived`** event; **`[MessagePipe]`** logs include the same task **`traceId`**. The
   router does not execute Lua from the envelope.
5. Lua from the envelope with automatic **Agent** repair is opt-in: **`LuaCsAiEnvelopeProcessor`**
   (`com.neoxider.coreaimods`) publishes **`LuaExecutionSucceeded`** / **`LuaExecutionFailed`** (**`TraceId`**
   preserved) and, on error, re-runs the Agent with repair context and the same **`TraceId`** (bounded by
   **`CoreAISettings.MaxLuaRepairRetries`**, default **3**). It is not registered by default — construct it and call
   `Process` from your own `ApplyAiGameCommand` subscriber if you need that path.

**Important:** gameplay systems may subscribe to **`ApplyAiGameCommand`** and react to command types; do not parse raw
LLM text outside the shared pipeline if you want consistency. For logs and timeout details, see
**[LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md)** §1 (CoreAI block) and timeout.

**Unity main thread (short):** after **`QueuedAiOrchestrator`**, async continuations often run **not** on the main
thread; **`Publish`** from the orchestrator may arrive from the thread pool. Any code using **`UnityEngine`**,
**`FindObjectsByType`**, scene, or UI — only on the main thread **or** after explicit marshaling. The template marshals
in **`AiGameCommandRouter`**; your own MessagePipe subscribers should follow the same rule. Normative text and
checklist: **[DGF_SPEC.md](DGF_SPEC.md) §9.4**.

---

### 3.1 Queue semantics

`QueuedAiOrchestrator` is the default `IAiOrchestrationService` wrapper. It provides:

- **Concurrency cap (optional):** `AiOrchestrationQueueOptions.MaxConcurrent` limits total in-flight work across
  non-streaming and streaming tasks; 0, the default, is no cap, and a change applies whenever a queued task could start.
  The Unity pipeline sets it from `CoreAISettingsAsset.MaxConcurrentOrchestrations` (0 by default; set 1 for an endpoint
  that answers one request at a time).
- **Priority:** higher `AiTaskRequest.Priority` runs first. Equal priority is FIFO.
- **Shared sync/stream priority:** `RunTaskAsync` and `RunStreamingAsync` use one effective priority order; a
  high-priority stream is not blocked behind a lower-priority non-stream task.
- **Latest-wins scopes:** when a new task has the same non-empty `CancellationScope` and the same current
  `AgentMemoryScope`, older active and pending work for that identity partition is cancelled immediately. Two students
  using the same role do not cross-cancel.
- **Enqueue-time identity snapshot:** each admitted sync or streaming work item captures its immutable
  `AgentMemoryScope` before entering the queue. Execution, cancellation teardown, and `RecordUnstartedTurn` use that
  captured scope even if a mutable host provider has already switched to another student. Do not use a global mutable
  student id as an implicit substitute for setting the provider before each enqueue.
- **Explicit stop:** `CancelTasks(scope)` and `CoreAi.StopAgent(scope)` cancel that logical scope only in each matching
  role's current tenant/user/session/topic partition; the scope does not have to equal the role id. When the caller
  already knows the concrete role, `IScopedAiTaskCancellation.CancelTasks(scope, roleId)` is the explicit single-role
  capability.
- **External cancellation:** a caller `CancellationToken` cancels pending work before it starts, so callers do not wait
  for a free LLM slot just to observe cancellation.

Beginner rule: set `CancellationScope = roleId` for UI/chat-style “only latest request matters” flows.
Advanced rule: use stable domain scopes (`arena_wave_plan`, `npc:merchant:dialogue`) and priority bands
for predictable gameplay scheduling.

### 3.2 Long Context Management

Chat history is not sent blindly forever. When `AgentMemoryPolicy.RoleMemoryConfig.WithChatHistory` is enabled,
`AiOrchestrator` loads recent stored chat and passes it to `IConversationContextManager`.

The default `CheckpointConversationContextManager` keeps the history append-only: `LlmCompletionRequest.ChatHistory`
carries the frozen `## Conversation Summary` of the last compaction (a user message, never in the cacheable first system
prompt) and every message stored since it. When the next request reaches the compaction threshold (a share of the
role's context window) one summarizing request writes the next summary; it is stored with an anchor as a checkpoint in
`IConversationSummaryStore`: **`RegisterCorePortable`** wires **`InMemoryConversationSummaryStore`** by default; Unity’s
**`CoreAILifetimeScope`** replaces it with a scoped **`FileConversationSummaryStore`** on every player in `Persistent`
mode, and with a scoped in-memory store in `SessionOnly` mode. A compaction costs one request, mostly served from the
provider's cache; `/compact` and `IAiOrchestrationService.CompactConversationAsync` run one on demand. See
`MemorySystem.md`.

Production projects can replace `IConversationContextManager` with an implementation that calls a backend summarizer,
stores summaries per user/session/topic, or applies stricter privacy rules. Keep the output short and factual because it
becomes part of every later request.

### 3.3 Tool Call Observability

Tool calls are awaited by `ToolExecutionPolicy.ExecuteSingleAsync` (portable, `CoreAI.Core`), including async
`AIFunction` implementations. The policy publishes tool lifecycle events through the **`IToolCallEventPublisher`**
abstraction:

| Event                  | When                                                |
|------------------------|-----------------------------------------------------|
| `LlmToolCallStarted`   | Immediately before `AIFunction.InvokeAsync`         |
| `LlmToolCallCompleted` | After successful invocation                         |
| `LlmToolCallFailed`    | After failed invocation, exception, or missing tool |

In Unity, `MessagePipeToolCallEventPublisher` bridges these calls to `GlobalMessagePipe`. Non-Unity hosts can supply
their own implementation or use `NullToolCallEventPublisher`.

Additionally, `IToolExecutionNotifier.NotifyToolExecuted` fires after each successful tool execution — in Unity this
delegates to `CoreAi.NotifyToolExecuted` via `CoreAiToolExecutionNotifier`.

Both streaming and non-streaming paths in `MeaiLlmClient` create `ToolExecutionPolicy` with the same adapters, ensuring
**identical event sequences** regardless of execution path. Within one LLM turn, tool calls run in **bounded parallel**
on both paths, capped by `ICoreAISettings.MaxParallelToolCalls` (default 4; `1` = strictly sequential). Mutating tools
(the built-ins `memory`, `manage_mods`, `manage_skills`, `world_command`, `component_command`, `execute_lua`,
`call_skill_tool`, and any tool that sets `ILlmTool.IsMutating`) are serialized relative to each other; streamed
mutations wait until turn completion so replay can be rejected before side effects; result order is preserved.

Each event exposes `Info: LlmToolCallInfo` with `TraceId`, `RoleId`, provider `CallId`, `ToolName`, and sanitized
`ArgumentsJson`. Use `Info.CallId` when correlating start/completed/failed logs, especially when providers issue several
tool calls in one response.

**Tool loop compaction.** A tool loop only appends. When a roundtrip would reach the compaction threshold, the shared
**`ToolLoopCompaction`** makes one summarizing call through the loop's own client and replaces the older exchanges with
a `## Tool loop summary` message; the turn's own user message (a sub-agent's task) and the newest exchange stay
verbatim. When no summary can be written it drops whole Assistant+Tool exchanges in one step, with a warning, so a
surviving `tool`-role message is never orphaned from its `tool_calls` message. Both the **streaming** loop in
`MeaiLlmClient` and the non-streaming `SmartToolCallingChatClient` use it.

**Final no-tools summary turn.** When a turn stops because the roundtrip cap or the max-consecutive-tool-errors guard
was hit, both loops give the model **one** final tools-disabled roundtrip ("Tool budget exhausted. Do not call any more
tools. Reply in plain text from the real tool results …") instead of returning empty or canned text. This runs at most
once per turn.

**Duplicate/echo handling.** Only a **cross-turn echo** — a call whose combined signature was already registered by an
*earlier* turn in the same request — is suppressed as a duplicate. Identical calls issued together within one batch/turn
(e.g. "spawn tree" three times in one response) all execute; there is no intra-batch duplicate guard. A signature is
registered only **after** a batch/turn makes progress (at least one call did not fail), so a transiently-failed call can
be retried with the exact same arguments instead of being silently swallowed as an echo. A successful call that changes
state (a mutating tool, or `ILlmToolCallEffects.ChangesState` true) makes the signatures of earlier reads stale, so an
identical read after it runs again; the signatures of calls that change state are kept.

**Consecutive-error abort.** `ToolExecutionPolicy.IsMaxErrorsReached` counts only batches/turns where **every** call
failed; a partially-successful batch (e.g. 4 of 5 tool calls succeed) resets progress instead of counting toward the
3-strikes abort.

**Argument preflight.** Before a tool body runs, the policy refuses a call whose required argument is absent or `null`
(required names come from the tool's `ParametersSchema` and from the bound `AIFunction.JsonSchema`, so wrapper tools
with an empty metadata schema are covered), and a call whose argument cannot bind to the parameter type
(`LlmToolArgumentPreflight`, the same coercion MEAI uses). Both refusals are traced as `schema-validation` /
`arg-conversion`, never as "possibly executed", so the model may retry. `call_skill_tool` applies the same two checks to
skill tools. An empty or whitespace string counts as a present value and reaches the tool — validate it in the tool.
Details: [TOOL_AUTHORING_GUIDE](TOOL_AUTHORING_GUIDE.md#required-arguments-null-is-missing-empty-is-present).

Unity hosts can use the public `CoreAi` facade instead of subscribing to MessagePipe directly:

```csharp
IDisposable sub = CoreAi.SubscribeToolCalls(record =>
{
    if (record.Status == "completed" && record.Info.ToolName == "execute_lua")
    {
        Debug.Log($"Tool completed for {record.Info.RoleId}: {record.Info.ArgumentsJson}");
    }
});

IReadOnlyList<LlmToolCallRecord> recent = CoreAi.GetToolCallHistorySnapshot();
CoreAi.ClearToolCallHistory();
sub.Dispose();
```

For single-event hooks, subscribe to `CoreAi.OnToolCallStarted`, `CoreAi.OnToolCallCompleted`, or
`CoreAi.OnToolCallFailed`. `CoreAi.OnToolExecuted` remains available for the legacy successful-tool callback that
exposes the argument dictionary and raw result object. Prefer `SubscribeToolCalls` in tests because it observes the real
lifecycle event, not the final assistant text.

Custom `ILlmTool` implementations that should be exposed to MEAI must implement `IAIFunctionLlmTool` for a single
`AIFunction`, or `IAIFunctionsLlmTool` for multiple functions. `MeaiLlmClient` intentionally does not use reflection
duck typing for `CreateAIFunction()`; unknown `ILlmTool` implementations are skipped with a warning so binding behavior
stays explicit and testable. The functions of an `IAIFunctionsLlmTool` wrapper (for example `camera` →
`camera_capture` / `screenshot` / `camera_look` / `camera_list`) are called by their function names: the policy resolves
them to the wrapper, runs them under the wrapper's timeout / `EndsTurn` / mutating / duplicate settings, validates
arguments against each function's own schema, and lists the function names (not the wrapper name) under "Available
tools".

### 3.4 Logging Architecture

CoreAI uses **two logging interfaces**:

| Interface         | Package                  | Used by                                                                          | Static access  |
|-------------------|--------------------------|----------------------------------------------------------------------------------|----------------|
| **`ILog`**        | `CoreAI.Core` (portable) | `ToolExecutionPolicy`, `SmartToolCallingChatClient`, `LoggingLlmClientDecorator` | `Log.Instance` |
| **`IGameLogger`** | `CoreAI.Source` (Unity)  | `MeaiLlmClient`, `RoutingLlmClient`, Unity-side infrastructure                   | DI-injected    |

In production, `CoreServicesInstaller` registers `UnityLog : ILog` and sets `Log.Instance` to that adapter. Both
interfaces write to the same Unity console.

**Key rule for tool-call diagnostics**: the `[ToolCall]` per-call diagnostic line is written by `ToolExecutionPolicy`
via `ILog` (`Log.Instance`), **not** `IGameLogger`. If a PlayMode test uses a `SpyLogger : IGameLogger` to capture log
lines, it must **also** implement `ILog` and set `Log.Instance = spy` before invoking the pipeline, otherwise
`[ToolCall]` lines are silently dropped to `NullLog`.

```csharp
// PlayMode test pattern:
private sealed class SpyLogger : IGameLogger, ILog { ... }

[TearDown] public void TearDown() => Log.Instance = NullLog.Instance;

// In test body:
SpyLogger spy = new SpyLogger();
Log.Instance = spy;
```

**Never assert a CoreAI `ILog` message with `LogAssert.Expect`.** Whether an `ILog` line reaches the
Unity console depends on two pieces of process-wide state that any earlier test in the run may have
changed: `Log.Instance` (a `NullLog` swallows everything) and the live `GameLogFilter` mask/level. A
`LogAssert.Expect` over such a line therefore passes or fails by test order, not by behaviour. Register
an explicit recorder in the container under test and assert against it instead — see
`RecordingLog` in `CoreAI.Mods.Tests` and its use in `RbxWorldHostDiWiringEditModeTests`:

```csharp
// EditMode test pattern:
builder.RegisterInstance<ILog>(_log); // RecordingLog, not the ambient Log.Instance
...
Assert.IsTrue(_log.HasError("RbxWorldHost NOT resolved"));
```

### 3.5 Prompt Layers (what the model actually sees)

The first provider system prompt is **not** the literal string you pass to `AgentBuilder.WithSystemPrompt`.
CoreAI composes a byte-stable, role-wide prefix from four layers:

| Layer                                  | Source                                                                                                                                                                                                               | Configured by                                                           | Purpose                                                                                   |
|----------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------|-------------------------------------------------------------------------------------------|
| **1 — Universal Prefix**               | `ICoreAISettings.UniversalSystemPromptPrefix` (default: the 4-rule `CRITICAL RULES FOR ALL AGENTS` block, the same for a new settings asset and for the portable core; an asset saved earlier keeps its stored text) | `CoreAISettingsAsset` Inspector → **General → Universal Prompt Prefix** | Project-wide guard rails that apply to every role (style, safety, output format).         |
| **2 — Role base prompt**               | `AgentPromptsManifest` ScriptableObject **OR** `Resources/AgentPrompts/System/{RoleId}.txt` **OR** built-in fallback string for `BuiltInAgentRoleIds`                                                                | `AgentPromptsManifest` asset                                            | Stable per-role instructions (Agent, Analyzer, AINpc, PlainChat, SmartChat, example Creator). |
| **3 — Builder additional role prompt** | `AgentBuilder.WithSystemPrompt(...)` text stored in `AgentMemoryPolicy`                                                                                                                                              | Code                                                                    | Stable refinement of this registered role/NPC.                                            |
| **4 — Full role tool contract**        | All tools registered for the role, rendered in canonical name/schema order                                                                                                                                           | `AgentBuilder.WithTool(...)`, skills, built-ins                         | Stable role capability definitions shared across requests.                                |

**Shared-prefix order:** `Layer 1 + Layer 2 + Layer 3 + Layer 4`. Each layer is optional. The resulting
`LlmCompletionRequest.SystemPrompt` must stay byte-identical for every student using the same role/provider route.

All request/student-dependent content is later than that prefix when callers use the cache-safe request API.
`LlmCompletionRequest.ChatHistory` contains the conversation summary and recent transcript, followed by ordered
orchestration tail entries for:

1. `AiTaskRequest.RequestSystemInstructions` as `## Request System Instructions`;
2. canonical memory and pending memory updates;
3. `AllowedToolNames` / `ForcedToolMode` / `RequiredToolName` as
   `## Tool Availability (current request)`;
4. runtime/world state as `## World State`.

The transport appends the current `UserPayload` only after this tail. Native request `Tools` are still filtered to
the current turn; the tail explicitly forbids tools filtered out of the stable full role contract, preserving the
same enforcement for text-shaped backends. The current MEAI OpenAI-compatible adapter maps orchestration
`ChatRole.System` tail entries to provider-safe `ChatRole.User` messages headed `System context update:` because
some compatible templates reject a system role outside position zero. This preserves ordering and the stable
cache prefix, but does not claim provider system/developer authority for the volatile tail.

**Layer 3 write mode.** `WithSystemPrompt(...)` replaces the current builder-level Layer 3 fragment by default. This
keeps factories and reconfiguration code from accidentally carrying stale role instructions forward. If several
code-owned fragments must be combined deliberately, use `AppendSystemPrompt(...)` or
`WithSystemPrompt(..., SystemPromptWriteMode.Append)`:

```csharp
new AgentBuilder("Teacher")
    .WithSystemPrompt("You are a teacher.")
    .AppendSystemPrompt("Use short examples for this lesson.")
    .Build();
```

**Skipping the universal prefix.** Roles that need a fully custom prompt (strict JSON parsers, validators) opt out per
role:

```csharp
new AgentBuilder("JsonParser")
    .WithSystemPrompt("You are a strict JSON parser. Output JSON only.")
    .WithOverrideUniversalPrefix() // skips Layer 1 for this role
    .Build();
```

**Per-request prompt APIs.** `AiTaskRequest.SystemPrompt` keeps its legacy contract: it replaces the role base
prompt for that request and is included in the first provider system message. Existing integrations therefore do
not silently change behavior, but a per-student value there fragments the shared cache.

Use `AiTaskRequest.RequestSystemInstructions` for volatile current-turn or student guidance. It is emitted in the
ordered tail and does not replace or mutate the role prefix.

Cache reuse is scoped conceptually to a stable agent/role prompt version and provider route, never to a student.
Student memory/history/limits remain tail data. Routers may hold several physical warm copies on different
endpoints, so validate real savings with provider `cached_tokens` / `cache_write_tokens`; byte-identical prefixes
prove eligibility but cannot guarantee a hit. Identical instances of one role/persona share the same eligible
prefix across students; every unique persona/prompt version creates another prefix on each selected endpoint.

OpenAI-compatible provider fields are configured in code without reflection:

```csharp
OpenAiHttpOptions options = OpenAiHttpOptions.From(settings);
options.SetProviderBodyParameter("provider", new JObject
{
    ["order"] = new JArray("cloudflare/fp8"),
    ["allow_fallbacks"] = false
});
options.SetProviderBodyParameter("session_id", "coreai-teacher-v3");
```

The safe API recursively sorts object keys, preserves array order, rejects CoreAI-owned structural keys, and is
atomic. C# `null` removes a field; `JValue.CreateNull()` sends JSON `null`. OpenRouter `session_id` must be an
opaque application/agent cohort, never `studentId`, email, login, learner GUID, or other PII. A small fixed shard
set is appropriate only when deliberately designed for throughput. The exact `cloudflare/fp8` pin above makes
cache measurement reproducible but disables fallback; remove or redesign it for production availability.
The raw `ExtraBodyJson` property is retained as an advanced backwards-compatible escape hatch and can override
reserved fields, so prefer `SetProviderBodyParameter` in new code.

**How to inspect the actual final prompt.** Two options:

1. Toggle `Log LLM Input` on `CoreAISettingsAsset` (Inspector → Debug → Log LLM Input). The composed prompt is dumped to
   the console for every request.
2. Read `AgentTurnTrace.SystemPromptPreview` for the shared prefix. To inspect volatile tail ordering, capture
   `LlmCompletionRequest.ChatHistory` in an `ILlmClient` test double (see `PromptCacheLayeringEditModeTests`).

**Common confusion.** A frequent first-time issue is "I wrote *You are a pirate*, but the agent keeps mentioning rules I
never wrote." That's Layer 1 leaking through. Either edit `UniversalSystemPromptPrefix` on the asset, or call
`WithOverrideUniversalPrefix()` for that single role. Editing the prefix changes behavior for every agent that does not
opt out — make that edit deliberately.

**Why these layers and not one big prompt?** They keep universal rules in one place, role catalogues reusable,
registered role customization beside the agent definition, and the expensive full tool contract shared across
students. The separate volatile tail prevents one student's memory or current lesson state from destroying cache
reuse for everyone else.

---

## 4. LLM: execution modes and routing

`LlmExecutionMode` is the public mode surface. One project can use a single global mode from `CoreAISettingsAsset`, or
several modes at once through `LlmRoutingManifest` profiles.

| Mode                     | Runtime client path                                                                                                                                        | When to use                                                                                                                                                                                                                                                                                                                                                                  |
|--------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Auto** (asset default) | Legacy selection: LLMUnity first or HTTP first per `AutoPriority` (default `LlmUnityFirst`), then `OfflineLlmClient`; WebGL players try HTTP, then Offline | Existing scenes and assets                                                                                                                                                                                                                                                                                                                                                   |
| **LocalModel**           | `OpenAiChatLlmClient` over `LlmUnityServerHttpSettings` (LLMUnity's built-in OpenAI-compatible server behind the scene `LLMAgent`)                         | Local/offline prototyping and shipped local models                                                                                                                                                                                                                                                                                                                           |
| **ClientOwnedApi**       | `OpenAiChatLlmClient`                                                                                                                                      | User/developer owns the provider key                                                                                                                                                                                                                                                                                                                                         |
| **ClientLimited**        | `ClientLimitedLlmClientDecorator` → `OpenAiChatLlmClient`                                                                                                  | Local caps for demos or prototypes                                                                                                                                                                                                                                                                                                                                           |
| **ServerManagedApi**     | `RefreshOnUnauthorizedDecorator` → `ServerManagedLlmClient` pointed at a backend proxy                                                                     | Production WebGL/multiplayer/school/SaaS deployment                                                                                                                                                                                                                                                                                                                          |
| **Offline**              | `OfflineLlmClient` or `StubLlmClient`                                                                                                                      | Tests and builds without live model access. **Conversational** roles (chat, `Teacher`-style ids, NPC dialog) receive a single **Offline Custom Response** line from settings — never the full serialized `UserPayload`. **`SourceTag == "Chat"`** failures return a trimmed error string to the orchestrator caller instead of `null`. See **COREAI_SETTINGS.md** (Offline). |

**Runtime backend switching:** the static facade **`CoreAiBackend`** (`ApplyHttpApi` / `ApplyLlmUnity` /
`ApplyOffline` / `ApplyAuto`, hot `SetModel` / `SetApiKey` / `SetApiBaseUrl`, `VerifyAsync` health probe,
`OnBackendChanged`) switches the primary backend at runtime without restarting the scene; the Hub **AI Settings** page
(`com.neoxider.coreaihub`) edits the same settings through `CoreAiBackend` (the uGUI `CoreAiBackendPanel` was removed in
6.0.0). See **[RUNTIME_BACKEND_SWITCHING.md](RUNTIME_BACKEND_SWITCHING.md)** — including the caveat that only the
legacy-fallback primary client is swapped; explicit `LlmRoutingManifest` profiles are not touched.

`RoutingLlmClient` resolves a role through `LlmClientRegistry`, annotates `LlmCompletionRequest.RoutingProfileId`, and
publishes `LlmBackendSelected`, `LlmRequestStarted`, `LlmRequestCompleted`, and `LlmUsageReported` via MessagePipe.
Diagnostics and UI code should subscribe to those messages instead of inspecting registry internals.

**Note (child `LifetimeScope`):** those events are published with `IPublisher<T>` from **`CoreAILifetimeScope`**. If
your title uses a **child** scope and a **second** `RegisterMessagePipe()`, constructor-injected
`ISubscriber<LlmRequestStarted>` (and related types) resolved **only** in the child may attach to a **different** broker
graph, so you will see **no** LLM telemetry despite live completions. Use **`GlobalMessagePipe.GetSubscriber<T>()`**
after the parent scope has built (same provider as `CoreServicesInstaller`’s `SetProvider`), or avoid a second
`RegisterMessagePipe` and extend the parent pipe for game-only events.

**Note (PlayMode tests without a scene scope):** use **`CoreAi.SubscribeToolCalls`** for assertions whenever possible.
It receives the same lifecycle events as MessagePipe and does not require a scene `CoreAILifetimeScope`. If a test
specifically validates MessagePipe integration, call
**`GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics()`** (or use **`TestAgentSetup`**, which invokes
it in **`Initialize`**) before subscribing to `GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()`.

`ServerManagedApi` supports dynamic backend authorization:

```csharp
ServerManagedAuthorization.SetProvider(() => "Bearer " + authTokenStore.CurrentJwt);
```

For dynamic usage attribution without recreating the client, register an
`IRequestHeaderProvider` via `ServerManagedAuthorization.SetRequestHeaderProvider(...)`. `ServerManagedLlmClient`
snapshots headers once per `CompleteAsync` / `CompleteStreamingAsync` invocation, so the internal HTTP/auth retry,
external sync retries after a retryable result/exception, and the streaming pre-commit retry cannot change lesson/cohort
in the middle of a logical request. The next invocation picks up a fresh value, even
if the host reuses the same `LlmCompletionRequest` object. A custom hook cannot override
`Authorization`, `Content-Type`, `Idempotency-Key`, and
`X-Request-Id`; the backend must still validate the client-supplied value. See
[SERVER_MANAGED_PROTOCOL.md](../../CoreAI/Docs/SERVER_MANAGED_PROTOCOL.md).

Provider failures use `LlmErrorCode` on `LlmCompletionResult`, `LlmStreamChunk`, and `LlmRequestCompleted`, so callers
can handle `QuotaExceeded`, `AuthExpired`, `RateLimited`, `BackendUnavailable`, and other stable categories without
parsing error text.

For mixed routing, create profiles such as `player_server`, `analyzer_limited`, and `creator_local`, then map role ids
to those profiles. A single request always resolves to one concrete backend, but the scene can keep multiple profiles
active.

Symbol **`COREAI_LLM`** (manual positive opt-in, since v7.0.0): compiles provider-backed HTTP/MEAI and available
LLMUnity client implementations, provider transports, and their focused tests. Portable orchestration/queueing, scripted
and stub clients, chat contracts/UI, tool contracts, and the required Microsoft.Extensions.AI assemblies remain in Core
without the symbol. Add or remove it via **CoreAI → Setup → Modules → LLM Providers** or **Project Settings → Player →
Scripting Define Symbols**.

Symbol **`COREAI_HAS_LLMUNITY`** (automatic): defined via `versionDefines` in the `CoreAI.Source` asmdef when the
`ai.undream.llm` package is installed. Code that depends on LLMUnity types (`LLM`, `LLMAgent`, `LLMManager`) —
`ConfigurableLlmAgentProvider`, `LlmUnityAutostartEntryPoint`, `LlmUnityHostConfigurator`, `LlmUnityModelBootstrap` —
compiles **only** with this symbol and never on WebGL. The LLMUnity client path in `LlmPipelineInstaller`
(`OpenAiChatLlmClient` over `LlmUnityServerHttpSettings`) additionally needs `COREAI_LLM`. Users do not set
`COREAI_HAS_LLMUNITY` manually.

Symbol **`COREAI_LUA`** (manual positive opt-in, since v7.0.0): compiles the Lua (Lua-CSharp) runtime surfaces and
Lua-dependent tests in. It is independent of `COREAI_LLM`: either module can compile alone, while both symbols enable
the full runtime. Lua-CSharp ships bundled inside the CoreAI Mods package (`Assets/CoreAIMods/Plugins/Lua.dll` +
`Lua.Annotations.dll`), so enabling Lua requires only the define, not another package install. Add or remove the define
via **CoreAI → Setup → Modules → Lua (Lua-CSharp)** or **Project Settings → Player → Scripting Define Symbols**.

**LLMUnity defaults (Editor / desktop player):** when **`LocalModel`** / **`UseLlmUnity`** is on,
**`ConfigurableLlmAgentProvider`** can **auto-create** a runtime **`LLM` + `LLMAgent`** from **`CoreAISettingsAsset`**
if the scene has none (**`LlmUnityAutoCreateRuntimeHost`**, default **on**). **`GgufModelPath`** on the asset is applied
to **`LLM.model`** before Model Manager fallback. **`LlmUnityAutostartLocalServer`** (default **on**) triggers a post-DI
warm-up via **`LlmUnityAutostartEntryPoint`** (timeout: **`LlmUnityStartupTimeoutSeconds`**). On WebGL and other
unsupported players `LocalModel` resolves to `UnsupportedLocalModelLlmClient`
(see [ARCHITECTURE §WebGL Rule](ARCHITECTURE.md#webgl-rule)); without a usable `LLMAgent`, without LLMUnity installed,
or without `COREAI_LLM` it resolves to `StubLlmClient`.
See [LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md). **Editor-time creation:** both
`CoreAI/Setup/Create Chat Demo Scene` and `CoreAI/Setup/Create Bare Scene (advanced)` call the shared
`CoreAIBuildMenu.NeedsLlmUnity` / `TryCreateLlmUnityObjects` and add `LLM` + `LLMAgent` to the generated scene up front
when the settings need them, so the components are visible and configurable before the runtime fallback would ever kick
in. **Standalone menu:** `CoreAI/Setup/Create LLMUnity Objects (LLM + LLMAgent)` calls the same
`TryCreateLlmUnityObjects` directly on the current scene regardless of settings, for adding the host to an existing
scene without recreating it. **Native tool-calling via local OpenAI server:** the LLMUnity backend runs the model as its
**built-in OpenAI-compatible server** (`llm.remote = true` + **`LlmUnityServerPort`**, default 13333, set **before** the
service initializes) and CoreAI talks to it through the **native HTTP client** (`OpenAiChatLlmClient` over
`LlmUnityServerHttpSettings`, `POST /v1/chat/completions`) — so LLMUnity gets real structured `tool_calls` + SSE
streaming, exactly like LM Studio, with **no** external server to install. The native tool channel follows
`CoreAISettingsAsset.LlmUnityToolChannel` (`Auto` = native). `LlmUnityAutostartEntryPoint` polls the endpoint until it
accepts requests before declaring ready. The server exposes only `/v1/chat/completions` (no `/v1/models`), so the model
name is passed explicitly.

**Observability:** **`GameLogFeature.Llm`** (LLM requests); **`GameLogFeature.Metrics`** (orchestrator metrics; part of
**`AllBuiltIn`** / **`All`**). A `GameLogSettingsAsset` serialized before its settings-version field existed has its
"everything" preset widened to **`AllBuiltIn`** once, keyed on that field, so a deliberate partial selection is never
overwritten. Filtering by **`traceId`** links **`LLM >`** / **`LLM <`** / **`LLM x`** and **`ApplyAiGameCommand`**.

For streaming with tool-calling, `MeaiLlmClient.CompleteStreamingAsync` uses one cycle per MEAI step. When — and only
when — the client actually interprets prose as tool calls (`interpretProseAsToolCalls`: no native tool channel, or tools
declared with nothing bound, or the explicit `AllowTextShapedToolCallsOnNativeEndpoint` opt-in), it applies a **hybrid
JSON hold**: only the prefix that cannot be part of an incomplete text-shaped tool JSON is streamed live; the rest is
held until extraction runs, so tool JSON does not leak into the chat. Native **`delta.tool_calls`** (Path 2) and
text-shaped JSON (Path 1) both reconcile any held prefix with the cleaned assistant string and emit a **suffix** as
**`LlmStreamChunk.Text`** when needed. There is no full-iteration buffering switch.
By default, per-role streaming override is enabled for roles with tools (`AgentMode.ToolsAndChat` and
`AgentMode.ToolsOnly`); for `AgentMode.ChatOnly` the standard fallback from settings remains.
`CoreAIGameEntryPoint` in the Unity layer is idempotent: a repeated `Start()` is ignored, and a second entry point in
the same process does not reinitialize the global `CoreAIAgent` — it registers as a standby owner (Debug line on
`LogTag.Composition`) and takes over if the owning scope is disposed.

### 4.1 Assistant text and reasoning contract (7.0.7+)

The public LLM result has two deliberately separate channels:

| Buffered completion                    | Streaming completion           | Contract                                                                                                                                                   |
|----------------------------------------|--------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `LlmCompletionResult.Content`          | `LlmStreamChunk.Text`          | The only visible assistant answer. Build UI text, commands, notes, and assistant chat history from this channel only.                                      |
| `LlmCompletionResult.ReasoningContent` | `LlmStreamChunk.ReasoningText` | Ephemeral diagnostics from provider `reasoning_content` / `reasoning` / `reasoningContent` or inline `<think>` spans. Never merge into the visible answer. |

When provider content is empty and reasoning is non-empty, CoreAI preserves the reasoning field but does
not promote it. The buffered path reports `LlmErrorCode.EmptyResponse`; the streaming path can deliver
reasoning diagnostic chunks and then an `EmptyResponse` terminal chunk without visible text.

**Persistence boundary:** reasoning must never enter MemoryTool, `IAgentMemoryStore` chat history,
generated student/player notes, `ApplyAiGameCommand.JsonPayload`, `AgentTurnTrace.AssistantResponse`, or
any other automatic assistant record. Those paths consume only `Content` / accumulated `Text`. A host may
show reasoning in an explicitly diagnostic UI, but any durable diagnostic capture must be separate,
opt-in, redacted, and governed by its own retention policy.

---

## 5. Prompts and roles

- **System prompt chain:** manifest (optional) → **`Resources/AgentPrompts/System/<RoleId>.txt`** → built-in fallback
  (**`BuiltInAgentSystemPromptTexts`**).
- **Built-in roles:** **Agent**, **Analyzer**, **AINpc**, **PlainChat**, **SmartChat** (**`BuiltInAgentRoleIds`**,
  **`AgentRolesAndPromptsTests`**). **Creator** is the one example role (`ExampleAgentRoles.Apply(policy)`). Since core
  **3.2.0**: typed **`RoleId`** struct (implicit `string` conversions, `RoleId.Agent`, `RoleId.SmartChat` etc.) — prefer
  it over inline role-string literals.
- **Custom agents:** use **`AgentBuilder`** to create agents with unique tools.
  See [AGENT_BUILDER.md](../../CoreAI/Docs/AGENT_BUILDER.md). A request naming a role nothing defines fails with
  `LlmErrorCode.InvalidRequest` and "Unknown agent role 'X': nothing registers it. ..."; a request without a role id is
  the Agent's. From code, the player's agent is **`CoreAi.Agent`** (same role, history and session as the chats).
- **User payload:** default JSON like `{"telemetry":{...},"hint":"..."}` from **`GameSessionSnapshot.Telemetry`**; Lua
  repair adds **`lua_repair_generation`**, **`lua_error`**, **`fix_this_lua`** (**`AiPromptComposer`**).
- **Runtime context:** register `IAiPromptContextProvider` implementations to build per-request context such as current
  quest, lesson slot, learner profile, or objective; the orchestrator emits it in the final system-role `## World State`
  tail message, never in the shared prefix.
- **Agent memory (optional):** the agent persists memory via **MEAI tool calling**:
    - `{"name": "memory", "arguments": {"action": "write", "content": "..."}}` — overwrite
    - `{"name": "memory", "arguments": {"action": "append", "content": "..."}}` — append
    - `{"name": "memory", "arguments": {"action": "clear"}}` — clear
    - further actions: `read`, `str_replace`, `insert`, `delete`, `rename` (see `MemoryTool`)

  By default (`AgentMemoryPolicy`) every built-in role has the memory tool enabled with default action `append`, except
  **PlainChat** (no memory tool). Chat history is on for every built-in role except **Agent**; **PlainChat** /
  **SmartChat** also persist it. The **Agent**'s chat-source turns read and write one persisted chat session
  (`RoleDefinition.PersistChatSession`, `AgentMemoryPolicy.SetChatSessionPersisted`). **Agent** (and the example
  **Creator**) default to unlimited tool-call roundtrips.
  `CoreAILifetimeScope` uses `AgentMemoryPersistenceMode.Persistent` by default; `FileAgentMemoryStore` (layout v2)
  writes two files per key under `Application.persistentDataPath/CoreAI/AgentMemory/`: `<stem>.json` (memory document,
  versions, system-prompt snapshot) and `<stem>.history.jsonl` (one JSON line per chat/transcript record), where
  `<stem>` is the role id for unscoped legacy data. A host that must leave no student conversation files calls
  `SetAgentMemoryPersistenceMode(AgentMemoryPersistenceMode.SessionOnly)` on the inactive scope before VContainer build;
  memory, flat chat, structured transcript and compacted summary then use process-only backing. For multi-user or
  session-scoped products, also supply an `IAgentMemoryScopeProvider` that returns tenant/user/session/topic for the
  current request. Every non-empty scope is persisted under the stem `scope-v1-<full SHA-256>`; the same opaque key
  partitions file mutation locks, transcripts, summaries, chat history, and queue cancellation without placing raw ids
  in filenames/logs. The default provider returns `AgentMemoryScope.Empty`, preserving one role-only memory **and
  chat-history** key; that is safe only for a one-user process, disabled memory/history, or intentionally shared state.
  Scoped stores never auto-claim that shared legacy file: migrate a bare role explicitly into one chosen scope, then
  clear/archive the old role key. A multi-tenant server must never keep the empty default.

- **MEAI tools on Unity (`ToolInvocationMarshaler`):** `ToolExecutionPolicy` wraps MEAI **`AIFunction.InvokeAsync`** in
  **`ICoreAISettings.ToolInvocationMarshaler`**. **`CoreAISettingsAsset`** supplies
  **`UnityMainThreadLlmAsyncMarshaler`**: **`UniTask.SwitchToMainThread`** in Play Mode and players, and an inline call
  in **Edit Mode** (`!Application.isPlaying`) to avoid deadlock with **`Task.Wait`/`Result`** on the editor managed main
  thread. The hop is needed because, outside WebGL, **`SmartToolCallingChatClient`** and **`QueuedAiOrchestrator`**
  resume with **`ConfigureAwait(false)`** (see [ARCHITECTURE §WebGL Rule](ARCHITECTURE.md#webgl-rule)). With
  **`COREAI_LLM`** enabled, HTTP OpenAI traffic is handled by portable **`MeaiOpenAiChatClient`** in **`CoreAI.Core`**
  through an **`IOpenAiHttpTransport`**: **`HttpClientOpenAiTransport`** (`System.Net.Http.HttpClient`) in the Editor
  and native players, the fetch / `UnityWebRequest` transports in WebGL players.

---

## 5.1 MessagePipe extension points (beginner → pro)

CoreAI uses **MessagePipe** as the Unity-side integration bus. The default orchestrator flow is:

`AiOrchestrator` → `IAiGameCommandSink` → `MessagePipeAiCommandSink` → `IPublisher<ApplyAiGameCommand>` →
`AiGameCommandRouter`

The important rule: **gameplay handling must run on the Unity main thread**. `AiGameCommandRouter`
already does `UniTask.SwitchToMainThread()` before running world commands, logging, and raising
`CommandReceived`.

### Beginner path: subscribe after the safe router

For UI, tutorials, simple game reactions, or debugging, use:

```csharp
AiGameCommandRouter.CommandReceived += OnAiCommand;

private void OnAiCommand(ApplyAiGameCommand cmd)
{
    // Already on Unity main thread.
    Debug.Log(cmd.JsonPayload);
}
```

This is the easiest extension point: no direct DI or MessagePipe subscription is required, and it is safe
to touch Unity objects.

### Pro path: subscribe to MessagePipe directly

For larger systems, register your own `ISubscriber<ApplyAiGameCommand>` subscriber in the container.
This is useful for analytics, multiplayer replication, custom command routing, save integration, or
domain-specific systems.

If you subscribe directly to MessagePipe, **marshal your handler to the main thread** before touching
Unity APIs:

```csharp
_subscription = subscriber.Subscribe(cmd =>
{
    UniTask.Void(async () =>
    {
        await UniTask.SwitchToMainThread();
        // Safe Unity/GameObject work here.
    });
});
```

Direct MessagePipe subscribers may also run lightweight, thread-safe work without switching (for example
enqueueing telemetry), but Unity scene mutation, UI, `GameObject`, `Transform`, `Animator`, and most save/UI
integrations should use the main-thread path.

### Publishing commands

Prefer publishing through `IAiGameCommandSink` when you are inside CoreAI/agent code. Use
`IPublisher<ApplyAiGameCommand>` directly only in Unity integration code that is already part of the
MessagePipe composition. Keep payloads explicit (`CommandTypeId`, `TraceId`, `SourceRoleId`) so logs and
external subscribers can follow the agent work.

---

## 6. Lua for the Agent

Lua lives in the optional **`com.neoxider.coreaimods`** package (Lua-CSharp VM, `COREAI_LUA`).

- How the model runs Lua: the **`execute_lua`** tool (one-off chunk, `LuaCsGameToolExecutor`) and **`manage_mods`**
  (persistent mods). There is no automatic execution of Lua found in an `AiEnvelope`.
- Envelope path (opt-in): **`AiLuaPayloadParser`** (markdown → JSON **`ExecuteLua`**) plus
  **`LuaCsAiEnvelopeProcessor`**, which runs the chunk, publishes `LuaExecutionSucceeded` / `LuaExecutionFailed` and
  schedules Agent repair up to `MaxLuaRepairRetries`. It is not registered by default; construct it and call
  `Process(cmd)` from your own `ApplyAiGameCommand` subscriber.
- Execution: **`LuaCsSecureEnvironment`**, **`LuaCsExecutionGuard`**, **`LuaCsApiRegistry`**.
- Limits: `LuaCsExecutionGuard` applies **wall-clock**, **step** and **allocation** caps so infinite Lua loops cannot
  hang forever; the per-resume budget every coroutine arms is set by the game on `CoreAiModsLifetimeScope`
  (`LuaCsCoroutineBudgetSettings`, see [LUA_SANDBOX_SECURITY](../../CoreAI/Docs/LUA_SANDBOX_SECURITY.md)).
- Default game calls: **`LuaCsLoggingRuntimeBindings`** / **`CoreDefaultLuaCsRuntimeBindings`** — **`report(string)`**,
  **`add(a,b)`**.
- Extension: implement **`CoreAI.Ai.LuaCs.ILuaCsGameRuntimeBindings`** and register your functions on
  **`LuaCsApiRegistry`** (whitelist), e.g.
  `registry.Register("custom_function", new Action<string>(msg => Debug.Log(msg)));` — reference implementation:
  `Assets/CoreAI.Demos/ModdableUnits/Scripts/UnitForgeLuaBindings.cs`. The bindings object is passed to
  `LuaCsGameToolExecutor` / `LuaCsAiEnvelopeProcessor`; for a mod stack you build with `LuaCsModRuntimeFactory.Create`,
  pass the same registration as `LuaCsModStackOptions.AdditionalGameplayBindings`. The default `RegisterCoreAiMods`
  composition does not take custom bindings yet.
- World control (runtime): the built-in **World Commands** feature adds Lua API `coreai_world_*` and executes commands
  on the Unity main thread via MessagePipe. See **[WORLD_COMMANDS.md](WORLD_COMMANDS.md)**.

### 6.1 Lua version persistence and data overlay (platforms, restart)

This is **separate** CoreAI file storage under `Application.persistentDataPath` (via `File.WriteAllText` / read when
creating the store), **not** Neo SaveProvider and not the title’s shared game save.

| What                    | Default path                                                           |
|-------------------------|------------------------------------------------------------------------|
| Agent Lua versions | `persistentDataPath/CoreAI/LuaScriptVersions/lua_script_versions.json` |
| Data overlays           | `persistentDataPath/CoreAI/DataOverlayVersions/data_overlays.json`     |

- **After restarting the game**, when the container starts the store reads JSON again: **current** text (`current`) and
  **revision history** are restored; orchestrator/Lua use the loaded state.
- **Android / iOS / Desktop** — normal writes to the app directory; data persists across sessions until the user
  uninstalls the app or clears “app data”.
- **WebGL** — in `AgentMemoryPersistenceMode.Persistent` mode `persistentDataPath` maps to browser storage (IndexedDB /
  IDBFS): agent memory and chat use **`FileAgentMemoryStore`** and conversation summaries use
  **`FileConversationSummaryStore`** under **`CoreAILifetimeScope`** on the **player** too. **The web template must pass
  `config.autoSyncPersistentDataPath = true` to `createUnityInstance()`** — that is what makes the engine flush every
  `persistentDataPath` write to IndexedDB by itself. Unity's stock templates ship the line commented out, so add it to
  your own template or run **`CoreAI/Setup/Install WebGL Template`**, which copies the template shipped inside the
  package into `Assets/WebGLTemplates/CoreAI` and selects it. `CoreAIWebGlPersistentDataSyncBuildGuard` fails the build
  without it (opt out for a player that ships without CoreAI storage with the scripting define symbol
  **`COREAI_WEBGL_NO_PERSISTENCE`**, which is logged on every build) and `CoreAiWebGlPersistence` reports a visible
  error at runtime. CoreAI does not drive `FS.syncfs` by hand: Unity 6.3 deprecated that path and its completion
  callback never fires. `SessionOnly` keeps memory, chat, transcript and summary in memory and does not call file
  persistence. Users can clear site data; quota limits may apply — see [Unity documentation](https://docs.unity3d.com/)
  for your version under WebGL.
- **Sync with cloud / a single game save** needs a separate integration (copy files, custom provider, or mirroring after
  `RecordSuccessfulExecution`).

### 6.2 Storage root (where every CoreAI file store lives)

Every default CoreAI file store resolves its folder from one place, `CoreAI.Infrastructure.CoreAiStorageRoot`:
agent memory and chat history, conversation summaries, token calibration, `llm-endpoints.json`, Lua script
versions, data overlays, skills, the audit log, the world snapshot, Lua mod state, mod sources, world packages
(`Saves/`) and the Lua log file. Each is `CoreAI/<folder>` under `CoreAiStorageRoot.PersistentDataRoot`, which is
`Application.persistentDataPath` unless something overrides it; the paths in the tables above are that default.

```csharp
// A dedicated server or launcher, before any CoreAI scope builds:
IDisposable storage = CoreAiStorageRoot.Override(Path.Combine(dataVolume, "profiles", profileId));
// ... keep it for the process lifetime, or Dispose() it to fall back to the previous root.
```

- **One switch for every store.** Overriding the root moves all default stores together; an explicit path given to
  a store's own constructor (or to `RegisterWorldCommands(..., worldStateSnapshotPath)`) still wins.
- **Resolved at construction.** A store reads the root once when it is built, so an override must be in place before
  the scope builds; a store keeps its folder even if the override ends while it is alive.
- **Scopes nest.** `Override` returns a scope; disposing it restores whatever was active before, in any order.
  Empty, relative and `.`/`..` roots throw `ArgumentException`. `CoreAiStorageRoot.Combine(...)` builds a path under
  the CoreAI folder and rejects rooted or traversal segments.
- **Tests never use your saves.** The test packages redirect the root to a fresh `%TEMP%/cai-ts-<id>` directory for
  every EditMode and PlayMode run (`CoreAiTestStorageRootRunCallback`, a Unity Test Framework run callback) and delete
  it when the run finishes, so scene tests and production scopes built by tests cannot touch
  `Application.persistentDataPath`. The guard `CoreAiStorageRootEditModeTests` fails if code outside the provider reads
  the engine data path directly.
- **WebGL.** The engine persists only `Application.persistentDataPath` to IndexedDB; an override outside it lasts only
  for the session.

---

## 7. Tests

| Assembly                                            | How to run                                       | What it covers                                                                                                                                                                                                                                                        |
|-----------------------------------------------------|--------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **CoreAI.Core.Tests**                               | Test Runner → Edit Mode                          | Portable-core fixtures that reference only `CoreAI.Core` (for example `LlmErrorPresentationEditModeTests`); they prove `com.neoxider.coreai` compiles and tests without the Unity layer.                                                                              |
| **CoreAI.Tests**                                    | Test Runner → Edit Mode                          | Prompts, stub LLM, orchestrator, tool policy, chat service, Lua repair prompt composer. The Lua sandbox and payload-parser suites (`LuaCsSecureSandboxEditModeTests`, `AiLuaPayloadParserEditModeTests`) live in **`CoreAI.Mods.Tests`** (`com.neoxider.coreaimods`). |
| **PlayMode assemblies** (`CoreAI.Tests.PlayMode.*`) | Test Runner → Play Mode (**filter by assembly**) | **`FastNoLlm`** — quick stub coverage; **`LlmVerification`** — streaming/HTTP/tool/memory probes (env **`COREAI_OPENAI_TEST_*`** / LLMUNITY — see LLMUNITY doc); **`Scenarios`** — crafting / merchant narratives. Shared helpers: **`Shared`**, **`LlmInfra`**.      |

Reasoning-isolation runtime regression: in Test Runner select **PlayMode** and filter by
`CoreAI.Tests.PlayMode.ReasoningIsolationPlayModeTests` (assembly
`CoreAI.Tests.PlayMode.FastNoLlm`). Its fake `IOpenAiHttpTransport` exercises the real provider adapter,
LLM adapter, orchestrator, chat service, consumer callback, and history boundary without a model, API key,
or network request.

Recommendation: run **Edit Mode** before a PR; Play Mode when DI/scene or the HTTP client changes.

Current Edit Mode checks for recent stability fixes:

- `CoreAIGameEntryPointEditModeTests` — single-init behavior for the CoreAI facade when the entry point starts twice.
- `MeaiLlmClientEditModeTests.CompleteStreamingAsync_ToolJsonWithVisiblePrefix_KeepsPrefixAndHidesJson` — tool-call JSON
  does not reach the UI; visible text is preserved.
- `MeaiLlmClientEditModeTests.CompleteStreamingAsync_TooManyToolIterations_ReturnsTerminalError` — streaming tool loop
  ends with a controlled error when the iteration limit is exceeded.

### Testing code that waits on a UniTask timer

**If the code under test resumes from `UniTask.Delay` or `CancelAfterSlim`, the test must yield editor
frames.** Those continuations run on the UniTask player loop, which in EditMode is driven by the editor
update; a plain `[Test] async Task` awaits without ever giving the editor a frame, so the timer never
fires. The test does not fail — it *hangs* until the runner kills it, minutes later, and because it
depends on what the rest of the run did it looks like flakiness rather than a mistake.

Use `[UnityTest]`, yield frames, and bound every wait so a stuck task is named instead of silent:

```csharp
[UnityTest]
[Timeout(30000)]
public IEnumerator DrainRemoval_DefersOwnedHostReleaseUntilTrackedRequestCompletes()
{
    ...
    yield return WaitForTask(registry.RemoveEndpointAsync("owned"), "drained endpoint removal");
}

private static IEnumerator WaitForTask(Task task, string what, float timeoutSeconds = 10f)
{
    float deadline = Time.realtimeSinceStartup + timeoutSeconds;
    while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
    {
        yield return null;                 // lets the editor loop tick, so UniTask timers fire
    }

    Assert.IsTrue(task.IsCompleted, $"{what} did not complete within {timeoutSeconds}s.");
    task.GetAwaiter().GetResult();         // rethrow faults exactly as await would
}
```

Live examples: `LlmEndpointRegistryPersistenceEditModeTests` (drain loop) and
`CoreAiChatServiceEditModeTests` (request timeouts, which additionally set `Time.timeScale = 0f` to
prove the deadline is real time, not game time).

---

## 8. Example game (`_exampleGame`)

- Scene **`RogueliteArena`** (see Build Settings): **`CompositionRoot`** with **`CoreAILifetimeScope`**,
  **`ExampleRogueliteEntry`** (arena + hotkeys).
- **F9** — **Agent** task (demo Lua + `report`), **`CoreAiLuaHotkey`** component (added at runtime by
  `ExampleRogueliteEntry`).
- Child **`LifetimeScope`** for game features: **`RogueliteArenaLifetimeScope`** is an empty stub that is not placed in
  the scene; add it on a child object with **Parent** = the `CoreAILifetimeScope` object if you move feature wiring to
  VContainer.

Details: [../../_exampleGame/README.md](../../_exampleGame/README.md).

---

## 9. Typical developer tasks

| Task                          | Where to look / what to do                                                                                                                                                                                                                                     |
|-------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| New agent role                | Constant or string id; prompt in Resources or manifest; add a test in **`AgentRolesAndPromptsTests`** if needed.                                                                                                                                               |
| New AI command type           | Extend handling of **`ApplyAiGameCommand.CommandTypeId`** (new subscriber or branch in the game); do not mix with raw LLM text without a parser.                                                                                                               |
| New Lua functions for the LLM | Implement **`ILuaCsGameRuntimeBindings`**; register delegates in **`LuaCsApiRegistry`** (whitelist). See [§6](#6-lua-for-the-agent).                                                                                                                |
| World control from Lua        | Use **World Commands** (`coreai_world_*`), configure `CoreAiPrefabRegistryAsset` and assign it on the `CoreAiLuaWorldModule` child of `CoreAILifetimeScope` (Inspector → **Add Lua / World Commands Module**). See **[WORLD_COMMANDS.md](WORLD_COMMANDS.md)**. |
| Change model / cloud          | [LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md); do not commit API keys for production.                                                                                                                                                           |
| Multiplayer                   | DGF_SPEC, **AI_AGENT_ROLES** (placement); LLM authority on the host is the game’s responsibility.                                                                                                                                                              |

---

## 9.1 Agent control (Control API)

Use the static facade `CoreAI.CoreAi` to manage current agent state (cancel tasks, clear memory, subscribe to tools).

### Stopping an agent (cancel tasks)

If an agent is generating for a long time or its task is no longer valid, you can programmatically cancel all its
current and queued tasks in `QueuedAiOrchestrator`:

```csharp
// Stop generation for a specific role (uses CancellationScope = roleId)
CoreAi.StopAgent("Teacher");
```

*Also available directly on the orchestrator:* `_orchestrator.CancelTasks("Teacher")` for the stock `scope == roleId`
path. For a domain scope, use
`((IScopedAiTaskCancellation)_orchestrator).CancelTasks("npc:merchant:dialogue", "Merchant")`.

### Stopping from built-in Chat UI (`CoreAiChatPanel`)

While a reply is generating and `CoreAiChatConfig.EnableStopGeneration` is on (the default), `CoreAiChatPanel` shows a
separate **Stop** button `coreai-chat-stop` next to the send button:

- red (`.coreai-chat-send-button-stop`, plus `.coreai-chat-stop-button`);
- label `X` (`StopButtonText`);
- tooltip: `CoreAiChatOptions.StopButtonTooltip` (the shipped default, `DefaultStopButtonTooltip`, is a Russian-language
  "Stop generation (Esc)"; set your own text through the chat options).

The send button stays a send control: a message sent while the turn runs shows at once and reaches the model at the
turn's next step (after the tool call in flight, or through one more round after the final answer) without interrupting
the stream or the thinking; see `LlmTurnInbox`. A custom UXML without `coreai-chat-stop` gets the button created beside
`coreai-chat-send`.

The user can interrupt generation:

- with the Stop button;
- with the `Esc` key while the chat is focused.

In both cases the UI calls `CoreAi.StopAgent(roleId)` and cancels the active request token, which safely stops the
current reply and related role tasks in `QueuedAiOrchestrator`. Lines the stopped turn had not delivered stay in the
role's history as the player's messages; nothing starts by itself. Busy state is set before the first `await`, and the
UI clears streaming/sending state after cancel. With `EnableStopGeneration` off there is no Stop button and Esc does not
cancel; sending during a turn still works.

#### Public busy contract

External code that gates work on chat-busy state (for example a production host's own submit-unlock logic) should
subscribe to `CoreAiChatPanel.BusyStateChanged` and read `CoreAiChatPanel.IsBusy` instead of reflecting on the private
`_isSending` / `_isStreaming` / `_isStopping` / `_isClearing` flags. The contract:

```csharp
public bool IsBusy { get; }                                  // _isSending || _isStreaming || _isStopping || _isClearing
public event Action<bool> BusyStateChanged;                  // UI thread, fires on transitions only
public event Action<int /*iteration*/, string /*lastTool*/> ToolRoundStarted;
public int CurrentTurnGeneration { get; }                    // monotonic, ++ at start of each turn
public void ResetBusyStateWithoutCancellation();             // unlock UI without cancelling HTTP or moving the turn generation
public bool AbandonCurrentTurn();                            // honestly gives up on the current turn (see below)
```

`ToolRoundStarted` fires before each LLM iteration inside a turn (after a tool result), so hosts can show "tool
advance_lesson (2/3)" badges without observing the private streaming state machine.

**`ResetBusyStateWithoutCancellation()` vs `AbandonCurrentTurn()`:** the first only clears the busy flags and
typing/streaming UI — the turn itself keeps running, and when it eventually finishes or fails it still owns the
transcript. Use it when the turn is already finished by its own code path and only the UI needs a nudge. If your own
watchdog is giving up on a turn that may still be in flight (e.g. a shorter host-side timeout than the package's HTTP
timeout), call `AbandonCurrentTurn()` instead: it bumps `CurrentTurnGeneration` (so the in-flight turn's own
completion/error handling recognises itself as stale and does not touch the transcript), cancels the active request the
same way the Stop button does, and resets busy state for you. It returns `true` only if a turn was actually in flight,
so you don't show a "no answer" message for nothing. After the panel's `OnDestroy`, `StopAgent()` and
`AbandonCurrentTurn()` are no-ops (`AbandonCurrentTurn` returns `false`). This is what prevents a host's own timeout
message from being followed by a second, redundant error bubble once the real request eventually fails.

**Stock chat template:** default floating size **~650×910** (see `CoreAiChatConfig` / `CoreAiChat.uss`), **vertical
scrollbar flush** to the panel’s inner right edge, and optional **`coreai-long-request-hint`** (status under the typing
row on long turns) — details in [README_CHAT.md](../Runtime/Source/Features/Chat/README_CHAT.md).

**Default assets are never created implicitly.** `CoreAIBuildMenu` runs no `[InitializeOnLoadMethod]` bootstrap on
editor load, so importing the package never writes into your `Assets/` — least of all a `Resources/CoreAISettings.asset`
that would then ship inside your player. Create them explicitly with **`CoreAI/Settings`** (settings asset only) or
**`CoreAI/Setup/Create Default Assets`** (settings + prompts + logging + permissions + routing + prefab registry); the
scene wizards (`Create Chat Demo Scene`, `Create Bare Scene (advanced)`) call the same code path.

### Clearing context

Reset chat history (short-term context) and/or long-term agent memory (MemoryTool):

`clearChatHistory: true` clears flat/structured turns and the scoped compacted conversation summary. An old
summary therefore cannot leak back into the next prompt after a visual chat clear. This holds equally for
`Persistent` and `SessionOnly` persistence policies.

```csharp
// Fully clear agent context (message history and memory)
CoreAi.ClearContext("Teacher");

// Clear only chat history (session context), leave agent memory intact
CoreAi.ClearContext("Teacher", clearChatHistory: true, clearLongTermMemory: false);

// Clear only long-term memory (facts, state), keep the current dialogue
CoreAi.ClearContext("Teacher", clearChatHistory: false, clearLongTermMemory: true);
```

### Subscribing to tool execution (`OnToolExecuted`)

For hooks (sounds, VFX, logging) you can subscribe to the global event for a successful tool call from the model (via
MEAI):

```csharp
private void OnEnable()
{
    CoreAi.OnToolExecuted += HandleToolExecuted;
}

private void OnDisable()
{
    CoreAi.OnToolExecuted -= HandleToolExecuted;
}

private void HandleToolExecuted(string roleId, string toolName, IDictionary<string, object?>? args, object? result)
{
    Debug.Log($"Agent {roleId} used tool {toolName}!");

    // Example: react to a specific tool
    if (toolName == "spawn_item" && args != null && args.TryGetValue("item_id", out object? itemId))
    {
        AudioSystem.PlaySound($"spawn_{itemId}");
    }
}
```

The built-in **`CoreAiChatPanel`** can append one diagnostic row per tool call when
**`CoreAiChatConfig.ShowToolCallsInChat`** is enabled (default **off**). Override
**`CoreAiChatPanel.FormatToolExecutedForChat`** for custom text. The tool-call display and chat history are keyed to the
**active** role, so switching agents (via the runtime agent dropdown or `EnableAgentSwitching()`) re-targets tool
bubbles and reloads that role's transcript. The **Hub-embedded chat** forces `ShowToolCallsInChat` on (via runtime
options) so tool progress is always visible there, independent of the shared chat config.

### Feed scrolling and the jump-to-latest button (`CoreAiChatPanel`)

Since 7.50.0 the feed follows the messenger pattern by default (`ChatScrollAnchor.KeepPosition`): assistant content
never moves the view, even when the reader stands at the bottom. The reader's own message, the jump-to-latest button
and history restore still scroll to the bottom. Other policies (`Bottom`, `AssistantMessageStart`,
`FollowIfAtBottom`) stay available through the serialized `scrollAnchor` field or an override of `ScrollAnchor`.

An answer that lands below the edge of the viewport is announced by `CoreAiChatScrollToLatest`: a button named
`coreai-chat-scroll-to-latest` (shown while the reader is away from the bottom) and a `Label` named
`coreai-chat-unread-count` (assistant messages that arrived meanwhile). The default `CoreAiChat.uxml` contains both;
a host UXML opts in by adding elements with these names. Extension points:

| Member                                            | Use                                                                                   |
|---------------------------------------------------|---------------------------------------------------------------------------------------|
| `ApplyScrollToLatestVisibility(element, visible)` | Own show/hide animation (default: USS class `coreai-chat-scroll-to-latest--visible`). |
| `OnScrollToLatestRequested()`                     | What the button does (default: back to the bottom, following again).                  |
| `NoteAssistantContentArrived()`                   | Call before adding a host-built assistant row (a card) so it counts as unread.        |
| `IsRestoringHistory`                              | Return `true` while re-rendering already delivered history through `AddMessage`.      |
| `UnreadMessageCount`                              | Current badge value.                                                                  |

A scroll the reader makes is never undone by a snap still in flight: the panel remembers the values it sets itself,
and any other scroller change counts as the reader's (`ClassifyFeedScroll`). After scrolling away from the bottom the
reader holds the view until their next own action (a sent message, the button, returning to the bottom): turn
anchors and card reveals do not move the feed meanwhile, in every policy except `Bottom`.
Standing at the bottom always means "follow", whoever put the feed there, so a reader who scrolls back down
releases the hold even onto a value the panel set earlier. **A host never writes `verticalScroller.value` itself:**
such a write is indistinguishable from the reader's scroll and cancels the pending bottom snaps; use the panel's own
`ScrollToBottom()` instead. If the host moves the chat tree between panels (a tab switch) without calling `BindUI`,
the button keeps its tree and works again once the same tree is re-attached.

What counts as unread: assistant message rows (each streamed segment is its own row) and host rows announced with
`NoteAssistantContentArrived`. Tool-call diagnostic rows (`ShowToolCallsInChat`) and restored history never count.
Under `KeepPosition` without the button in the UXML the panel logs one warning at bind.

### Clearing chat from UI (`CoreAiChatPanel`)

The built-in chat panel header (`CoreAiChatPanel`) has a clear button (`coreai-chat-clear`, label `C`) — on click it
clears all messages from the UI and resets **short-term context** (chat history) for the agent. That is the default
behavior.

You can control this in code:

```csharp
// Clear UI messages + chat history (default for the clear button)
chatPanel.ClearChat();

// Full clear: chat and long-term memory
chatPanel.ClearChat(clearChatHistory: true, clearLongTermMemory: true);

// Long-term memory only, keep the current dialogue in the UI
chatPanel.ClearChat(clearChatHistory: false, clearLongTermMemory: true);
```

---

## 9.2 Where CoreAI is often “heavy” and how to simplify the pipeline (recommendations)

Practical integration pain points and ways to keep CoreAI automatic but configurable.

### 1) Scene and default assets setup

**Problem:** easy to forget `CoreAILifetimeScope` (LLM backend, prompts, log settings, world prefab registry).

**Simplify:**

- **CoreAI → Setup → Create Default Assets** creates the settings asset, prompts manifest, log settings, permissions,
  routing manifest and an empty prefab registry in one step.
- **CoreAI → Setup → Validate Scene** checks that `CoreAILifetimeScope` is present and its references are valid, and
  logs warnings.
- Use **CoreAI → Delete All Persistent Saves...** (Editor only, **not** in Play Mode) to wipe the whole **`CoreAI`**
  folder under the storage root (by default **`Application.persistentDataPath/CoreAI`**) — agent memory and persisted
  chat, conversation summaries, Lua script versions, data overlays and any other CoreAI data stored there. Does **not**
  delete assets under `Assets/`.

### 2) Default LLM backend choice and stub fallback

**Problem:** “Why is the model silent?” — `LLMAgent` missing or HTTP off, and the core fell back to stub.

**Simplify:**

- Log an explicit summary at startup: backend=stub/llmunity/http and why.
- Show current backend and last request `traceId` in UI/dashboard.

### 3) Main thread vs background thread (Unity)

**Problem:** commands may arrive from the thread pool.

**Simplify:**

- Canonize one “apply to Unity” entry point (as with `AiGameCommandRouter`) and forbid handling directly from
  `ISubscriber<T>` without marshaling.
- Without UniTask, enqueue commands into a `ConcurrentQueue<ApplyAiGameCommand>` and drain it in `Update` / `LateUpdate`
  ([DGF_SPEC](DGF_SPEC.md) ADR-9.4).

### 4) Lua safety and predictability

**Problem:** infinite loops, API growth, Lua errors.

**Simplify:**

- Keep Lua API as **small features** (Versioning, World Commands, game bindings) and document each.
- Keep the sandbox limits (`LuaCsExecutionGuard`) on and log limit breaches as a distinct signal.

### 5) Versioning “scripts + configs”

**Problem:** Agent changes both code and data; fast rollback matters.

**Simplify:**

- Stable keys (use case id / overlay key) and a single “Versions” UI in a dashboard (original/current/history + reset).
- “Reset All” for emergency recovery.

### 6) Repeatable CI/QA

**Problem:** Play Mode tests may depend on model/network.

**Simplify:**

- For CI: the no-symbol `core` configuration or a stub profile, plus mandatory Edit Mode runs for all four module
  combinations.
- For an “integration” branch: separate manual job with HTTP env and a time cap.
- For WebGL demo QA, build the exact demo-scene matrix into a fresh player and opt in to the
  external harness with `?coreai-external-driver=1`. The persistent
  `CoreAiChatExternalDriver` accepts
  `unityInstance.SendMessage('CoreAiChatExternalDriver', 'LoadScene', '<scene path or name>')` only
  for scenes present in that player. After every load, call `DumpUnsupportedShaders`; treat scenes
  omitted from the player as an evidence gap rather than inferring WebGL compatibility from Editor.
- The repository's `CoreAIG11WebGlBuild` entry point freezes its own ordered list of 17 first-party
  demo scenes (`FrozenScenePaths`) into its WebGL QA player, independent of the scenes enabled in the
  project Build Settings. Update that list and its scene regression whenever the published demo
  inventory changes.
- The external driver is absent without the opt-in flag, rejects empty or non-build scene names,
  survives scene changes without duplicating itself, and logs both requested and completed scene
  identity. This makes the browser harness reusable without exposing a shipping navigation API.

---

## 10. PR checklist

The canonical commit checklist and the CI job list are in [CONTRIBUTING.md](../../../CONTRIBUTING.md); this is the short
form for CoreAI code.

- **Edit Mode:** `CoreAI.Core.Tests` and `CoreAI.Tests` green (prompts, orchestration, tool policy, chat);
  `CoreAI.Mods.Tests` when Lua or mods change. CI runs the Edit Mode suite in four compile configurations — `core` (no
  optional symbols), `llm` (`COREAI_LLM`), `lua` (`COREAI_LUA`) and `full` (both) — so new LLM-dependent test files go
  under `#if COREAI_LLM` and Lua-dependent ones under `#if COREAI_LUA`.
- **Play Mode:** when changing `CoreAILifetimeScope`, scenes, `OpenAiChatLlmClient`, or Play Mode tests — run
  **`CoreAI.Tests.PlayMode.FastNoLlm`** (always quick; CI runs it with `COREAI_LLM`), then selectively
  **`CoreAI.Tests.PlayMode.LlmVerification`** / **`Scenarios`** where your change touches live LLMs or workflows.
- **Secrets:** do not commit API keys, `.env` with keys, or local model paths with personal data; for CI use environment
  variables (see [LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md)).
- **Changelog:** add an entry under `[Unreleased]` (or the release section) in
  **[../../CoreAI/CHANGELOG.md](../../CoreAI/CHANGELOG.md)** (core and mods) or **[../CHANGELOG.md](../CHANGELOG.md)**
  (Unity host).
- **Documentation:** update every doc the change makes stale in the same PR — if contracts or flow change (DGF §3 / DI),
  **DGF_SPEC** and this guide; otherwise the feature docs (root
  **README.md**, [DOCS_INDEX](DOCS_INDEX.md), [README_CHAT](../Runtime/Source/Features/Chat/README_CHAT.md), [QUICK_START](QUICK_START.md),
  etc.).
- **Release:** run `python tools/bump_version.py <version>` — it sets all seven `package.json` files and their internal
  `com.neoxider.*` pins, `McpServerInfo.Version`, the package-map line in `Docs/ROADMAP.md` and the footer of this guide
  in lockstep; `python tools/bump_version.py --check` verifies without writing. Never hand-edit one manifest. Full
  maintainer list: [RELEASE_CHECKLIST](../../../dev-docs/RELEASE_CHECKLIST.md).

---

## 11. Document versioning

Record major contract changes in **DGF_SPEC** (version in the header). **DEVELOPER_GUIDE** describes the current code
map; if it diverges from code, the repository wins — update the guide in the same PR.

**Version of this guide:** 7.63.1 (2026-12-02) — seven-package topology; independent library/feature log-prefix
controls; UI Toolkit UXML serialization via `[UxmlElement]` / `[UxmlAttribute]` (Unity 6000.0+, required by Unity 6.6);
independent positive `COREAI_LLM` / `COREAI_LUA` opt-ins; provider-only meaning of `COREAI_LLM`; opaque multi-user
persistence keys and enqueue-time scope snapshots for queue execution/cancellation; session-only persistence and current
chat lifecycle contracts. Historical feature notes remain in both package changelogs.
