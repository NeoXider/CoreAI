# Test Requirements — EditMode & PlayMode

This is the single source of truth for how `CoreAI` tests are written, in both EditMode and
PlayMode. Part A is shared philosophy that applies to every test. Part B and Part C add the
scope and operational rules specific to each mode.

---

# Part A — Principles (both modes)

## A1. Direction of dependency (non-negotiable)

**Production code does not adapt to tests. Tests assert the contract that production code
already owns.**

- A failing test means one of two things: the code violates its contract, or the test
  encodes the wrong contract. Resolve it by fixing the defect or fixing the test —
  never by weakening, widening, or special-casing production code so a test goes green.
- Do not add hooks, `internal` setters, virtual indirection, or test-only branches to the
  implementation purely to make it observable. If something cannot be tested without
  reshaping the implementation around the test, the design problem comes first; raise it
  rather than bending the test or the code.
- Do not relax an assertion to match buggy behavior. If the expected value changed because
  the *contract* changed, update the test and record the rationale in the nearest feature/test
  documentation or changelog. If it changed because the *code regressed*, fix the code.

## A2. Tests are fair diagnostics, not coached completions

- Prompts and fixtures describe the user/game goal in domain language. They must not dictate
  exact tool payloads, exact Lua bodies, exact response text, exact item names, or private
  expected values — unless the test is explicitly a parser, serializer, repair, or
  deterministic-extraction fixture.
- No post-failure coaching: do not tell the model which tool/arguments to use after it
  failed. A second turn is allowed only if it is a realistic user turn and the assertion
  still checks final runtime state.
- A tool-backed claim must be proven by a completed tool trace or resulting runtime state —
  never by prose, memory-only text, or a command-shaped final answer when the tool was
  actually skipped.
- Forced tool choice is allowed only for narrow mechanics tests whose subject *is* the bound
  tool execution path. Never use forced tool choice in tests whose subject is autonomous
  model tool selection.

## A3. What a valid test asserts

- Observable behavior through the public contract: state/trace changes, returned values,
  error codes, emitted events/commands, structured-output shape, non-empty UI output.
- Stable invariants and boundaries rather than incidental constants.
- For real model text, assert semantic content, not exact phrasing. Exact-string and
  exact-argument expectations are allowed **only** when the serialization/format/parse
  contract is itself the system under test.

## A4. Forbidden — "dumb" tests

A test that cannot fail for a real defect is noise. Do not write or keep:

- **Tautologies / framework tests.** Asserting that `AddComponent` returns non-null, that a
  constructor assigns what you passed, that NUnit/Unity itself works, or that a mock returns
  what you configured.
- **Private-member reflection probes.** Do not reach into private methods/fields with
  reflection to "smoke test" them. Test behavior through the public surface that exercises
  that member. If a private method has no public-observable effect, it needs no test (or the
  surface is wrong — see A1). *Exception:* Unity lifecycle messages (`Update`, `Start`, …) are
  private by engine convention; invoking one via reflection is acceptable only when its
  documented failure mode (e.g. throwing under a given Active Input Handling config) is the
  contract under test — not to probe ordinary private helpers.
- **Assertion-free tests.** `DoesNotThrow` is legitimate only when throwing is the *documented failure mode under test*
  and the call path is meaningful. A method trivially
  incapable of throwing does not earn such a test.
- **Coached / answer-shaped fixtures.** See A2.
- **Brittle constant pinning.** Do not hard-pin incidental UI geometry, capacities, or timing
  constants with exact equality unless the exact value is the contract. Prefer
  bounds/invariants (e.g. `GreaterOrEqual` for a reserve width).
- **Restating the implementation.** A test that re-derives the result with the same logic as
  the code under test proves nothing. Assert the intended outcome independently.

## A5. Determinism, isolation, assertion quality

- No machine-state filesystem dependence, wall-clock timing, or unseeded randomness.
- Never touch the developer's saves. Every run redirects `CoreAiStorageRoot` to a fresh
  `%TEMP%/cai-ts-<id>` directory (`CoreAiTestStorageRootRunCallback`) and deletes it afterwards, so default
  stores and scene scopes built by a test land there. Never build a path from
  `Application.persistentDataPath` in a test; use `CoreAiStorageRoot.Combine(...)` or your own temporary
  directory (`CoreAiStorageRootEditModeTests` fails otherwise).
