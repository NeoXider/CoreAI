# Cloud Cost Budgeting for AI-Driven Games

**The question this page answers:** *when NPCs and agents talk through a paid API, what does a play session cost — and
how do I keep it bounded?*

This page is written for the designer/producer filling in a budget, not only for the programmer. It explains what a
"turn" costs in tokens, how to *measure* real usage with CoreAI, and which knobs *cap* spend.

Related docs: [MEAI_TOKENS_FACT_VS_ESTIMATE](../../CoreAI/Docs/MEAI_TOKENS_FACT_VS_ESTIMATE.md) (provider usage facts vs
client estimates), [LLM_ROUTING](../../CoreAI/Docs/LLM_ROUTING.md) (usage sinks, per-role routing, error
codes), [COREAI_SETTINGS.md](COREAI_SETTINGS.md) (all the caps referenced
below), [SHIPPING_PLAYER_MACHINES.md](SHIPPING_PLAYER_MACHINES.md) (choosing local vs cloud in the first place).

> **This page contains no provider prices.** Prices change monthly and differ per model, per region, and per
> input-vs-output token. Every cost formula below has a placeholder — plug in the current numbers from **your provider's
> pricing page** on the day you budget, and re-check before launch.

---

## 1. Anatomy of one NPC conversation turn

Every turn the model bills you for **everything it reads (input) plus everything it writes (output)**. A typical CoreAI
turn is assembled from:

```
INPUT (prompt) tokens
├── Shared system prefix                  (universal + stable role instructions)
├── Stable full role tool contract        (deterministic names + JSON schemas)
├── ## Conversation Summary               (frozen summary of the last compaction, if one ran)
├── Chat history since that summary       (append-only until the next compaction)
├── Request system instructions           (`AiTaskRequest.RequestSystemInstructions`, if set)
├── Canonical + pending student memory    (when role memory is enabled)
├── Current-turn tool availability        (allowlist / forced mode / required tool)
├── Runtime/world context                 (per-role context providers, if registered)
└── Current user message                  (what the player just said / task payload)

OUTPUT (completion) tokens
└── Model reply: visible text and/or tool calls (+ hidden reasoning tokens on some providers)
```

Two multipliers that surprise people:

- **History is re-sent every turn.** Turn 20 of a chat resends the (budgeted) tail of turns 1–19 as input. Input tokens
  dominate the bill for long conversations — this is why the history budget knobs in §3 matter.
- **Tool calls are roundtrips.** One player message can trigger several LLM calls (model → tool call → tool result →
  model → …, up to `Max Tool Call Roundtrips`). Each roundtrip re-sends the prompt and bills again.

