# CoreAI LLM Routing

`CoreAI.Core` owns the portable routing and policy model. Unity, servers, and other hosts adapt these contracts to
concrete clients. **Doc index:** [`README.md`](README.md).

## Execution Modes

`LlmExecutionMode` values:

- `Auto` (default value) — the legacy backend selection rules, kept for existing scenes and serialized assets.
- `LocalModel` — local model adapter, such as LLMUnity or a future non-Unity local runtime.
- `ClientOwnedApi` — direct OpenAI-compatible API with a key owned by the user or application developer.
- `ClientLimited` — OpenAI-compatible API with client-side usage limits or policy checks
  (`ClientLimitedLlmClientDecorator`).
- `ServerManagedApi` — production backend/proxy owns provider keys, subscriptions, quotas, model allowlists, usage, and
  audit.
- `Offline` / `Stub` — deterministic fallback for tests and demos.

`ClientLimitedLlmClientDecorator` reserves a slot before the request starts, so concurrent calls
cannot bypass the session limit. A failed attempt returns exactly one slot: this covers exceptions,
cancellation, and stream errors even after a partial response, including errors without an `ErrorCode` and
iterator-release
failures. An empty stream and a stream of only `null` items also do not consume the limit. A successful response
consumes
a slot; if the consumer simply closed the stream after a partial response, the slot stays taken. Explicit cancellation
by the caller differs from such closing and returns the slot after the inner stream finishes.

The limiter counts requests and does not introduce a second timer: the outer `TimeoutLlmClientDecorator` is responsible
for bounded waiting and observing late completion of a client that ignores cancellation.
The inner iterator is released sequentially after `MoveNextAsync`; it must not be released
in parallel with a still-running read. A standalone limiter requires a cooperative inner
client; if it hangs forever in reading or resource release, an outer timeout boundary is needed.
If reading and release both finish with exceptions, the caller receives the original read exception:
the cleanup error is kept in its `Data[ClientLimitedLlmClientDecorator.StreamDisposeExceptionDataKey]`.
This preserves the failure cause for auth handling and retries without losing cleanup diagnostics.

## Portable Contracts

### Runtime endpoints and agent profiles (5.9)

`ILlmEndpointRegistry` separates three concepts that were previously conflated:

- an **endpoint** is a concrete HTTP, LLMUnity, or Offline provider;
- a **profile** names an endpoint and its fallback policy;
- a **role assignment** selects the profile used by an agent.

Endpoints can be added, updated, activated, kept warm, or removed while other endpoints remain active.
Use `AgentBuilder.WithLlmProfile("profile-id")` for an agent default or
`AiTaskRequest.RoutingProfileId` for a single call. Explicit request selection wins over the agent and
role assignment. Leaving the Chat selector on **Automatic** sends no explicit profile override, so this
normal resolver order remains intact.

The registry is valid with any endpoint count:

- **0 endpoints:** routing continues through the configured legacy/default client (including Offline);
- **1 endpoint:** assign its generated/named profile to a role, or select it explicitly;
- **many endpoints:** different roles and concurrent requests may use different HTTP APIs and LLMUnity hosts.

#### Switching preserves the conversation

Routing is separate from role-keyed agent state. Reassigning a role to another profile, or selecting an
endpoint for one request, changes only the client used by subsequent requests. It does not recreate the
agent or clear its conversation history, long-term memory, registered tools, or policy configuration. The
same role therefore continues the same conversation after an endpoint/provider switch; only the response
backend changes. In-flight requests retain the endpoint generation on which they started.

`Active` controls whether new requests may route to an endpoint. `KeepWarm` may keep an inactive endpoint
loaded and Ready for a later switch, but does not make it routable. Activating a persisted endpoint starts
its readiness sequence again after process restart — but when the execution mode is `Offline`, persisted
Active/KeepWarm endpoints are restored for display/explicit activation only and are **not** auto-activated,
so an Offline restore never boots a local model or HTTP host behind the user's back. HTTP endpoints prefer a successful
OpenAI-compatible
`GET {BaseUrl}/models` probe. If that optional route returns `404` or `405`, CoreAI falls back to a minimal
`POST {BaseUrl}/chat/completions` probe and accepts a handler-level response; authentication failures,
missing completion routes, server errors, and network failures still fail readiness. LLMUnity does not expose
`/v1/models`: its endpoints first
complete native warmup, then probe `POST /v1/chat/completions`. An HTTP response proves that the local socket
and route accept connections; `401`/`403` remain readiness failures when authentication is configured. A
first request resolved during activation awaits that shared readiness task instead of racing model startup.

Endpoint descriptors, profiles, and role assignments are persisted by the Unity host. Session credentials
are deliberately excluded. For `AddOrUpdateEndpointAsync`, a `null` `sessionApiKey` preserves the existing
in-memory key, an explicit empty string clears it, and a non-empty value replaces it. Persisted
`SecretReference` is resolved through `ILlmEndpointSecretProvider`; the Unity default treats the reference
as an environment-variable name. Applications may inject another provider for a platform keychain or
authenticated backend.