- Each test sets up and tears down its own state; tests pass in any order and in isolation.
  Clean up `GameObject`s and global/static state in `TearDown`.
- One behavior per test; the name states behavior + expected outcome. Every assertion carries
  a message naming the contract it guards. Prefer the narrowest assertion that still fails on
  a real regression.

## A6. When a test breaks

1. Decide whether the **contract** changed or the **code regressed**.
2. Contract changed → update the test to the new contract and document the rationale near the
   affected test, feature documentation, or changelog.
3. Code regressed → fix the code. Do not edit the test to accept the regression.
4. Test was wrong/dumb (A4) → delete or rewrite it against the real contract. Do not keep a
   green test that cannot fail.

## A7. Structure and readability

- Follow **Arrange–Act–Assert**: set up state, perform one action, then assert. The action
  under test is a single, obvious call.
- **No control flow in tests.** No `if`/`switch`/loops that hide or skip assertions, no
  `try/catch` that swallows the failure, no asserts that only run on some branches. If a test
  needs a loop, every iteration must assert and the failure must name the iteration.
- No production logic re-implemented in the test to compute the "expected" value (see A4).
- **Naming:** `Method_Condition_ExpectedOutcome`. The name alone tells a reader what broke
  when it goes red.
- Keep shared setup in `SetUp`/builders, but never hide an assertion or the act-step inside a
  helper — the body of each test must show what it verifies.

## A8. Stability — zero tolerance for flakiness

- A test must pass deterministically on every run and in any order. A test that passes
  ~sometimes~ is a failing test until fixed or quarantined.
- **No `Thread.Sleep` / arbitrary frame waits to "let things settle."** Wait on a real
  signal: poll a condition with a bounded timeout, await the actual task, or use the
  provided await helpers (`PlayModeTestAwait`). Time-based sleeps mask races and rot under
  load.
- **No retry-to-green.** Do not wrap a test in retries to paper over nondeterminism; find the
  race. (Live-model stochasticity is handled by asserting semantics/state per A2–A3, not by
  retrying.)
- **Determinism inputs:** inject the clock instead of `DateTime.Now`; use a fixed seed for
  any randomness; pin `CultureInfo`/locale where formatting matters. Never depend on machine
  timezone, CWD, env vars (beyond the documented backend switches), or file ordering.
- **Reset global/static state.** DI containers, MessagePipe/global pipes, singletons, static
  caches, and LLM teardown must be reset per test/fixture so no suite leaks state into the
  next (cf. the marshaler cross-suite state-leakage guard in Part C).

## A9. Coverage that matters

- **Test the failure paths, not only the happy path.** Stability is proven by behavior under
  invalid input, empty/null, boundary values, cancellation, timeouts, and error codes — not
  by one green sunny-day case. A feature is not "covered" until its documented failure modes
  are asserted.
- **Honor cancellation.** Async paths that accept a `CancellationToken` need a test proving
  cancellation actually stops work and surfaces correctly.
- **No redundant tests.** Two tests that exercise the same path through the code add
  maintenance cost without new signal — fold them. Coverage is measured in distinct behaviors
  and contracts, not in line count or test count.
- **Use realistic fixtures.** Test data should resemble real domain inputs; trivially-minimal
  data that can't trigger the bug class under test is not coverage.

## A10. Test doubles — mock only at real boundaries

- Stub/fake only true external boundaries (the model/HTTP backend, network, filesystem,
  clock). Never mock the system under test or the pure logic you are verifying.
