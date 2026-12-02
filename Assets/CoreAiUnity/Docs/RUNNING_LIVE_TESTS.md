# Running the LIVE PlayMode test suite

The "live" PlayMode tests (under `Assets/CoreAiUnity/Tests/PlayMode/`) exercise the real LLM
pipeline against a running, **OpenAI-compatible** provider. They are designed to point at *any*
such provider — OpenAI, OpenRouter, LM Studio, Ollama, vLLM, a self-hosted gateway, etc. — from a
single configuration surface.

When the suite is not configured, the live tests `Assert.Ignore(...)` with a message that tells you
exactly which environment variable or file to set, so unconfigured runs stay green and skip cleanly.
The LLM clients are compiled only with the `COREAI_LLM` scripting define ([OPTIONAL_MODULES.md](OPTIONAL_MODULES.md)).
Without it many live fixtures are not compiled at all, and the HTTP path of
`PlayModeProductionLikeLlmFactory` reports `COREAI_LLM is not set: HTTP LLM clients are excluded from the build.`

Long-running CLI bridges can serialize requests and delay HTTP response headers. If a live run is
aborted, clear or restart that bridge before repeating a test; otherwise an earlier provider turn can
occupy the next test's deadline. Live fixtures cancel their own requests when a wait times out, when a
memory step has already reached its outcome, and in `[UnityTearDown]` when the Unity Test Framework
aborts the test at its `[Timeout]` (`LiveTestRequestScope` in `Shared/PlayModeTestAwait.cs` owns those
cancellation sources, caps every wait to the time left in the test's budget, and lets the cancelled turn
unwind for up to 5 s before the client is disposed). An abort never runs a `finally` or `using` in the test
body, so the fixtures keep their handles, settings and subscriptions in fields and release them in
`[UnityTearDown]` after that drain. Every live fixture in `LlmVerification` and
`Scenarios` uses it; the fixture list is in [Tests/README.md § C3](../Tests/README.md#c3-timeouts), and the
`CoreAIBenchmark` fixtures are not converted. This is client-side
cancellation only: it stops this process's request, but a serial bridge may still finish the abandoned
turn before it serves the next one. A transport timeout is a provider availability result, not evidence
that the model answered incorrectly.

---

## The one place to configure everything

Base URL, API key, model, streaming/native-tools toggles, and optional provider-specific request-body fields
are resolved by `PlayModeOpenAiTestConfig` and consumed by
`PlayModeProductionLikeLlmFactory.TryCreate(...)` for the OpenAI-compatible HTTP path.

### Resolution precedence (highest wins, field by field)

1. **Environment variables** (`COREAI_TEST_*`) — best for CI and shell-driven runs.
2. **The project's `CoreAISettingsAsset`** (`Assets/Resources/CoreAISettings`) — when it drives an HTTP
   backend with a model, its base URL and model are what the live suite uses. Pick the model in the
   asset, press Run in the Test Runner, and the tests talk to that model; nothing else to set up.
3. **Gitignored local config file** — `coreai-live-tests.local.json` at the project root: the API key,
   streaming / native-tools toggles and provider body fields, plus base URL and model when the asset
   does not provide them (offline or local-model asset).
4. Hard-coded LM Studio fallbacks, only with the explicit legacy opt-in
   `COREAI_OPENAI_TEST_USE_PROJECT_DEFAULTS=true`.

So **env overrides the asset, and the asset overrides the local file for base URL and model.** Each field
is resolved independently. Keep the key in the local file. To run a live sweep against a different
provider in the open Editor, set both `COREAI_TEST_BASE_URL` and `COREAI_TEST_MODEL` in that process;
the local file alone cannot replace an already configured HTTP asset.

> **Security — never commit API keys to the Resources asset.** The `CoreAISettingsAsset` under a
> `Resources/` folder is packed into every player build, and the key string is trivially recoverable
> from the shipped bundle. Keep keys in the **gitignored local config** (`coreai-live-tests.local.json`)
> or a `COREAI_TEST_*` environment variable, and inject the production key at runtime from a secure
> source — not from the committed asset. A build-time guard (`CoreAIResourcesApiKeyBuildGuard`) **fails
> the build** if a Resources `CoreAISettingsAsset` has a non-empty `apiKey`/`secondaryApiKey`.

---

## Option A — environment variables

| Variable                      | Meaning                                               | Default |
|-------------------------------|-------------------------------------------------------|---------|
| `COREAI_TEST_BASE_URL`        | OpenAI-compatible base URL (no trailing slash)        | —       |
| `COREAI_TEST_API_KEY`         | Bearer token (may be empty for keyless local servers) | `""`    |
| `COREAI_TEST_MODEL`           | Model id                                              | —       |
| `COREAI_TEST_STREAMING`       | `true` / `false`                                      | `true`  |
| `COREAI_TEST_NATIVE_TOOLS`    | `true` / `false` (native function calling)            | `true`  |
| `COREAI_TEST_EXTRA_BODY_JSON` | Safe provider fields as one JSON object               | `""`    |
| `COREAI_TEST_PROMPT_CACHE`    | Explicitly enable the paid prompt-cache live probe    | `false` |

Booleans accept `true/false`, `1/0`, `yes/no`, `on/off`, `enabled/disabled` (case-insensitive).

Legacy aliases are still honored: `COREAI_OPENAI_TEST_BASE`, `COREAI_OPENAI_TEST_MODEL`,
`COREAI_OPENAI_TEST_API_KEY`.

### Copy-paste example (OpenRouter, bash)

```bash
export COREAI_TEST_BASE_URL="https://openrouter.ai/api/v1"
export COREAI_TEST_API_KEY="sk-or-...your-key..."
export COREAI_TEST_MODEL="openai/gpt-4o-mini"
export COREAI_TEST_STREAMING=true
export COREAI_TEST_NATIVE_TOOLS=true
export COREAI_TEST_EXTRA_BODY_JSON='{"session_id":"coreai-teacher-v3","provider":{"order":["cloudflare/fp8"],"allow_fallbacks":false}}'
export COREAI_TEST_PROMPT_CACHE=true
# then run Unity PlayMode tests (Test Runner, or -runTests in batch mode)
```

### Copy-paste example (LM Studio, no key)

```bash
export COREAI_TEST_BASE_URL="http://localhost:1234/v1"
export COREAI_TEST_MODEL="qwen2.5-7b-instruct"
export COREAI_TEST_NATIVE_TOOLS=false   # many local models do tools better via the prompt contract
```

---

## Option B — gitignored local config file

Create `coreai-live-tests.local.json` at the **project root** (the folder that contains `Assets/`).
This path is already in `.gitignore`, so a real API key never gets committed.

```json
{
  "baseUrl": "https://openrouter.ai/api/v1",
  "apiKey": "sk-or-...your-key...",
  "model": "openai/gpt-4o-mini",
  "streaming": true,
  "nativeTools": true,
  "extraBody": {
    "session_id": "coreai-teacher-v3",
    "provider": {
      "order": ["cloudflare/fp8"],
      "allow_fallbacks": false
    }
  }
}
```

Keys are matched exactly; each field accepts a camelCase, PascalCase and (where it has one) snake_case
spelling: `baseUrl` / `BaseUrl` / `base_url`, `apiKey` / `ApiKey` / `api_key`, `model` / `Model`,
`streaming` / `Streaming`, `nativeTools` / `NativeTools` / `native_tools`, `extraBody` / `ExtraBody` /
`extra_body`. JSON comments are allowed. You can also point at a file in a custom location with
`COREAI_TEST_CONFIG=/abs/path/to/config.json`.

`extraBody` goes through the same safe API as production code: the root must be an object; duplicate properties and
CoreAI-owned keys (`messages`, `model`, `stream`, `tools`, …) are rejected before the request. Values and the API key
are not
printed on error. For backward compatibility the file also accepts a string `extraBodyJson`, but after
parsing it applies each top-level key through the safe setter.

`session_id` must be an opaque app/agent-cohort id — never a `studentId`, email, login, student
GUID, or other PII. The example above also pins OpenRouter to a single endpoint for a reproducible
measurement. `allow_fallbacks: false` disables failover: do not carry the pin into production without a separate
availability decision.
If throughput requires sharding, use a small fixed set of cohort ids, not one id
per student.

### Paid prompt cache probe

`PromptCacheLivePlayModeTests.ThreeDifferentStudentTails_ReuseStableRolePrefix_ByThirdRequest` does not run
in regular CI. It needs a fully configured HTTP endpoint and an explicit
`COREAI_TEST_PROMPT_CACHE=true`. The test makes exactly three requests with output cap 256 and a 90-second timeout,
keeps
the long real role/tool `SystemPrompt` byte-identical, changes only the synthetic student tail, and waits a short
bounded pause between requests. By the third request the provider must return `CacheReadTokens > 0`; if it
exposes cache writes, they are printed too. A failure reports the endpoint host, configured/served model,
prompt/completion/cache-read/cache-write for each attempt, but not the key or the provider body.

This green proves only the selected model/endpoint pair. Repeat the probe for every production route. Without
an exact pin, OpenRouter may warm several physical caches; that is correct router behavior, not
a per-student CoreAI cache.

---

## Per-test model override (e.g. vision models)

`PlayModeProductionLikeLlmFactory.TryCreate(...)` has an overload that takes a `modelOverride`
string. When provided, it wins over every other model source — useful for a single vision test that
needs a vision-capable model while the rest of the suite uses the default:

```csharp
PlayModeProductionLikeLlmFactory.TryCreate(
    explicitPreference: null,
    openAiTemperature: 0.2f,
    openAiTimeoutSeconds: 120,
    modelOverride: "openai/gpt-4o",     // vision-capable
    out PlayModeProductionLikeLlmHandle handle,
    out string ignoreReason);
```

The override is honored by the resolved HTTP test configuration. When the project asset already
specifies an HTTP endpoint, a local file cannot retarget that endpoint; use `COREAI_TEST_BASE_URL`
and `COREAI_TEST_MODEL` for a different provider.

---

## The universal agent's live checklist

`CoreAI.Tests.PlayMode.UniversalAgentLiveChecklistPlayModeTests`
(`Assets/CoreAiUnity/Tests/PlayMode/LlmVerification/`, `[Explicit]`, category `LiveLlm`, needs `COREAI_LLM`) runs the
production Agent (its prompt, the Lua runtime, the Rbx world and the skills) against one OpenAI-compatible endpoint.
Set `COREAI_TEST_BASE_URL` and `COREAI_TEST_MODEL`; a LAN server needs no key, a hosted one reads
`COREAI_TEST_API_KEY`. The cases:

| Case | Passes when |
|---|---|
| plain question | it answers 42 and calls no tool |
| small Lua build | an `execute_lua` or `manage_mods` call succeeds |
| skill read | it calls `read_skill` |
| delegated task | the lead answers while the sub-agent copy works, and the copy finishes |
| background job | a background `wait` job finishes after the answer |

It prints one Markdown row per case (result, tool calls, tokens, seconds) and fails when a case fails. One command
(PowerShell, one line):

```powershell
& "<Unity.exe>" -batchmode -projectPath D:/Git/CoreAI -runTests -testPlatform PlayMode -testFilter "CoreAI.Tests.PlayMode.UniversalAgentLiveChecklistPlayModeTests" -testResults D:/Git/CoreAI/artifacts/live-agent-checklist.xml -logFile D:/Git/CoreAI/artifacts/live-agent-checklist.log
```

---

## What you see when it is NOT configured

Live tests skip with a clear, actionable reason:

> LIVE PlayMode suite is not configured (missing base URL and model). Point it at an
> OpenAI-compatible provider by setting env vars COREAI_TEST_BASE_URL + COREAI_TEST_MODEL
> (and COREAI_TEST_API_KEY if the provider needs a key), or create a gitignored
> 'coreai-live-tests.local.json' at the project root (see
> Assets/CoreAiUnity/Docs/RUNNING_LIVE_TESTS.md). Optional fields: COREAI_TEST_STREAMING,
> COREAI_TEST_NATIVE_TOOLS, COREAI_TEST_EXTRA_BODY_JSON. Or select an HTTP backend with a model in the
> project's CoreAISettings asset (Resources/CoreAISettings): the live suite follows that asset's base URL
> and model.

Under an **Auto** backend with neither HTTP nor LLMUnity available the reason reads
`No live LLM backend resolved for Auto/FromSettings (HTTP and LLMUnity both unavailable). …` instead.

---

## Notes

- The factory builds a throwaway HTTP settings object per test and disposes it on handle `Dispose()`,
  so it never mutates the project's `CoreAISettingsAsset`.
- `MeaiLlmClientPlayModeTests` and the tool-name repair probes build their HTTP client straight from
  this surface, so an HTTP model selected with `COREAI_TEST_MODEL` is exercised even when the project
  asset points to a local backend. `TestAgentSetup` resolves the same endpoint only when the asset's
  backend type leads it to HTTP (`OpenAiHttp`, or `Auto` falling through to HTTP).
- `TwoHttpAgents_IndependentStores_RunConcurrently` (`ParallelHttpAgentsPlayModeTests`, which needs no
  LLMUnity) starts two real HTTP agent turns before awaiting either and gives each agent its own client,
  settings, and memory store. It asserts that each agent answered its own word (`alpha` / `beta`) without
  the other's, that each store holds only its own user turn and answer, and that both requests entered
  the `ILlmClient` boundary concurrently (a shared in-flight counter wrapped around both clients must peak
  at 2). The counter wraps `MeaiLlmClient` from outside, so it shows that nothing above the client
  serialized the turns; it cannot see inside MEAI or on the wire, and a serial provider may still process
  them one after the other. The mixed LLMUnity/HTTP test (`MixedBackendParallelAgentsPlayModeTests`) is
  separate and skips when the local GGUF host is unavailable.
- `Agent_BuildsCastle_ViaOptInClassicLuaWorldApi` verifies a host that explicitly enables
  the legacy `coreai_world_spawn` binding. It uses `prefab` and `name` as required by that API;
  the separate Roblox castle showcase covers the default `Instance.new('Part')` path.
- The orchestration role sweep is `Orchestrator_EachBuiltInRole_PublishesEnvelope_WithProductionLikeLlm_Auto`.
- The game-creation benchmark sends no temperature override by default, including the classic single-model run. JSON
  targets can explicitly set `temperature` (alias `temp`, number 0..2); omitted or `null` uses the provider/model
  default. Temperature is JSON-only, with no sixth compact field. The window's optional Temperature field is saved with
  each row; empty means provider default. Run metadata records `null` and Markdown shows `temperature provider default`
  when unset. Other live tests that explicitly pass a temperature retain that override.
- The game-creation benchmark accepts `COREAI_BENCHMARK_MAX_OUTPUT_TOKENS` as a per-call cap. Use it when an OpenRouter
  route reserves a large default output budget and returns `402`; keep the cap equal across models for score
  comparisons. G6 has one build attempt inside a 600-second budget (570 s of model time plus a 30 s capture/export
  reserve) and saves its model-authored scene even if the provider stops later.
- `COREAI_BENCHMARK_REASONING_EFFORT` (`none` / `low` / `medium` / `high` / `xhigh`) adds `reasoning_effort` to
  the body of the env/file HTTP client, so it affects every live test that resolves through this surface. It
  is not applied when the project settings asset drives the HTTP backend (a warning is logged instead).
- `COREAI_TEST_NATIVE_TOOLS=false` builds the HTTP client without native function calling: requests carry no
  `tools` / `tool_choice`, and the orchestrator uses the text/prompt tool contract instead — handy for local
  models with flaky native tool support.
- Backend selection (HTTP vs LLMUnity vs offline) is separate from this surface, which configures only
  the OpenAI-compatible HTTP path. `PlayModeProductionLikeLlmFactory` uses an explicit test preference
  first, then the `CoreAISettingsAsset` backend type, and reads `COREAI_PLAYMODE_LLM_BACKEND` only when no
  settings asset is loaded. `TestAgentSetup` reads the settings asset's backend type alone.
- `AgentLiveHarness` builds a real `RbxWorldHost`, so what a live run creates through the Rbx API
  becomes actual GameObjects. Tests that photograph the result (`RbxCastleMaterialsShowcase…`) frame the
  built geometry's bounds, so the hero shot works whatever footprint the model chooses.

---

## Picking a model for the building tests

The castle showcase asks for 40+ parts across eight sections, which is a long agentic run. Measured on
a development machine against LM Studio (timings from a logging proxy in front of the server):

| Model                                                                                                     | Result                                                                                                                      |
|-----------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------|
| `claude-sonnet-5` through a local CLI subscription bridge ([SUBSCRIPTION_BRIDGE](SUBSCRIPTION_BRIDGE.md)) | passes — 86 parts, 15 materials, all 5 shapes, ~11 turns                                                                    |
| `qwen_qwen3.5-2b`                                                                                         | fast (~27 s/turn) but too weak: Luau syntax errors, burns its error budget on exploration                                   |
| `ling-3.0-tiny`                                                                                           | native tool calls work, but 376–602 s per turn on the ~5k-token Agent prompt — it cannot finish inside any sane budget |
| `qwen3.8-27b-*`, `ornith-1.5-35b-a3b-*`                                                                   | fail to load in LM Studio (`LM Link peer_keepalive_timeout`, `Engine protocol startup was aborted`)                         |

If a run stalls with `Request timed out at the transport`, check the model's per-turn latency first: the
per-request budget is 600 s, and a small local model can spend all of it on one generation.