#### Route snapshots, endpoint health, and descriptor behavior fields (5.9)

- `ILlmClientRegistry.ResolveRouteForRole(roleId, explicitProfileId)` returns an atomic
  `LlmRoleRouteSnapshot` — client, effective profile id, context window, `MaxOutputTokens`, execution mode, `IsRouted` —
  observed together so a concurrent switch cannot mix one endpoint's client with another's metadata.
  `IsRouted == false` marks the reserved `"fallback"` diagnostic (legacy backend, settings-owned window).
- Profile-aware `ILlmClient` capability queries — `SupportsNativeToolCallingForRole(roleId, profileId)` and
  `ResolveContextWindowTokensForRole(roleId, profileId)` — let the orchestrator's tool strategy and context
  budgeting follow the endpoint a request is actually routed to; all built-in decorators forward them.
- `ILlmClientRegistry.ReportRouteFailure(profileId, generation, errorCode, error)` lets routing clients
  report endpoint-level failures (`AuthExpired`, `PaymentRequired`, `BackendUnavailable`) so registries surface
  degraded health on the endpoint snapshot instead of keeping a stale Ready appearance; a later success clears
  it. After a caller cancel only the permanent refusals (`AuthExpired`, `PaymentRequired`) are still reported,
  found through the fault's `InnerException` chain when a decorator wrapped it (`LlmCancellation.FindClientException`);
  a `BackendUnavailable` or any transient fault that happened while the caller was stopping is not. Reports are
  **generation-stamped** (`LlmRoleRouteSnapshot.Generation`, echoed back from the route the request started
  on): a report whose generation no longer matches the endpoint's current generation is dropped, so a late
  completion from a replaced endpoint cannot mutate its successor's health; a report with generation `0` is
  ignored. Both streaming and non-streaming paths publish the report. Default: no-op for legacy registries.
- `LlmEndpointDescriptor` request settings — nullable `Temperature`, `MaxTokens`, `OverrideMaxTokens`,
  `ReasoningEffort`, `ReasoningDialect`, legacy `ReasoningMode`, `ThinkingBudgetTokens`, and `ExtraBodyJson` —
  reach the HTTP request for both HTTP and LLMUnity endpoints and travel with the persisted descriptor.
  LLMUnity uses its own descriptor's reasoning and provider body; an Auto dialect resolves to `QwenTemplate`.
  `Validate()` rejects an HTTP endpoint with an empty or whitespace model (`HTTP endpoint model is required.`).
  `DeriveEndpointSlug` / `EnsureUniqueEndpointId` provide portable endpoint-id derivation.

- `LlmRouteProfile` describes a profile id, execution mode, model alias, context window, response cap, and capabilities.
- `LlmRouteRule` maps role patterns to profile ids. Exact role ids, prefix patterns ending with `*`, and `*` wildcard
  are supported.
- `LlmRouteTable` stores profiles and rules and validates duplicate/missing profile references.
- `ILlmRouteResolver` resolves an agent role to a route profile.
- `ILlmClientRegistry` is the portable role-to-client registry contract used by host adapters.
- `LlmProviderError` maps stable backend codes such as `quota_exceeded`, `subscription_required`, `model_not_allowed`,
  and `rate_limited` to `LlmErrorCode`.
- `LlmUsageRecord` and `ILlmUsageSink` provide portable usage accounting **contracts**. The Unity installer registers
  the no-op `NullLlmUsageSink`, and no CoreAI pipeline layer calls the sink: record usage in your own adapter (for
  example from the `LlmUsageReported` message) or on the backend.
- `ILlmEntitlementPolicy` and `LlmEntitlementDecision` provide portable subscription/quota/allowlist **contracts**. The
  Unity installer registers `AllowAllLlmEntitlementPolicy`, and no client-side decorator enforces entitlement: the
  backend (`ServerManagedApi`) is the source of truth and surfaces decisions through `LlmErrorCode.QuotaExceeded` /
  `RateLimited` / `PaymentRequired`.
- `ILlmAuthContextProvider` exposes auth/session context for server-managed routes. Register via
  `LlmAuthContextRegistry.SetProvider(...)`; `MeaiOpenAiChatClient` reads it on every request and emits `X-Tenant-Id` /
  `X-User-Id` / `X-Session-Id` headers.
- `LlmRequestContext` (AsyncLocal) carries the per-request idempotency key, role id, and trace id. `MeaiLlmClient`
  populates a frame on every `CompleteAsync`/`CompleteStreamingAsync`; HTTP transports emit `Idempotency-Key`,
  `X-Request-Id`, `X-Coreai-Role`. The same key is reused across decorator retries (e.g.
  `RefreshOnUnauthorizedDecorator`) so the backend can deduplicate without double-billing.
- `IRequestHeaderProvider` (on `IOpenAiHttpSettings.HeaderProvider`) exposes a per-settings hook for additional static
  headers (defaults to `null` on built-in adapters).

### Provider-specific request body (7.0)