- **Do not assert mock-interaction alone.** "The mock was called" is not a result. Assert the
  observable effect (state, emitted command, returned value). Interaction verification is
  acceptable only when the call to a boundary *is* the contract (e.g. "the request was sent
  with this serialized body").
- Prefer hand-written fakes that behave like the real collaborator over deep mock setups that
  encode the implementation's call sequence — the latter break on harmless refactors (A1).

## A11. Skips, dead tests, and hygiene

- Every `[Ignore]`/`[Explicit]`/disabled test carries a one-line reason and, for `[Ignore]`,
  a tracking note. A skip without justification is treated as a failing test.
- **No commented-out test bodies and no long-term `[Ignore]`.** A test that has been disabled
  long enough to rot should be fixed or deleted, not left as dead weight.
- No leftover `Debug.Log`/console spam in passing tests; diagnostics belong in assertion
  messages or are removed.

---

# Part B — EditMode

The fast, deterministic contract gate. Runs without entering Play mode, without loading a
model, without real I/O.

EditMode assemblies (all Editor-only, gated by `UNITY_INCLUDE_TESTS`):

| Folder                                                 | Assembly                                           |
|--------------------------------------------------------|----------------------------------------------------|
| `Assets/CoreAiUnity/Tests/` (`EditMode/` and the root) | `CoreAI.Tests`                                     |
| `Assets/CoreAI/Tests/EditMode/`                        | `CoreAI.Core.Tests`                                |
| `Assets/CoreAIMods/Tests/` (`EditMode/`)               | `CoreAI.Mods.Tests`                                |
| `Assets/CoreAIMcp/Tests/EditMode/`                     | `CoreAI.Mcp.Tests`                                 |
| `Assets/CoreAIMirror/Tests/EditMode/`                  | `CoreAI.Net.Mirror.Tests` (also requires `MIRROR`) |
| `Assets/_exampleGame/Tests/EditMode/`                  | `CoreAI.ExampleGame.Tests`                         |

## B1. Scope

EditMode is for deterministic, synchronous contracts:

- Parsers, serializers, validators, sanitizers, repair/extraction logic.
- Pure domain rules, state transitions, policy decisions, routing, budgeting.
- Request/prompt composition and configuration resolution.
- `!isPlaying` inline paths (e.g. the async marshaler editor-context branch —
  `UnityMainThreadLlmAsyncMarshalerEditModeTests`).

EditMode is **not** for live-model output, stochastic behavior, frame loops, coroutines,
physics, real timing, or anything requiring `isPlaying`.

## B2. Performance and targeting

- The mandatory full EditMode suite is a quick, high-signal smoke gate. Keep fixtures fast and
  avoid broad timeouts.
- Narrower/slower/exploratory checks must be `[Explicit]` targeted tests with a stated reason,
  not hidden full-suite gates.
- Keep deterministic exact-string fixtures here (or in stubbed PlayMode), never in live-model
  verification.

---

## B3. WebGL: is durable storage armed

The JavaScript boundary check runs without Unity:

```sh
node Assets/CoreAiUnity/Tests/Node~/persist_fs_jslib_test.js
```

The test loads the real `CoreAiPersistFs.jslib`; only the Emscripten `Module` object is a stand-in.
CoreAI no longer drives `FS.syncfs` by hand — Unity 6.3 deprecated that path and its completion
callback never fired, so the whole manual queue, its acknowledgements, cancellation and cap are
deleted, not disabled. The jslib exports one function, and the test covers exactly it:
`CoreAi_PersistFsAutoSyncEnabled` reads the mount Unity created (`Module.__unityIdbfsMount`, whose
`opts.autoPersist` is the flag the engine acts on), falls back to the raw
`Module.autoSyncPersistentDataPath` only when a host replaced that mount, and answers "not armed"
instead of throwing when the module is missing or hostile. The test also fails when a jslib export
has no C# `[DllImport]` or a C# import has no export — a WebGL build is a costly place to discover it.

`CoreAiWebGlPersistence.Sync()` / `SyncAsync()` return that same answer and wait for nothing: `true`
means the completed write has been handed to the engine's automatic persistence, `false` means the
page never armed it and the write dies with the tab. Neither claims an IndexedDB transaction has
committed — Unity exposes no signal for that. A build cannot ship without the flag:
`CoreAIWebGlPersistentDataSyncBuildGuard` fails the WebGL build whose web template does not set
`config.autoSyncPersistentDataPath = true`.

# Part C — PlayMode

The CoreAI PlayMode assemblies live under `Assets/CoreAiUnity/Tests/PlayMode/`; the Mods, MCP
and Benchmark packages ship their own. Filter by **Assembly** in the Test Runner to run suites
separately.

## C1. Layout

| Folder                                     | Assembly                                | Purpose                                                                                                                                                                                                                                                                                     |
|--------------------------------------------|-----------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `FastNoLlm/`                               | `CoreAI.Tests.PlayMode.FastNoLlm`       | Fast checks with **stub** LLMs / orchestrator-only — no model load, CI smoke. Includes `UnityMainThreadLlmAsyncMarshalerPlayModeTests` (`isPlaying`: `SwitchToThreadPool`, then marshaler restores the main `ManagedThreadId`); its EditMode companion covers the `!isPlaying` inline path. |
| `LlmVerification/`                         | `CoreAI.Tests.PlayMode.LlmVerification` | Narrow **live-model** probes (streaming, HTTP, memory, pipelines, tooling). `Assert.Ignore` when no backend is configured.                                                                                                                                                                  |
| `Scenarios/`                               | `CoreAI.Tests.PlayMode.Scenarios`       | Longer **game-style flows** (multi-agent crafting, merchants, deterministic craft memory). Requires LLM/env per test docs.                                                                                                                                                                  |
| `Assets/CoreAIMods/Tests/PlayMode/RbxApi/` | `CoreAI.Mods.PlayModeTests`             | Runtime world and mod integration checks.                                                                                                                                                                                                                                                   |
| `Assets/CoreAIMcp/Tests/PlayMode/`         | `CoreAI.Mcp.PlayModeTests`              | MCP runtime integration checks.                                                                                                                                                                                                                                                             |
| `Assets/CoreAIBenchmark/Tests/PlayMode/`   | `CoreAI.Benchmark.Tests`                | Benchmark harness checks and the explicit live game-creation benchmark.                                                                                                                                                                                                                     |

Support DLLs: `Shared/` (`CoreAI.Tests.PlayMode.Shared`), `LlmInfra/`
(`CoreAI.Tests.PlayMode.LlmInfra` — `SharedLlmUnity`, `PlayModeProductionLikeLlmFactory`,
`TestAgentSetup`, global LLM teardown). `LlmInfra` also contains configuration and routing tests.

The Test Runner only lists tests compiled for the **active build target**. The WebGL target excludes
fixtures guarded by `!UNITY_WEBGL`, including most live LLM verification and benchmark tests.
Run the PlayMode inventory on both WebGL and Standalone after each target finishes compiling to
cover both sets. Include `[Explicit]` tests for an exhaustive run; report runtime `Assert.Ignore`
results separately from passes. Editor runs do not cover tests guarded by `!UNITY_EDITOR`, which
require a player test run.

## C2. Full-suite discipline

- Keep the mandatory full PlayMode suite focused on **one strongest representative live-model
  path per behavior**. Long stochastic duplicates, narrow regression variants, and expensive
  exploratory probes are `[Explicit]` targeted tests with a clear reason — not hidden
  full-suite gates.
- All shared integrity rules in Part A (especially A2 — no coaching, prove tool traces) apply
  with full force here, because live models are involved.

## C3. Timeouts

- **120s** for medium single-turn live-model prompts; **240s** for complex
  tool/SkillSet/crafting/Lua/multi-agent turns.
- Do not exceed **600s** for a single wait without documenting the failure mode. A timeout means
  inspect prompt, tool schema, routing, cancellation, reasoning mode, and mechanics **before** raising
  limits. A test's `[Timeout]` is the sum of its sequential waits plus setup, so multi-turn tests go
  above 600s; each such constant carries a `// WHY:` with the arithmetic.
- A `[UnityTest]` without `[Timeout]` is aborted by the Unity Test Framework at **180s**, and the
  framework clock includes `[UnitySetUp]`. An abort does not cancel a `using` source inside the
  coroutine, so the request would otherwise run into the next test. Live fixtures therefore use
  `LiveTestRequestScope` (`Shared/PlayModeTestAwait.cs`): a `const` `[Timeout]` covering every wait,
  the scope created first in `[UnitySetUp]` (or the test body) from that constant, cancellation sources
  from `CreateCancellation()`, every wait through `Cap(...)` with its source, request tasks registered
  with `Track(...)`, and `yield return CancelAllAndDrain()` first in `[UnityTearDown]` so the cancelled
  turn unwinds (bounded, 5s) before the client or handle is disposed. Cancellation is client-side; a
  serial provider bridge may still finish the abandoned turn.
- On a `[Timeout]` abort the framework stops driving the test coroutine and never disposes it, so no
  `finally` or `using` in a test body runs. Everything a request uses or the test changes process-wide
  — the production-like handle, `TestAgentSetup`, settings assets, harness setups, camera rigs, tool-call
  or diagnostics subscriptions, a `LifetimeScope.Enqueue` installer, `CoreAISettingsAsset.SetInstance`
  and `COREAI_TEST_*` variables — goes into a field right after it is created or changed and is
  released or restored in `[UnityTearDown]`, after the drain. Never dispose it in the body.
- A model load is not capped: `EnsureLlmUnityModelReady` waits up to 120s, while `TestAgentSetup.Initialize`
  and `SharedLlmUnity.EnsureInitialized` allow up to 600s for a cold GGUF load (300s when another test is
  already loading). A `[Timeout]` WHY states the request budget and what is left for setup; `Cap(...)`
  protects the request when a load takes longer.
- `FastNoLlm/LiveTestRequestScopePlayModeTests` pins this machinery without a backend: `Cap` never
  exceeds the budget and never goes negative, the drain cancels and waits for tracked requests (and stops
  with a warning at its bound for one that ignores cancellation), sources are disposed, `CancelAll` is
  idempotent, and the shared `InFlightMeter` counts concurrent and sequential completions and streams.
- Fixtures on this pattern: every live fixture in `LlmVerification` and `Scenarios` —
  `AgentMemoryOpenAiApiPlayModeTests`, `AgentMemoryWithRealModelPlayModeTests`, `AiAttachmentLivePlayModeTests`,
  `AiOrchestratorBuiltInRolesProductionLlmPlayModeTests` (through the shared role harness),
  `AllToolCallsPlayModeTests`, `ChatSpeedDirectVsAgentPlayModeTests`,
  `MerchantWithToolCallingPlayModeTests` (`ChatWithToolCallingPlayModeTests.cs`), `CompatibilityToolPlayModeTests`,
  `CoreAiChatDemoRealModelWebGlPlayModeTests`, `CoreAiChatServiceIntegrationPlayModeTests`,
  `CreatorAndLuaCastleBuildLivePlayModeTests`, `CustomAgentsPlayModeTests`, `FullPipelineResiliencePlayModeTests`,
  `MeaiLlmClientPlayModeTests`, `MixedBackendParallelAgentsPlayModeTests`, `ParallelHttpAgentsPlayModeTests`,
  `MultiToolChainPlayModeTests`, `AgentLuaModsLivePlayModeTests`, `RbxCastleMaterialsShowcaseLivePlayModeTests`,
  `RuntimeBackendSwitchLivePlayModeTests` and `PromptCacheLivePlayModeTests` (both in
  `RuntimeBackendSwitchLivePlayModeTests.cs`), `SkillSetReadSkillVerificationPlayModeTests`,
  `SkillSetRealToolCallingPlayModeTests`, `SkillSetToolDiscoveryPlayModeTests`, `SmartChatAndAINpcPlayModeTests`,
  `StreamingPlayModeTests`, `StreamingToolCallingPlayModeTests`, `TokensPerSecondPlayModeTests`,
  `UniversalAgentLiveChecklistPlayModeTests` (the Agent's [Explicit] live checklist),
  `ToolNameRepairPlayModeTests`, `WorldCommandPlayModeTests`, `CraftingMemoryViaLlmUnityPlayModeTests`,
  `CraftingMemoryViaOpenAiPlayModeTests`, `MultiAgentCraftingWorkflowPlayModeTests`, `FullPipelineE2EPlayModeTests`,
  and `MerchantBehaviorChatWithToolsPlayModeTests`. The scripted-client test
  `UnknownTool_RemainsVisible_AndDoesNotExecute` in `ToolNameRepairPlayModeTests` sends no live request but
  uses the scope like its neighbours. Not on it because they send no live request:
  `TestAgentSetupHttpRoutingPlayModeTests` (loopback fake server; it still restores the settings instance and
  `COREAI_TEST_*` variables in `[UnityTearDown]`), `ChatHistoryPlayModeTests` (stub client), and the Rbx
  renders `RbxAllMaterialsSheetPlayModeTests`, `RbxMaterialVariantRenderPlayModeTests` and
  `RbxCastleShowcaseScreenshotPlayModeTests` (local Lua only). In `CoreAiChatDemoRealModelWebGlPlayModeTests`
  the chat panel owns its turns (its submit API takes no token), so those waits — including both Stop-settle
  waits, which keep a 5s floor — are capped but the turns are stopped through the panel's own Stop path in
  teardown, not by the scope. The `CoreAIBenchmark` fixtures are not converted.

## C4. Backends and running

`PlayModeProductionLikeLlmFactory` uses an explicit test preference first, then the
`CoreAISettingsAsset` backend type; only when no settings asset is loaded does it read
`COREAI_PLAYMODE_LLM_BACKEND`:

- `auto` or empty → tries LLMUnity, then HTTP.
- `llmunity` / `llm_unity` / `local` / `gguf` → local GGUF model only.
- `http` / `openai` / `openai_http` / `openai-http` → OpenAI-compatible API only (e.g. OpenRouter or
  LM Studio); configure `COREAI_TEST_BASE_URL` (usually ending in `/v1`) and `COREAI_TEST_MODEL`.
- `offline` / `no_llm` / `stub` → the offline stub client.

With a settings asset whose backend type is **Auto**, its **Auto Priority** decides whether HTTP or
LLMUnity is tried first. When neither resolves, `TryCreate` returns an ignore reason unless the caller
passes `allowOfflineFallback: true`.

For the HTTP backend, set `COREAI_TEST_BASE_URL`, `COREAI_TEST_MODEL`, and
`COREAI_TEST_API_KEY` when required. `TestAgentSetup` ignores `COREAI_PLAYMODE_LLM_BACKEND` and switches
on the settings asset's backend type alone, so select HTTP there (or install a settings instance with
`CoreAISettingsAsset.SetInstance`, as `TestAgentSetupHttpRoutingPlayModeTests` does).
See [Running the LIVE PlayMode test suite](../Docs/RUNNING_LIVE_TESTS.md) for the
configuration precedence and gitignored local config file. Environment variables must be set
in the Unity Editor process; changing them in a shell after the Editor starts does not update
that process. Run via Unity Test Runner → PlayMode, filtered by assembly when narrowing a run.

Two explicit editor-side checks run only when selected by name: `MiniRpgMovementInputPlayModeTests`
(walks the MiniRpg player through the scene's controller with a virtual Input System keyboard) and
`ProceduralMaterialsCapturePlayModeTests` (renders every showcase view and material to PNG; set
`COREAI_VISUAL_CAPTURE_DIR` to an absolute output directory). They automate what can be automated; physical
input, window focus and aesthetic acceptance still need a person.

---

## References

- [ARCHITECTURE.md § Test Integrity Rule](../Docs/ARCHITECTURE.md#test-integrity-rule) — global rule (mirrors Part A).
- [TESTING_TOOL_CALLING.md](../Docs/TESTING_TOOL_CALLING.md) — which tests cover tool calling.
- [RUNNING_LIVE_TESTS.md](../Docs/RUNNING_LIVE_TESTS.md) — live-suite configuration.
- [CraftingMemory_README.md](PlayMode/Scenarios/CraftingMemory_README.md),
  [Complex/README.md](PlayMode/Scenarios/Complex/README.md) — scenario-specific docs.