The first two rows form a strict, byte-stable provider-cache prefix. Student memory, current slide/world state,
per-request instructions, and tool filtering never enter it. With a busy school deployment, one warmed role
prefix can therefore serve thousands of students; each request pays only for its smaller volatile tail (subject
to the provider's cache lifetime, routing, and minimum-prefix rules). Native request `Tools` remain filtered to
the current turn even though the shared textual role contract describes the role's complete tool set.

`AiTaskRequest.SystemPrompt` remains the migration-compatible base-role override and therefore changes the first
system message. Do not put student/turn data there when cache reuse matters; use
`RequestSystemInstructions`. On the current MEAI OpenAI-compatible transport, volatile orchestration system-tail
entries are serialized after the prefix as provider-safe `user` messages headed `System context update:`; the
current user payload still comes last.

### Cache scope and router reality

CoreAI does not create or address a per-student prompt cache. The reusable unit is the byte-identical prefix for
a stable agent/role prompt version and provider route. Student memory, history, limits, allowlists, and world
state remain ordinary volatile tail input. Provider/account isolation, minimum prefix length, TTL, and routing
still decide whether those shared leading bytes produce a physical cache hit.

With hundreds of agents and thousands of students, the number of potential cache entries grows with the number of
**unique stable
prefixes**, not with the number of students or C# object instances. One hundred instances of the `Teacher` role with
identical
universal/role/persona/tool bytes use the same cache-eligible prefix. One hundred genuinely different
persona prompts yield up to one hundred separate prefixes per actually selected endpoint. Student data,
progress, history, and lesson state must stay in the tail; otherwise each student creates a separate prefix.

- [OpenRouter prompt caching](https://openrouter.ai/docs/guides/best-practices/prompt-caching) uses sticky routing
  at account + model + conversation granularity. Without `session_id`, the conversation key is derived from the
  first system/developer message and first non-system message. Different student conversations can therefore
  warm the same stable prefix on several provider endpoints; do not assume one global physical cache. For
  deliberate sticky routing, set `session_id` through `SetProviderBodyParameter` to an opaque application/agent
  cohort such as `coreai-teacher-v3` — never `studentId`, email, login, student GUID, or other PII. A small fixed
  shard set (`coreai-teacher-v3-0` … `-3`) is acceptable only when you intentionally trade cache concentration
  for throughput. To measure one concrete OpenRouter endpoint, use
  `provider.order: ["cloudflare/fp8"]` together with `provider.allow_fallbacks: false`; remove that pin after the
  experiment if production failover is required.
- [DeepSeek context caching](https://api-docs.deepseek.com/guides/kv_cache) is automatic and matches complete
  prefixes from token zero; DeepSeek documents cache isolation between API users. Its optional
  [`user_id`](https://api-docs.deepseek.com/quick_start/rate_limit) adds another KV-cache/content-safety/scheduling
  isolation boundary. CoreAI does not set it: never send student id/PII there, and remember that a distinct opaque
  value per student intentionally prevents a shared provider cache. Leave it empty for account-wide role-prefix
  reuse, or choose an opaque tenant/cohort boundary only when that privacy/throughput trade-off is deliberate.
  CoreAI keeps the reusable prefix deterministic and does not attempt to manage provider cache entries.

**Live check:** `PromptCacheLivePlayModeTests` makes three time/output-bounded requests through a
production-like CoreAI pipeline with one long role/tool prefix and different synthetic student tails. The test
runs only with `COREAI_TEST_PROMPT_CACHE=true`, requires `CacheReadTokens > 0` no later than the third request
and prints provider/model/prompt/completion/cache-read/cache-write. Setup and the exact provider pin are described in
[`RUNNING_LIVE_TESTS.md`](RUNNING_LIVE_TESTS.md). This proves one configured route; still measure real hit rates
per endpoint/model, because byte-stability only proves eligibility.

The prefix cache does not isolate student state. `CoreAILifetimeScope` itself routes memory, flat chat,
structured transcript, and compacted conversation summary through scoped decorators with one canonical key.
Before container build, the host must assign the inspector `AgentMemoryScopeProviderBehaviour` component or call
`SetAgentMemoryScopeProvider(IAgentMemoryScopeProvider)` on the inactive scope GameObject. The provider returns
`AgentMemoryScope` with tenant/user/session/topic for the currently authorized student. `AgentMemoryScope.Empty`
preserves the legacy role-only key and is safe only for a single user, disabled, or deliberately shared memory.
The exact Unity API and the student-id example are given in [
`ARCHITECTURE.md`](ARCHITECTURE.md#runtime-context-and-memory-scope).
Never use this personal scope as the provider `session_id`: the OpenRouter routing cohort and local
history isolation serve different purposes.

### Worked example (illustrative numbers)

A merchant NPC with a persona prompt, a handful of tools, and a mid-conversation history:

| Component                                        | Tokens (example) |
|--------------------------------------------------|------------------|
| System prompt (prefix + persona)                 | ~600             |
| Tool definitions (2 skill meta-tools, see below) | ~360             |
| History summary + recent tail                    | ~400             |
| Player message                                   | ~140             |
| **Input total**                                  | **~1,500**       |
| **Output (reply)**                               | **~200**         |

So a rule-of-thumb planning unit: **~1.5k input + ~200 output per conversational turn**, ~1.7k total. A tool-using turn
with 2 roundtrips is roughly double the input. Your real numbers will differ — measure them (§2) and replace these.

### Skills keep tool overhead constant

Without Self-Service Skills, every tool's full JSON schema rides in *every*
request: [AGENT_BUILDER](../../CoreAI/Docs/AGENT_BUILDER.md#context-optimization-tips) estimates **50 tools across 10
skills ≈ ~4,000 tokens** of definitions. With skills, the model sees a lightweight catalog plus **2 constant
meta-tools** (`read_skill`, `call_skill_tool`) — **~360 tokens, a ~91% saving** — and loads full schemas only for the
skill it actually uses. If your agents carry more than a few tools, attaching them as skills is the single biggest
input-token lever you have. `call_skill_tool` checks the arguments before the skill tool runs: a missing, `null` or
mistyped argument is refused with the expected parameter list and a retry instruction, so a malformed call costs one
extra roundtrip instead of a failed side effect.

---

## 2. Measuring real usage in CoreAI

### Facts vs estimates

Per [MEAI_TOKENS_FACT_VS_ESTIMATE](../../CoreAI/Docs/MEAI_TOKENS_FACT_VS_ESTIMATE.md), there are two different "token
counts" in the stack:

- **Provider facts** — `prompt_tokens` / `completion_tokens` / `total_tokens` in the API response (streaming included:
  CoreAI sends `stream_options.include_usage` and surfaces the final usage chunk). **These are what you are billed for.
  Budget from these.**
- **Client estimates** — the pre-flight heuristic (`tokens ≈ chars/4`) used only to decide what fits in the context
  window. It under-counts Cyrillic/CJK and is *not* the provider tokenizer. Never bill-plan from estimates.

Note: when a backend returns no `usage` (common for streaming and for LLMUnity's local server) the `LLM <` log line
shows `tokens n/a` — local calls cost nothing per token anyway; only paid HTTP paths need accounting.

### Where usage lands

- **`[Llm]` log lines** — `LoggingLlmClientDecorator` logs per-request tokens and tok/s for OpenAI-compatible HTTP when
  the response includes `usage`. Cheapest way to sample real turn sizes during a playtest.
- **`LlmUsageRecord` / `ILlmUsageSink`** ([LLM_ROUTING](../../CoreAI/Docs/LLM_ROUTING.md)) — the portable accounting
  contract. Free CoreAI registers only a no-op `NullLlmUsageSink`: implement a small adapter to write usage where you
  want it (analytics, CSV, backend), or run `ServerManagedApi` and record usage on your backend, which sees every
  provider response anyway. CoreAiPro ships a backend `BackendUsageSink` adapter. `LlmUsageReported` is also published
  on MessagePipe for in-game listeners.
- **F10 token-budget overlay** — `CoreAiTokenBudgetOverlay` (IMGUI drop-in, toggle **F10**) and
  `CoreAiTokenBudgetUiView` (for your own Canvas) show live token usage, request-load/rate-limiter saturation, and a **$
  /session estimate** driven by two fields on `CoreAISettingsAsset`: **Input $ / 1K Tokens** and **Output $ / 1K
  Tokens** (Advanced Settings → **Debug** tab; `0` = show tokens only). Type your provider's current prices into those
  two fields and the overlay does session cost math for you during playtests.

### Practical measuring loop

1. Enter your provider's per-1K prices in the settings asset (Advanced Settings → Debug tab).
2. Play a representative 15–30 minute session with the F10 overlay on.
3. Note tokens/session and $/session; divide by turns taken to get *your* real tokens-per-turn.
4. Put those numbers into the worksheet in §4.

---

## 3. Capping spend

Ordered roughly by impact:

| Lever                                    | Where                                                                                                                                                                                                                                                                                                                                                                                                                                                      | Effect                                                                                                                                                                                                                                                                                                                                                                                                                          |
|------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Per-agent / global `MaxOutputTokens`** | `CoreAISettingsAsset` General settings — since 5.9.0 the global cap is an explicit override (**Override Max Output Tokens**) that is **OFF by default** (no `max_tokens` sent, provider decides); turn it on and set the field (default 262144 — effectively uncapped; never set a tight budget, reasoning models burn it on thinking) to cap globally, or override per agent `AgentBuilder.WithMaxOutputTokens`, per call `AiTaskRequest.MaxOutputTokens` | Hard-caps output tokens per request. Rule of thumb: do not cap at all, or cap at 262144 — tight budgets silently truncate reasoning models (thinking counts toward `max_tokens`) and look like model failures. Control cost with cheaper models and shorter prompts, not output caps.                                                                                                                                           |
| **Compaction**                           | `Automatic compaction`, compaction threshold, summary budget, compaction routing profile, `When compaction fails` (Advanced Settings → Memory tab); `/compact` on demand                                                                                                                                                                                                                                                                                   | Bounds the input-side history tail; older turns fold into a compact rolling summary instead of being re-sent verbatim forever.                                                                                                                                                                                                                                                                                                  |
| **Context Window setting**               | `CoreAISettingsAsset` General settings                                                                                                                                                                                                                                                                                                                                                                                                                     | Since 5.9.0 the client-side window is an explicit override (**Override Context Window**) that is **OFF by default** — budgeting is effectively unlimited (`UnlimitedContextWindowTokens`) and the provider enforces its real limit. Turn the override on and set the field (default 131072) to make the automatic history budget derive from a bounded window; set it to what the *feature* needs, not what the model supports. |
| **Skills instead of flat tool lists**    | `AgentBuilder.WithSkill(...)`                                                                                                                                                                                                                                                                                                                                                                                                                              | Constant ~2-meta-tool overhead regardless of tool count (§1).                                                                                                                                                                                                                                                                                                                                                                   |
| **Per-role routing to cheaper models**   | `LlmRoutingManifest` → `LlmRouteTable` ([LLM_ROUTING](../../CoreAI/Docs/LLM_ROUTING.md))                                                                                                                                                                                                                                                                                                                                                                   | Route `SmartChat` to your quality model, `Analyzer`/background roles to a cheap small model, prototyping roles to `LocalModel` (free), tests to `Offline`. Each profile carries its own mode, model alias, context window, and response cap.                                                                                                                                                                                    |
| **Tool-loop caps**                       | `maxToolCallRoundtrips` (default 0; serialized, not in the custom inspector — set it in code or per agent), **Tool Call Retries**, **Lua Repair Retries**                                                                                                                                                                                                                                                                                                 | Bounds the number of billed LLM calls a single player action can trigger. Note the built-in `Agent` (and the example `Creator`, once registered) default to unlimited roundtrips — set explicit caps for production cloud builds.                                                                                                                                                                                         |
| **Orchestrator mode (sub-agents)**       | `CoreAISettingsAsset.EnableOrchestratorMode` (on by default in a CoreAI scope), runtime `OrchestratorChatDriver.IsActive`, `OrchestratorModeOptions` budgets ([ORCHESTRATOR_MODE](ORCHESTRATOR_MODE.md))                                                                                                                                                                                                                                        | The chat Agent may hand a job to its `agent` sub-agent copy, which makes its own billed requests (about 2.7k tokens at its start). Turn the mode off or tighten its run and token window for a cloud build that must stay predictable.                                                                                                                                                                                          |
| **Rate limits**                          | Client side: chat service sliding-window rate limiter, `Max Concurrent` orchestrator tasks; server side: quotas/entitlements in `ServerManagedApi` (`quota_exceeded`, `rate_limited` → typed `LlmErrorCode`s your UI can show)                                                                                                                                                                                                                             | Caps requests per unit time per player. For anything public, the **server-side** quota is the only cap a player cannot bypass.                                                                                                                                                                                                                                                                                                  |
| **Retry budget**                         | `maxLlmRequestRetries` (default 1; serialized, not in the custom inspector)                                                                                                                                                                                                                                                                                                                                                                                | Each automatic retry is a billed request; keep it low for expensive models. No retry runs after the caller cancelled.                                                                                                                                                                                                                                                                                                           |
| **Design-side caps**                     | Your game design                                                                                                                                                                                                                                                                                                                                                                                                                                           | Cheapest tokens are the ones never requested: cooldowns on NPC chat, proximity gating, canned lines for trivial barks, LLM only for meaningful interactions.                                                                                                                                                                                                                                                                    |

For public games, prefer **`ServerManagedApi`**: the backend owns keys, enforces per-user quotas, records usage, and
deduplicates retries via `Idempotency-Key`
(see [SERVER_MANAGED_PROTOCOL](../../CoreAI/Docs/SERVER_MANAGED_PROTOCOL.md)) — client-side caps then become UX
politeness, not your billing firewall.

---

## 4. Budget worksheet

Fill this in with **measured** tokens from §2 and **current prices from your provider's pricing page** (the price
columns are deliberately blank — do not copy numbers from any doc, including this one).

Cost per turn = `(input_tokens / 1000) × input_price_per_1k + (output_tokens / 1000) × output_price_per_1k`.

| Agent / role          | Model (route profile) | Turns per player-hour | Input tok/turn (measured) | Output tok/turn (measured) | Input $ / 1K *(from provider)* | Output $ / 1K *(from provider)* | $ per player-hour       |
|-----------------------|-----------------------|-----------------------|---------------------------|----------------------------|--------------------------------|---------------------------------|-------------------------|
| Merchant NPC (custom) | e.g. small chat model | 12                    | ~1,500                    | ~200                       | ___                            | ___                             | =                       |
| Companion (SmartChat) | e.g. quality model    | 20                    | ___                       | ___                        | ___                            | ___                             | =                       |
| Analyzer (background) | e.g. cheap/mini model | 6                     | ___                       | ___                        | ___                            | ___                             | =                       |
| Agent (Lua gen)  | ___                   | 2                     | ___                       | ___                        | ___                            | ___                             | =                       |
| **Total**             |                       |                       |                           |                            |                                |                                 | **Σ = $ / player-hour** |

Then scale:

```
$ / player-hour × avg session hours × sessions/month × MAU = monthly LLM bill
```

Sanity checks before you trust the result:

- [ ] Tokens per turn came from provider `usage` facts (F10 overlay or usage sink), not from the chars/4 estimate.
- [ ] Tool-using turns counted with their *roundtrip multiplier*, not as one call.
- [ ] Retries and fallback-backend calls included (each is a billed request).
- [ ] A worst-case player modeled (chat spammer at the rate-limit ceiling) — this defines your per-user quota in
  `ServerManagedApi`, and whether you need one.
- [ ] Prices re-checked on the provider's pricing page this month; input vs output priced separately (they usually
  differ several-fold), cached/batch discounts noted if your provider offers them.
- [ ] If the number is scary: revisit §3 (output caps and history budget first), or move high-volume roles to a local
  model ([SHIPPING_PLAYER_MACHINES.md](SHIPPING_PLAYER_MACHINES.md)) where tokens are free.