For arbitrary OpenAI-compatible fields, use the public AOT/WebGL-safe API on
`OpenAiHttpOptions`, `OpenAiHttpLlmSettings` or `CoreAISettingsAsset`:

```csharp
settings.SetProviderBodyParameter("provider", new JObject
{
    ["order"] = new JArray("cloudflare/fp8"),
    ["allow_fallbacks"] = false
});
settings.SetProviderBodyParameter("session_id", "coreai-teacher-v3");
settings.RemoveProviderBodyParameter("session_id");
```

`JObject`/`JArray` allow passing nested structures without `dynamic` and reflection. Objects
serialize compactly with recursive key sorting; array order is preserved. Passing C# `null`
removes the key, `JValue.CreateNull()` sends JSON `null`. The operation is atomic: invalid source JSON,
duplicate property or reserved key leaves the previous `ExtraBodyJson` unchanged. CoreAI protects
`model`, `messages`, `stream`, `stream_options`, `tools` and `tool_choice` because these fields define
request structure. Sampling and provider reasoning keys remain writable. At request time, typed settings
own only the fields they actually write: an unset typed temperature or reasoning effort leaves a provider
body value intact. An explicit zero output cap removes both token-cap spellings; a positive typed cap
removes the competing spelling. Conflicts produce one warning per HTTP client. These rules apply equally
to streaming and non-streaming requests.

Raw `ExtraBodyJson` remains an advanced escape hatch for fields without a typed override. New application code should
use the safe setters. Safe API exception texts do not
contain JSON values/body, so a provider secret never leaks into an error.

For OpenRouter, `session_id` is an opaque application/agent-cohort id, for example `coreai-teacher-v3`, not
a student/user id and not PII. Small fixed sharding is acceptable only as a deliberate throughput trade-off.
The combination of `provider.order: ["cloudflare/fp8"]` and `provider.allow_fallbacks: false` is useful for measuring a
single
endpoint, but disables failover. The physical cache stays scoped to provider/account/model/route; CoreAI does not
promise one shared cache across endpoints.

The direct DeepSeek API has a different field: `user_id` is a KV-cache/content-safety/scheduling boundary. CoreAI does
not set it. Do not pass a student id or PII there; a per-student opaque `user_id` would also deliberately split
the provider cache by student and remove the shared role-prefix warmup. If such privacy isolation is not needed, leave
the field empty; if it is needed, choose a stable opaque tenant/cohort granularity deliberately.

## Runtime Policy Integration

Lesson and practice orchestrators can keep routing portable while adding per-turn policy:

- `AgentMemoryPolicy.SetRuntimeContextProvider(roleId, provider)` injects role-specific runtime context before each
  request. Per-role context is appended before global `IAiPromptContextProvider` sections.
- `AiTaskRequest.AllowedToolNames` narrows the role's tools for the current lesson slot: **`null`** = offer all
  registered tools; **empty array** = offer no tools; **non-empty** = allowlist only.
- `AiTaskRequest.ForcedToolMode = None` sends no tools for theory/chat-only turns.
- `ScriptedLlmClient`, `ILlmToolCallHistory`, `LlmToolResultEnvelope`, and `IAgentTurnTraceSink` support deterministic
  orchestration tests without network/model dependencies.

## Host Boundary

`CoreAI.Core` ships the portable OpenAI-compatible HTTP path: `IOpenAiHttpTransport`,
`HttpClientOpenAiTransport`, and `MeaiOpenAiChatClient` (compiled when `COREAI_LLM` is defined; the
portable DLL defines it). It also ships `ILlmEndpointReadinessProbe`, `LlmEndpointReadinessRequest`, the
shared status policy, and `HttpClientOpenAiReadinessProbe` (also `COREAI_LLM`). A plain .NET host can therefore
construct both the chat client and endpoint
readiness pipeline directly without Unity. `ModelsThenCompletions` checks `/models` first and falls back to
the completion handler only when `/models` is unsupported (`404`/`405`); `CompletionsOnly` is available for
embedded servers that expose no models route. Loopback URLs bypass the system proxy so local model sockets
remain local; external URLs retain the platform proxy policy.
Readiness probes do not follow redirects and never treat `3xx` as a ready handler, preventing credentials
from crossing origins during endpoint activation.

`CoreAiUnity` owns Unity runtime integration: endpoint registry lifecycle and persistence, `CoreAISettingsAsset`,
LLMUnity native model startup/readiness, WebGL `UnityWebRequest`/Fetch transports, Hub/Chat UI, and VContainer
registration. It supplies `UnityWebRequestOpenAiReadinessProbe` for Unity/WebGL and injects it into endpoint
activation. Search/configuration of `LLMAgent`, `LLM.WaitUntilReady()`, host leases, and llama.cpp unload stay
strictly Unity-owned; the HTTP readiness contract and policy do not depend on Unity.
For endpoint setup, runtime switching, and the Hub Settings editor, see
[`RUNTIME_BACKEND_SWITCHING.md`](../../CoreAiUnity/Docs/RUNTIME_BACKEND_SWITCHING.md).

A production host should put provider keys and quota enforcement behind `ServerManagedApi`. The Unity client sends a
user/session token to the backend; the backend performs entitlement, calls the provider, records usage, and returns
stable provider errors.

## Timeouts, HTTP transport, and completion events

- **Orchestrator / chat window:** `ICoreAISettings.LlmRequestTimeoutSeconds` is enforced by `CoreAiChatService`
  (`CancelAfterSlim`, WebGL-safe) for both streaming and non-streaming chat calls, as an idle (no-progress) budget.
- **Host deadline:** a host that runs its own deadline passes it separately through the three-argument overloads
  `CoreAiChatService.SendMessageAsync(AiTaskRequest, CancellationToken ct, CancellationToken deadlineToken)`,
  `SendMessageResultAsync(request, ct, deadlineToken)` and `SendMessageStreamingAsync(request, ct, deadlineToken)`;
  `CoreAiChatPanel` forwards `CoreAiChatExternalSubmitOptions.DeadlineCancellationToken` the same way. The request then
  carries `AiTaskRequest.CallerCancellationToken` (the caller's token only) and
  `AiTaskRequest.DeadlineCancellationToken` (the idle deadline joined with the host deadline). A deadline that fires
  while the caller is still waiting ends the turn as `LlmOperationTimeoutException` on both paths and is recorded as
  `AiLlmCompletionOutcome.DeadlineCancellation`; a caller stop stays a cancellation even if the deadline fired too. The
  two-argument overloads are unchanged.
- **HTTP per request:** `IOpenAiHttpSettings.RequestTimeoutSeconds` caps a single `MeaiOpenAiChatClient` round-trip. On
  Unity, `CoreAISettingsAsset.EffectiveHttpRequestTimeoutSeconds` applies
  `min(RequestTimeoutSeconds, ceil(LlmRequestTimeoutSeconds))` so the transport does not outlive the orchestrator cancel
  window (see [`MEAI_TOKENS_FACT_VS_ESTIMATE.md`](MEAI_TOKENS_FACT_VS_ESTIMATE.md), §3).
- **Typed timeout vs cancel:** When only the library timeout fires, callers may receive `LlmOperationTimeoutException`.
  `RoutingLlmClient` publishes `LlmRequestCompleted` with `LlmErrorCode.Timeout` vs `Cancelled`. Transport/internal
  timeouts — including a header phase that never completes and the timeout decorator's own linked token — surface as
  typed `Timeout` on both streaming and non-streaming paths; a timeout is never reported as `Cancelled` while the caller
  is still waiting, so timeouts stay retry/fallback-eligible (see [
  `MEAI_TOKENS_FACT_VS_ESTIMATE.md`](MEAI_TOKENS_FACT_VS_ESTIMATE.md), §4). The rule lives in one place,
  `LlmCancellation` (since 7.44.0): a cancelled caller token wins over everything — any exception observed after the
  caller cancelled, typed or untyped, timeout or not, is `Cancelled` for the user-facing code, the completion metric and
  the circuit breaker; with the caller alive, `LlmOperationTimeoutException` (also inside an `AggregateException`) is a
  timeout and any other `OperationCanceledException` is a cancellation (someone else stopped the work:
  `CoreAi.StopAgent`, a cancellation scope, a disposed orchestrator). `AiOrchestrator` (both paths),
  `QueuedAiOrchestrator`, `RoutingLlmClient` (exceptions, results and stream chunks alike), `LoggingLlmClientDecorator`
  (thrown faults), `CircuitBreakerLlmClientDecorator` (no failure is recorded after a caller cancel; the half-open probe
  slot is released), `RetryingStreamingLlmClientDecorator`, `FallbackLlmClientDecorator`, `CoreAiChatService` and
  `CoreAiChatPanel` classify through it. A layer that has to throw for a fault it observed after the cancel throws
  `OperationCanceledException` with the fault as `InnerException` (`LlmCancellation.WrapAsCancellation`;
  `LlmCancellation.FindClientException` finds it again); a failed result or terminal chunk that arrives after the
  cancel — whatever its error code — is re-issued as a `Cancelled` copy with the error text `cancelled` (`ClassifyCode`,
  `LlmCompletionResult.WithError` / `LlmStreamChunk.WithError`, copy-on-write — inner clients may reuse instances). With
  the caller alive, a fault that is neither a timeout nor a cancellation is classified by the layer itself (its typed
  code, otherwise `ProviderError`). `RetryingStreamingLlmClientDecorator`, `LoggingLlmClientDecorator` and
  `FallbackLlmClientDecorator` never retry or fall back after a caller cancel. `CircuitBreakerLlmClientDecorator`
  records nothing after a caller cancel — thrown faults and `Timeout`/`ProviderError` chunks alike — while a transport
  timeout with the caller still waiting (a typed `LlmClientException` with `Timeout`) still counts; the default Unity
  pipeline does not compose the breaker, hosts add it. `AiOrchestrator` records a terminal `Timeout` as
  `DeadlineCancellation` however it arrived — thrown, or as a `Timeout` chunk from `TimeoutLlmClientDecorator` on the
  streaming path — both when the stream opens and inside the tool loop. Endpoint health is the one consumer that still
  looks at the fault itself (see `ReportRouteFailure` above): after a caller cancel it still reports the permanent
  refusals `AuthExpired` and `PaymentRequired`, and nothing else. A host that runs its own deadline keeps it on a
  separate token and uses the `deadlineToken` overloads (see **Host deadline** above).
- **Retry/fallback replay guard:** a failed completion that carries evidence of an **executed** tool call is not
  replayed by the HTTP retry loop or the fallback chain — the failure propagates instead of re-mutating the world.
  Rejected tool calls (duplicate-suppressed, parse errors, unknown tool names, schema/argument-conversion failures) are
  treated as never-invoked and do not block retries or fallback.
- **Usage accounting:** `LlmUsageRecord` / `ILlmUsageSink` and `LlmUsageReported` (MessagePipe) complement routing;
  token counts from HTTP usage are described in [`MEAI_TOKENS_FACT_VS_ESTIMATE.md`](MEAI_TOKENS_FACT_VS_ESTIMATE.md).

## Request sampling and reasoning

Request settings apply in this order: per-call `AiTaskRequest`, per-agent `AgentBuilder`, selected
endpoint, then global settings. Null values inherit; reasoning effort `Default` inherits. The
unconfigured framework effort resolves to `Medium`; explicit `None` remains off. `Default = 0` remains
an internal serialized inheritance sentinel. `Max = 7` is appended without renumbering existing modes. An explicit
output-token cap of zero means unlimited and prevents lower layers from supplying a cap. A route
profile's `MaxOutputTokens` supplies the endpoint default when neither call nor agent sets a cap.
Endpoint `Temperature = null` inherits, while a numeric value overrides. `OverrideMaxTokens` distinguishes
an explicit zero endpoint cap from inheritance; a positive `MaxTokens` also enables the endpoint override.

```csharp
AgentConfig config = new AgentBuilder("planner")
    .WithReasoning(LlmReasoningEffort.High, budgetTokens: 8192)
    .WithTemperature(0.2f)
    .WithSampling(new LlmSamplingOptions { TopP = 0.9f, Seed = 42 })
    .Build();
AiTaskRequest task = new AiTaskRequest
{
    RoleId = "planner",
    Reasoning = new LlmReasoningOptions(LlmReasoningEffort.None),
    Temperature = 0.1f,
    Sampling = new LlmSamplingOptions { Stop = new[] { "END" } }
};
```

`IOpenAiHttpSettings.ReasoningEffort` configures the endpoint default. `ReasoningDialect` selects
`OpenAi`, `OpenRouter`, `QwenTemplate`, `AnthropicCompat`, `GeminiCompat`, `PassthroughEffort`, or `Off`.
`Auto` recognizes OpenAI/Azure OpenAI, OpenRouter, Gemini, Anthropic, DashScope and named LLMUnity
endpoints. Unknown endpoints use the effort string unchanged. Use `QwenTemplate` explicitly for a
local Qwen server whose URL does not identify its implementation.

| Dialect             | Reasoning fields written when reasoning is configured                                                                                                                                                                                                                                                                                                        | Output cap              |
|---------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------|
| `OpenAi`            | `reasoning_effort`: lower-case effort, including `none`, `minimal`, `xhigh`, and `max`; support depends on the model                                                                                                                                                                                                                                         | `max_completion_tokens` |
| `OpenRouter`        | `reasoning.effort`, plus `reasoning.max_tokens` for a positive thinking budget                                                                                                                                                                                                                                                                               | `max_tokens`            |
| `LlamaCpp`          | `reasoning_effort`, `chat_template_kwargs.enable_thinking`; optional positive `reasoning_budget_tokens`. `None` disables template thinking.                                                                                                                                                                                                                  | `max_tokens`            |
| `QwenTemplate`      | `enable_thinking` and `chat_template_kwargs.enable_thinking`; optional positive `thinking_budget`. `None` sets both flags to false.                                                                                                                                                                                                                          | `max_tokens`            |
| `AnthropicCompat`   | Known adaptive Claude families use `thinking.type = adaptive` and `output_config.effort` without a fixed budget. Legacy budget mode uses Minimal/Low 1024, Medium 4096, High 8192 (minimum 1024). XHigh/Max refuse legacy/fixed-budget mappings; adaptive Minimal refuses. None sends `disabled` on capable models; known always-thinking models refuse Off. | `max_tokens`            |
| `GeminiCompat`      | Literal `reasoning_effort`, including Minimal and XHigh, validated by the provider for its model. Max refuses; known Gemini 3/4 and 2.5 Pro refuse Off.                                                                                                                                                                                                      | `max_tokens`            |
| `PassthroughEffort` | `reasoning_effort` unchanged, lower-case                                                                                                                                                                                                                                                                                                                     | `max_tokens`            |
| `Off`               | No typed reasoning fields                                                                                                                                                                                                                                                                                                                                    | `max_tokens`            |

Direct low-level HTTP callers with no typed effort or legacy controls retain the provider-default wire.
The framework resolves its unconfigured effort to Medium before calling that client. Dialect `Off`
disables automatic control emission and leaves manually supplied provider fields untouched; it is a
different setting from effort `None`. QwenTemplate refuses XHigh/Max rather than reducing them to a
boolean. Exact None/Minimal/XHigh/Max controls and disabled/adaptive thinking cannot be removed by
optional-parameter repair or learned capability omissions. On Chat Completions, GPT-6 Sol and Luna
function-tool turns still force None; see the next section for the Responses API.
A compaction's summarizing request uses the session's own route and reasoning settings (it repeats the
conversation's prefix so the provider can serve it from its cache); `ConversationCompactionRoutingProfileId` sends it
through another profile.

### HTTP API surfaces

The HTTP client maps all three surfaces to MEAI text, reasoning, tool calls and usage. The role's tool
ordering, retry policy, streaming transport and cancellation apply to each surface.

| ApiSurface | Route |
| --- | --- |
| Auto | One route per normalized endpoint URL and model |
| ChatCompletions | `POST {base}/chat/completions` |
| Responses | `POST {base}/responses` |
| AnthropicMessages | `POST {base}/v1/messages` or `{base}/messages` when the base already ends in `/v1` |

An explicit `ApiSurface` wins. On Auto, the learned endpoint/model route wins over `DeclaredApiSurface`.
The Anthropic template declares Anthropic Messages, the OpenAI template declares Responses, and
undeclared endpoints start on Chat Completions. On Auto, GPT-6.2 Sol and Astra send native tool turns
to Responses when the base route is Chat Completions. Pin Chat Completions for a proxy that serves
these models and their native tools there. Choose the Anthropic template or set
`ApiSurface = LlmApiSurface.AnthropicMessages` for an existing direct Claude endpoint.

A 400 or 404 whose error names one alternative route lets Auto retry once there. The first learned
route for that endpoint/model is used by subsequent turns and client instances in the same process.
The client's capability reset clears it with other learned HTTP capabilities. An ordinary 404,
such as a missing model, provides no alternative route. Explicit Chat Completions keeps its
compatibility behavior for older OpenAI models that require reasoning off or text-only turns on that route.

A Responses request carries `input` items (system, user and assistant messages; a `function_call` item per call and
a `function_call_output` item per result, with the same call-id pairing as Chat Completions), function tools in the
Responses shape with `strict: false`, `reasoning: { effort, summary: "auto" }`, `max_output_tokens` (at least 16),
`tool_choice` and `parallel_tool_calls` from `ChatOptions`, and `store: false`. A provider body can set `store`,
`service_tier` or `instructions`; Chat Completions-only fields (`max_tokens`, `reasoning_effort`,
`chat_template_kwargs`, `stop`, `seed` and similar) stay off the Responses wire, a raw `reasoning_effort` becomes
`reasoning.effort` and a raw `verbosity` becomes `text.verbosity`. Responses has no stop sequences, seed or
frequency/presence penalties, so those `ChatOptions` are not sent there. Reasoning items with encrypted content
from the model output travel on the next call's `FunctionCallContent.AdditionalProperties`
(`MeaiOpenAiChatClient.ResponsesReasoningItemsKey`) and go back before that call, so a reasoning model continues
after the tool result.

Streaming parses `response.output_text.delta`, `response.refusal.delta`, `response.reasoning_summary_text.delta`
and `response.reasoning_text.delta` (thinking text), `response.function_call_arguments.delta`/`.done` and
`response.output_item.added`/`.done` (a call is emitted as soon as its item is done, so execute-as-you-stream
works), `response.completed` and `response.incomplete` (usage and finish reason: `max_output_tokens` is `Length`,
`content_filter` is `ContentFilter`), and `response.failed` and `error` (a typed `LlmClientException`: rate limits,
quota, context length, invalid requests and server errors map to the usual `LlmErrorCode`). Unknown event types are
ignored. Usage is reported under the Chat Completions counter names (`prompt_tokens_details.cached_tokens`,
`completion_tokens_details.reasoning_tokens`). Two Responses refusals repair once and are remembered for the
endpoint and model: an organization that may not request reasoning summaries continues without them, and a model
that rejects effort None (or Minimal) uses Low. The wire was checked on 2026-11-18 against the
[function calling guide](https://developers.openai.com/api/docs/guides/function-calling),
[reasoning guide](https://developers.openai.com/api/docs/guides/reasoning) and
[streaming guide](https://developers.openai.com/api/docs/guides/streaming-responses).

Change the surface at runtime with `OpenAiHttpOptions.ApiSurface`, `OpenAiHttpLlmSettings.SetApiSurface`,
`ILlmApiSurfaceController.SetApiSurface` on a connected client, or
`ILlmEndpointApiSurfaceController.SetEndpointApiSurface(id, surface)` on the endpoint registry; the next request
uses the explicit override without reconnecting. Automatic routing stays fixed across requests
once the endpoint/model route is known.

Provider schemas were checked on 2026-11-16 against
the [OpenAI reasoning guide](https://developers.openai.com/api/docs/guides/reasoning?api-mode=responses),
[GPT-6 Luna model](https://developers.openai.com/api/docs/models/gpt-6-luna),
[Claude effort](https://platform.claude.com/docs/en/build-with-claude/effort),
[Claude thinking](https://platform.claude.com/docs/en/build-with-claude/thinking), and
[Gemini OpenAI compatibility](https://ai.google.dev/gemini-api/docs/openai).
Unknown aliases remain provider-validated; this is request shaping, not a live capability lookup.

MEAI callers can set `ChatOptions.TopP`, `StopSequences`, `Seed`, `ResponseFormat`,
`FrequencyPenalty` and `PresencePenalty`; both HTTP paths serialize them. Reasoning travels in
`ChatOptions.AdditionalProperties["coreai.reasoning"]` as `LlmReasoningOptions`. Request-start
telemetry and the `LLM >` log include resolved effort, dialect, temperature and output-token cap;
reported reasoning-token usage remains separate from visible output.

### Local Qwen servers and stream deadlines

Use an endpoint profile with `ReasoningDialect = LlmReasoningDialect.LlamaCpp` for llama.cpp builds
that accept `reasoning_budget_tokens`. Configure `ReasoningEffort` and `ThinkingBudgetTokens` explicitly.
For example, High with a 2048-token thinking budget emits `reasoning_effort: "high"`,
`chat_template_kwargs: { "enable_thinking": true }`, and `reasoning_budget_tokens: 2048`.
The budget includes reasoning only; the output cap still bounds the whole completion. Older server
builds may ignore the budget, so verify the deployed version against the
[llama.cpp server implementation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-common.cpp).
Strata 0.1.43.1 also accepts this budget field; its Qwen template maps High to XHigh. Check `/props`
before treating an OpenAI-compatible endpoint as a particular server implementation. Qwen templates commonly use a
boolean
thinking switch; High alone is a template variable and does not impose a thinking-token budget.
`reasoning_format` selects parsing of reasoning, rather than how long the model thinks.
Auto keeps existing URL-based resolution; IP addresses do not prove a provider dialect.

`LlmEndpointDescriptor` exposes nullable `RequestTimeoutSeconds` and `ResponseWaitTimeoutSeconds`.
Null inherits global settings; zero disables that limit. New global total limits default to zero;
response wait defaults to 180 seconds. `OpenAiHttpOptions` uses a resolved total and nullable response
wait (null uses the global default). HTTP profiles serialize -1 for inherited response wait.
The response wait covers headers, first-token silence and gaps between model deltas; non-streaming
uses it for the whole response. Nonempty reasoning/content/tool fragments reset it, while comments
and processing metadata do not. It raises `LlmErrorCode.Timeout` without a hidden 15-second restart.
These endpoint settings do not serialize agents or sessions. Orchestrator idle and scenario deadlines
remain separate. Existing serialized total limits and output caps retain their saved values; new cap
values are 262144, with unchanged override and explicit-zero semantics.

Provider reasoning stays separate from visible history. In particular, reasoning-only assistant
messages are not stringified into prompt content. Callers that need transport evidence can attach a
`LlmProviderResponseState` to `LlmCompletionRequest.ProviderResponseState`. It records HTTP success
without emitting a synthetic content chunk, resets on every retry/tool round, and is never serialized
into the provider body. Game-creation benchmarks use this request-local evidence: a scenario deadline
while a successful response is open is a Model failure, graded on completed work (zero when none was
performed), and the benchmark does not replay that model deadline. Connection failures, provider HTTP
errors, and transport failures remain Environment failures and retain bounded retries.

For game-creation benchmark targets that pass effort through raw provider JSON, add
`"reasoning_budget_tokens": 2048` to that target's `extraBodyJson`. This keeps the requested effort while
bounding thinking. An optional `COREAI_BENCHMARK_MAX_OUTPUT_TOKENS` per-call cap bounds total output;
benchmark agents otherwise explicitly request unlimited output. Probe results establish tool-call
latency, not the correctness of the generated Lua; validate grading separately before adopting a budget.

## Claude thinking through an OpenAI-compatible endpoint

Current Claude models think adaptively: `thinking:{type:"adaptive"}` with `output_config.effort`. Anthropic's OpenAI
compatibility endpoint (`https://api.anthropic.com/v1/chat/completions`) refuses that shape with HTTP 400 ("Adaptive
thinking is not available via the OpenAI compatibility endpoint."). It accepts a fixed budget,
`thinking:{type:"enabled",budget_tokens:N}`.

The client learns this from the server's answer, not from the host name:

1. The first refusal that names adaptive thinking is remembered for that endpoint and model for the rest of the
   session.
2. The same request is retried once with a fixed budget: 1,024, 4,096 or 8,192 tokens for Low, Medium or High. XHigh
   asks for 16,384 tokens and Max for 32,000, with a warning that the effort is approximated. Every budget is capped
   so that 1,024 tokens of `max_tokens` stay for the answer. `output_config.effort` is not sent beside the budget.
3. Every later request starts with the fixed budget, so the refusal happens once per session.
4. If the fixed budget is refused too, or `max_tokens` leaves no room for the 1,024-token minimum, the request is
   sent without thinking. This raises one warning that says thinking was not applied and why. The turn does not
   fail, and the request is retried at most twice.

Effort None keeps sending `thinking:{type:"disabled"}`. A proxy that accepts adaptive thinking keeps receiving it.
`MeaiOpenAiChatClient.DescribeThinkingShape` names the shape a request body carries. The live smoke tool prints it per
request and as `finally sent`.

## Native Claude Messages

Select the Anthropic provider template or set the surface explicitly. The native wire uses `x-api-key`,
`anthropic-version: 2026-10-21`, and JSON. Direct WebGL player requests also include
`anthropic-dangerous-direct-browser-access: true`. A direct browser call exposes the player's key to
the browser, and Anthropic can prohibit browser calls for an organization. [Authentication](https://platform.claude.com/docs/en/manage-claude/authentication) ? [API versions](https://platform.claude.com/docs/en/api/versioning)

Top-level `system` holds instructions. Messages use text, image, tool use and tool result blocks.
Parallel results share one user message and retain their tool IDs. The request always has a
`max_tokens` cap (4,096 when unset). This API version accepts stop sequences and removes
`temperature`, `top_p` and `top_k`.

Adaptive models use `thinking.type = adaptive`, `display = summarized`, and `output_config.effort`
when a specific effort is requested. Minimal maps to Low. XHigh maps to High on Opus 4.6, Sonnet 4.6
and Mythos Preview. Models with manual extended thinking use an explicit or estimated token budget
with room left for the answer. A forced tool takes precedence over a manual budget, and models that
reject forced choice return a typed invalid-request error. None sends `disabled` where supported.
Sonnet 5.5 uses `between_tools`, and always-on Opus 5.5, Fable and Mythos use adaptive Low.
[Thinking and model support](https://platform.claude.com/docs/en/build-with-claude/thinking) ? [Effort](https://platform.claude.com/docs/en/build-with-claude/effort) ? [Tool choice](https://platform.claude.com/docs/en/agents-and-tools/tool-use/define-tools)

Streamed `text_delta` feeds the answer and `thinking_delta` feeds the reasoning channel. Partial
`input_json_delta` builds a tool call at `content_block_stop`. Within a tool loop the assistant's
thinking, signature and redacted blocks go back in order. New turns omit those blocks from history.
`message_start` and `message_delta` accumulate usage, and `message_stop` emits the final update.
`max_tokens` is Length, `refusal` is ContentFilter, `tool_use` is ToolCalls, `end_turn` and
`stop_sequence` are Stop. `pause_turn` is preserved as a distinct reason for callers. A streamed
overload is a retryable provider failure (529). The shared retry path honors an available Retry-After.
[Streaming events](https://platform.claude.com/docs/en/build-with-claude/streaming) ? [API errors](https://platform.claude.com/docs/en/api/errors)

## Prompt caching

What each provider caches is in `dev-docs/PROMPT_CACHING.md`, along with the byte order CoreAI keeps for every
request and how to check it. In short: tools, the system prompt and the history come first and only grow; the
per-turn context comes last. The history is append-only between compactions (a compaction breaks the prefix once and
starts a frozen summary, which is stable history from then on), so the next request starts with the bytes of the
previous one.

Native Messages uses up to three ephemeral breakpoints on the last tool, last system block and
last stable history block. Each requires the model's estimated minimum prefix length. Per-turn
context and current tool rounds fall outside the marked history. `AnthropicPromptCache` defaults to
`FiveMinutes`. Set `Disabled` or `OneHour` through `OpenAiHttpOptions.AnthropicPromptCache`,
`OpenAiHttpLlmSettings.SetAnthropicPromptCache`, or
`ILlmEndpointAnthropicCacheController.SetEndpointAnthropicPromptCache` for a running endpoint.

Anthropic's usage adds uncached input, cache reads and cache writes to get total input. The Hub
and request journal use the separate counts. Endpoint USD-per-million prices are configurable
through `LlmEndpointDescriptor.CacheReadPricePerMillion`, `CacheWritePricePerMillion` and the
five-argument `LlmClientRegistry.SetEndpointPrices` runtime method. An unset cache rate falls back
to the input rate. Set the write rate for the chosen TTL.

Through a router the configured wire and router's cache policy apply. CoreAI's ordinary
OpenRouter template uses Chat Completions. OpenRouter offers explicit Claude cache markers
on compatible routes. CoreAI's automatic breakpoint placement applies to Anthropic Messages.
[OpenRouter prompt caching](https://openrouter.ai/docs/guides/best-practices/prompt-caching)

See `dev-docs/PROMPT_CACHING.md` for the model minimums and offline prefix checks.
