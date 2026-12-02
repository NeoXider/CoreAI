# CoreAI Unity Architecture

**What this is.** The binding contracts of the Unity host: where a layer boundary runs, which execution
path is the default, how events cross the DI seam, how memory keys are derived, and which rules a
change must not break. It is written for someone modifying CoreAI or integrating it deeply — not for a
first scene.

**If you are starting out, this is the wrong door.** Go to
[QUICK_START](QUICK_START.md) → [the Unity package README](../README.md) →
[AGENT_BUILDER](../../CoreAI/Docs/AGENT_BUILDER.md). Come back when you need to know *why* something is
wired the way it is.

**Neighbouring documents.** [DGF_SPEC](DGF_SPEC.md) holds the normative spec (DI, threads, authority);
[DEVELOPER_GUIDE](DEVELOPER_GUIDE.md) is the practical code map; [STREAMING_ARCHITECTURE](STREAMING_ARCHITECTURE.md)
and [HTTP_TRANSPORT_SPEC](HTTP_TRANSPORT_SPEC.md) go deeper on the transport. Full map:
[DOCS_INDEX](DOCS_INDEX.md).

| Section                                                                             | Answers                                                                                   |
|-------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------|
| [Layers](#layers)                                                                   | What belongs in `CoreAI.Core` versus `CoreAI.Source`, and what game code may depend on    |
| [Streaming Is The Default Execution Path](#streaming-is-the-default-execution-path) | Why headless task execution also streams, and how parallel tool calls are bounded         |
| [LLM Mode Flow](#llm-mode-flow)                                                     | The decorator chain from `IAiOrchestrationService` down to a backend                      |
| [Single-Mode And Multi-Mode Setup](#single-mode-and-multi-mode-setup)               | Choosing one global mode versus per-role routing profiles                                 |
| [MessagePipe Boundary](#messagepipe-boundary)                                       | Which events exist, who publishes them, and the child-scope trap that silently drops them |
| [Runtime Context And Memory Scope](#runtime-context-and-memory-scope)               | Per-request context, and exactly how a memory key is derived and isolated                 |
| [Timeout & Retry Rule](#timeout--retry-rule-v151)                                   | Who owns timeouts, who owns retries, and how errors reach player versus log               |
| [Test Integrity Rule](#test-integrity-rule)                                         | What a test here is allowed to assert and what counts as rescuing the implementation      |
| [WebGL Rule](#webgl-rule)                                                           | Browser constraints on local models, HTTP, Lua, IL2CPP and async continuations            |
| [Audit Log](#audit-log)                                                             | The hash-chained record of requests, tool calls and world mutations                       |
| [Source code documentation and comments](#source-code-documentation-and-comments)   | Comment and XML-doc conventions for this package                                          |

## Layers

`CoreAI.Core` is portable C# and owns orchestration contracts, agent policies, Lua safety, memory contracts, and message
contracts. It does not reference UnityEngine, VContainer, or MessagePipe.

`CoreAI.Source` is the Unity integration layer. It owns VContainer composition, MessagePipe brokers, Unity logging,
settings assets, LLM adapters, chat UI, and world commands. Editor menus, inspectors and build guards live in the
editor-only `CoreAI.Editor` assembly.

Game code should depend on public contracts such as `IAiOrchestrationService`, `ILlmClient`, `IAiGameCommandSink`,
`LlmExecutionMode`, and MessagePipe messages instead of reaching into infrastructure classes.

## Streaming Is The Default Execution Path

Streaming is the default everywhere, not just for chat/live UI. When `ICoreAISettings.EnableStreaming` is on,
`AiOrchestrator.RunTaskAsync` (agent/task execution) runs through `ILlmClient.CompleteStreamingAsync` via a
`CompleteForTaskAsync` helper that collapses the stream back into an `LlmCompletionResult`. Non-interactive task
execution therefore uses the same execute-as-you-stream tool loop (including bounded-parallel tool calls) as chat.
Non-streaming `CompleteAsync` is the fallback only when `EnableStreaming` is off. `RunTaskAsync` reads only the global
setting; the per-role (`AgentBuilder.WithStreaming`) and UI (`CoreAiChatConfig.EnableStreaming`) overrides decide, in
`CoreAiChatService`, whether a chat turn is delivered chunk by chunk (`RunStreamingAsync`) or as one buffered reply.

Tool calls execute in **parallel** on both the batch and the streamed path, bounded by
`ICoreAISettings.MaxParallelToolCalls` (default 4; `1` = strictly sequential/legacy). Mutating tools — the built-ins
`memory`, `manage_mods`, `manage_skills`, `world_command`, `component_command`, `execute_lua`, `call_skill_tool`, plus
any tool that sets `ILlmTool.IsMutating` — are serialized relative to each other. Streamed mutations wait for turn
completion so whole-turn echoes can be rejected before side effects; result order is preserved.

## LLM Mode Flow

```mermaid
flowchart TD
    Game["Game or UI"] --> Orchestrator["IAiOrchestrationService"]
    Orchestrator --> LlmClient["ILlmClient"]
    LlmClient --> Timeout["TimeoutLlmClientDecorator"]
    Timeout --> Logging["LoggingLlmClientDecorator"]
    Logging --> RetryStream["RetryingStreamingLlmClientDecorator"]
    RetryStream --> Routing["RoutingLlmClient"]
    Routing --> Registry["LlmClientRegistry"]
    Registry --> LocalModel["LocalModel"]
    Registry --> ClientOwnedApi["ClientOwnedApi"]
    Registry --> ClientLimited["ClientLimited"]
    Registry --> ServerManagedApi["ServerManagedApi"]
    Registry --> Offline["Offline"]
    Routing --> Events["LlmBackendSelected / LlmRequestStarted / LlmRequestCompleted / LlmUsageReported"]
    Events --> MessagePipe["MessagePipe"]
```

`LlmPipelineInstaller` composes this chain when `COREAI_LLM` is defined. Without `COREAI_LLM` the timeout and
streaming-retry decorators are not compiled: the chain is `LoggingLlmClientDecorator` → `RoutingLlmClient`, and routing
resolves to `StubLlmClient` / `OfflineLlmClient`.

The legacy primary client gains `FallbackLlmClientDecorator` when the secondary backend is configured. A
`ServerManagedApi` client is wrapped in `RefreshOnUnauthorizedDecorator`. `CircuitBreakerLlmClientDecorator` (portable
core, `COREAI_LLM`) is not part of the default Unity chain; a host that wants it composes it around its own client.

## Single-Mode And Multi-Mode Setup

For simple projects, choose one global mode on `CoreAISettingsAsset`:

- `Auto` (the asset default) keeps the legacy selection: LLMUnity first or HTTP first per `AutoPriority` (default
  `LlmUnityFirst`), then `Offline`. WebGL players skip LLMUnity.
- `LocalModel` uses LLMUnity when the platform and scene provide an `LLMAgent`.
- `ClientOwnedApi` calls an OpenAI-compatible endpoint with the user's provider key.
- `ClientLimited` calls an OpenAI-compatible endpoint after local request and prompt-size checks.
- `ServerManagedApi` calls a backend-owned proxy through `ServerManagedLlmClient` and keeps provider keys off the
  client. Games can set a dynamic JWT with `ServerManagedAuthorization.SetProvider(...)`. Dynamic host-specific headers
  (for example, per-lesson usage attribution) are attached via
  `ServerManagedAuthorization.SetRequestHeaderProvider(...)`: one immutable snapshot per invocation, preserving
  transport-owned auth/trace/idempotency headers; the next invocation picks up fresh values even when the same request
  object is reused.
- `Offline` uses deterministic test/demo responses.

For mixed projects, use `LlmRoutingManifest` profiles. Each profile has its own `LlmExecutionMode`, backend settings,
context window, and optional ClientLimited limits. Route entries map role ids such as `SmartChat`, `Analyzer`, or `*` to
those profiles.

## MessagePipe Boundary

The portable core defines message contracts only. The Unity layer registers brokers in `CoreServicesInstaller`
(`ApplyAiGameCommand`, `LlmBackendSelected`, `LlmRequestStarted`, `LlmRequestCompleted`, `LlmUsageReported`,
`LlmToolCallStarted`, `LlmToolCallCompleted`, `LlmToolCallFailed`, `LlmAuthExpired`) and publishes LLM
routing/status/usage messages from `RoutingLlmClient`. `LlmAuthExpired` comes from `RefreshOnUnauthorizedDecorator` when
a server-managed auth refresh fails.

**Usage is cumulative across tool roundtrips.** The streaming path of `MeaiLlmClient` emits a usage-bearing
`LlmStreamChunk` as soon as each roundtrip's usage arrives, so `RoutingLlmClient` publishes `LlmUsageReported` even when
the turn later times out or is cancelled mid-stream. The non-streaming path sums provider usage across every tool
roundtrip via the shared `LlmUsageAccumulator`, so a multi-tool-call turn reports whole-turn totals.

Tool lifecycle events (`LlmToolCallStarted`, `LlmToolCallCompleted`, `LlmToolCallFailed`) are published through
adapters:

1. **`ToolExecutionPolicy`** (portable, `CoreAI.Core`) calls
   **`IToolCallEventPublisher.PublishStarted/Completed/Failed`** — no MessagePipe dependency.
2. **`MessagePipeToolCallEventPublisher`** (Unity, `CoreAI.Source`) implements `IToolCallEventPublisher` and delegates
   to **`GlobalMessagePipe.GetPublisher<T>()`**.
3. **`IToolExecutionNotifier.NotifyToolExecuted`** → **`CoreAiToolExecutionNotifier`** bridges to
   `CoreAi.NotifyToolExecuted` for static event subscribers.

Both streaming and non-streaming paths wire these adapters identically (in `MeaiLlmClient`), ensuring event parity
regardless of execution path.

Tool lifecycle events expose `LlmToolCallInfo` through `Info`. It carries `TraceId`, `RoleId`, provider `CallId`,
`ToolName`, and sanitized arguments, so observers can correlate start/completed/failed events for the exact tool call.
The old direct properties remain as accessors for compatibility.

New UI, diagnostics, and gameplay observers should subscribe to MessagePipe messages. Existing static events remain for
compatibility, but new cross-layer integration should prefer MessagePipe.

### Child LifetimeScope and `GlobalMessagePipe`

`CoreServicesInstaller` registers MessagePipe in `CoreAILifetimeScope` and, in a build callback, calls
**`GlobalMessagePipe.SetProvider(resolver.AsServiceProvider())`**. `RoutingLlmClient` publishes `LlmBackendSelected`,
`LlmRequestStarted`, `LlmRequestCompleted`, and `LlmUsageReported` through **`IPublisher<T>` resolved from that same (
parent) container**.

If the game adds a **child** `LifetimeScope` (VContainer parent = `CoreAILifetimeScope`) and calls
**`RegisterMessagePipe()` again** for its own cross-feature brokers, the child scope may resolve
**`ISubscriber<LlmRequestStarted>`** (and the other LLM message types) from a **different** MessagePipe instance. Those
subscribers will not receive events from the parent publishers, so telemetry and debug UI can show **zero calls / no
timing** while the LLM still responds. For services registered only under the child scope, prefer
**`GlobalMessagePipe.GetSubscriber<T>()`** for CoreAI LLM observability (same provider as `RoutingLlmClient`), or
register additional brokers using the **parent** `MessagePipeOptions` without creating a second pipe.

**PlayMode / tests without `CoreAILifetimeScope`:** `MessagePipeToolCallEventPublisher` publishes `LlmToolCall*` only
when **`GlobalMessagePipe.IsInitialized`**. Package helper
**`GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics()`** registers the same LLM/tool broker types
and sets the static provider. **`TestAgentSetup.Initialize`** calls it automatically so headless PlayMode fixtures (e.g.
`AgentMemoryOpenAiApiPlayModeTests`) can subscribe to **`GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()`** and
receive events from real MEAI runs. If a full game scope already called `SetProvider`, the bootstrap is a no-op.

## Runtime Context And Memory Scope

`IAiPromptContextProvider` lets a game append per-request context such as current quest, lesson slot, learner profile,
or world objective without mutating the static role prompt. `AiOrchestrator` sends it as the final `## World State`
entry of the ordered tail in `LlmCompletionRequest.ChatHistory`; memory, pending memory updates and the conversation
summary travel in the same tail, never in the cacheable system prefix
(see [DEVELOPER_GUIDE §3.5](DEVELOPER_GUIDE.md#35-prompt-layers-what-the-model-actually-sees)). The older
`AiPromptComposer.AppendRuntimeContext` helper (`## Runtime Context`) is not used by the orchestrator.

`IAgentMemoryScopeProvider` defines the tenant/user/session/topic boundary. One canonical key transformer serves
memory/flat chat, structured transcript, compacted summary, and the queue cancellation scope. Any non-empty scope is
encoded as `scope-v1-<64 lowercase hex>` from the full SHA-256 over an injective length-prefixed tuple. Neither
tenant/user/session/topic nor the role id lands in the scoped filename or the storage-error log; a case-only difference
yields different lowercase hashes and does not collide on Windows/macOS. An empty `AgentMemoryScope.Empty` preserves the
previous bare role key byte-for-byte for backward compatibility only. The scoped facade does not pick up that shared
legacy key automatically: the host explicitly chooses the identity recipient of the migration.

**Actor and durable scope.** Inside a turn the queue pins the ambient `ActorContext`. A named actor's durable key
(`actor-v1-…`) includes its actor id, role, and non-empty tenant/user/session/topic memory scope. The actor's declared
scope wins; if it is empty, the host's `IAgentMemoryScopeProvider` supplies the scope. Changing the transport connection
(`ActorContext.SessionId`) preserves memory when the actor id, role, and durable scope stay the same. Changing any
durable scope field deliberately isolates the history, including for the same actor id. Keep
`AgentMemoryScope.SessionId` stable across reconnects when resuming one lesson; it identifies the memory partition, not
the network connection. An empty scope everywhere preserves existing named-actor keys. Outside a turn, wrap named-actor
history reads and resets in `using (AgentMemoryActorScope.Enter(actorContext))` with the same host scope provider to
select the same partition.

The default anonymous local actor (`"local"`, issued by `DefaultLocalHostIdentityProvider` with an empty scope)
identifies nobody and therefore **does not override the host-declared scope**: with an empty ambient scope the key is
computed from the provider, with a non-empty one from the `ActorContext` scope itself, and only when there is no scope
anywhere does the legacy bare role key remain. Records written inside a turn and reads outside it therefore land in the
same partition.

`CoreAILifetimeScope` accepts the provider in two ways **before the container is built**: a component inheriting
`AgentMemoryScopeProviderBehaviour` is assigned in the inspector field **Agent Memory Scope Provider**, or code calls
`SetAgentMemoryScopeProvider(IAgentMemoryScopeProvider)` on an inactive GameObject and then activates the scope. In the
same place the host can call `SetAgentMemoryPersistenceMode(AgentMemoryPersistenceMode.SessionOnly)`. Both setters throw
`InvalidOperationException` after build: silently changing the key space or backing store in the middle of requests is
forbidden. `CorePortableInstaller` adds `DefaultAgentMemoryScopeProvider` only if the host has not registered its own
provider yet, so the host instance always wins over the default.

```csharp
public sealed class StudentMemoryScopeProvider : AgentMemoryScopeProviderBehaviour
{
    public string CurrentStudentId { get; private set; } = "";

    public void SetStudent(string opaqueBackendStudentId)
    {
        CurrentStudentId = opaqueBackendStudentId ?? "";
    }

    public override AgentMemoryScope GetScope(string roleId)
    {
        return new AgentMemoryScope("my-school", CurrentStudentId, "", "");
    }
}

// For a code-only setup the object must stay inactive until VContainer is built.
scopeGameObject.SetActive(false);
coreAiLifetimeScope.SetAgentMemoryScopeProvider(provider);
coreAiLifetimeScope.SetAgentMemoryPersistenceMode(AgentMemoryPersistenceMode.SessionOnly);
scopeGameObject.SetActive(true);
```

`CurrentStudentId` here is the stable opaque id of the authorized student from the backend, used only for the local
storage key. It must never be added to the prompt, logs, or provider body. In particular, the OpenRouter `session_id` is
a separate application/agent-cohort routing id and **never a student id**. If one process genuinely serves students in
parallel, the provider must keep the scope in request-local context rather than in a single global mutable string; the
example above targets a Unity client with one currently authorized student.

`IConversationContextManager` prepares the chat history before each LLM call. The default
`CheckpointConversationContextManager` keeps it append-only: the frozen `## Conversation Summary` of the last
compaction (a user message), then every message stored since it. At the compaction threshold the orchestrator's
summarizer (one request over the conversation's own prefix) writes the next summary, stored with its anchor as a
checkpoint in `IConversationSummaryStore`; the sliding window is only the fallback when that fails (see
`MemorySystem.md`). **`RegisterCorePortable`** registers **`InMemoryConversationSummaryStore`** by default so
checkpoints last for the process lifetime. **`IContextBudgetPolicy`** (`DefaultContextBudgetPolicy`) plus
**`ITokenEstimator`** (`CalibratingTokenEstimator` in DI; components built without an estimator fall back to
`HeuristicTokenEstimator`) allocate a **`HistoryTokenBudget`** from the role/context window minus reserved completion
headroom and an estimate of system + user + tool-contract text.

`CoreAILifetimeScope` registers backing stores separately from the public contracts. `Persistent` mode stays the
backward-compatible default: the private `FileAgentMemoryStore` and `FileConversationSummaryStore` serve every player,
WebGL included (`persistentDataPath/CoreAI/AgentMemory` and `.../ConversationSummaries`; on WebGL the engine's own
automatic persistence flushes them to IndexedDB and `CoreAiWebGlPersistence` reports whether that persistence is armed).
`SessionOnly` mode replaces both private backings with `InMemoryAgentMemoryStore` and
`InMemoryConversationSummaryStore`: the memory document, flat chat, structured transcript, and compacted summary live
only until the process ends and create no files. In both modes the same scoped memory/transcript/summary decorators are
exposed outward, and
`RegisterCorePortable(... suppressDefaultConversationSummaryStore: true, suppressDefaultAgentMemoryStore: true)` does
not add competing defaults. Backing stores keep their own locking and atomic-mutation semantics;
`ScopedAgentMemoryStoreDecorator` also proxies `IAtomicAgentMemoryStore` onto the already computed scoped key and uses a
safe per-key fallback when an arbitrary inner store lacks native atomic capability.

If the backend reports **`LlmErrorCode.ContextLengthExceeded`** (`MeaiOpenAiChatClient` maps HTTP 413 and common
context-length error bodies/messages), **`AiOrchestrator`** may retry **bounded** rebuilds up to
**`ICoreAISettings.MaxContextOverflowRetries`** (default `3`, `0` disables). Each retry increments
**`ContextRetryLevel`**: the request is fitted under the threshold of the window the refusal names, or the conversation
loses a quarter per pass, without a summary (the summarizing request would repeat the refused prefix); the next
compaction summarizes what was dropped. Coordinating interface: **`IConversationCompactionCoordinator`** (default
**`DefaultConversationCompactionCoordinator`**).

`FileAgentMemoryStore` still implements `IConversationTranscriptStore`. Its on-disk layout (v2) is two files per key:
`<stem>.json` (memory document, versions, system-prompt snapshot) and `<stem>.history.jsonl` (one JSON line per
chat/transcript record), where `<stem>` is the role id or `scope-v1-<sha256>`. Legacy `chatHistoryJson` /
`transcriptEntriesJson` fields inside the memory document are migrated on first access. `InMemoryAgentMemoryStore`
implements the same memory/chat/transcript and atomic-mutation capabilities without filesystem API. The selected
production backing is never published directly as either memory or transcript, so the raw role key cannot be bypassed
via a DI resolve.

## Timeout & Retry Rule (v1.5.1)

**Timeout:** the interactive UI timeout is enforced by `CoreAiChatService` via UniTask `CancelAfterSlim`
(PlayerLoop-based, WebGL-compatible) as an idle deadline (`LlmRequestTimeoutSeconds`, re-armed by tool activity and
stream chunks). The service keeps the caller's token and the deadlines apart: `AiTaskRequest.CallerCancellationToken` is
the caller's token only, `AiTaskRequest.DeadlineCancellationToken` is the idle deadline joined with an optional host
deadline (the `SendMessageAsync` / `SendMessageResultAsync` / `SendMessageStreamingAsync` overloads that take a
`deadlineToken`), and the operation token links all of them. A deadline that fires while the caller is alive ends the
turn with `LlmOperationTimeoutException` (streaming and buffered) and is recorded as
`AiLlmCompletionOutcome.DeadlineCancellation`; a caller stop stays a cancellation even if a deadline fired too. With
`COREAI_LLM` the pipeline also wraps every client in `TimeoutLlmClientDecorator`, which applies a request timeout off
`ICoreAISettings.LlmRequestTimeoutSeconds` on both the streaming and non-streaming paths (belt-and-braces for hosts that
call the pipeline outside the chat service). In Unity, `LlmPipelineInstaller` injects
`UnityMainThreadLlmAsyncMarshaler`, so the portable deadline is also driven by the PlayerLoop instead of
`CancellationTokenSource.CancelAfter`. See [`STREAMING_ARCHITECTURE.md`](STREAMING_ARCHITECTURE.md) §8.

**Retries:** the orchestrator never retries a transport failure with its own counter. Transport retries happen in three
bounded places:

- `MeaiOpenAiChatClient` (the HTTP adapter) retries one transient HTTP 408 / 429 / 5xx, honouring `Retry-After` (or a
  retry window in the error body); when a streamed call still fails it makes one non-streaming completion for the same
  turn, then surfaces the typed error.
- `LoggingLlmClientDecorator` retries a buffered (non-streaming) call that failed with `RateLimited` or
  `BackendUnavailable`, with exponential backoff or the provider's retry hint, up to
  `CoreAISettingsAsset.MaxLlmRequestRetries` (default 1).
- `RetryingStreamingLlmClientDecorator` (`COREAI_LLM`) retries a *streaming* call, but only before the stream commits
  any content, so a mid-stream failure is never silently restarted.

The decorators receive the Unity marshaler for PlayerLoop-driven retry delays in WebGL. With `COREAI_LLM`,
`LlmPipelineInstaller` composes the chain as `Timeout( Logging( RetryingStreaming( routed ) ) )`; without it, as
`Logging( routed )`. No retry or fallback decorator replays a request after its caller cancelled; the fault propagates
as that cancellation.

**Context-length retry:** in addition to network retries above, **`AiOrchestrator.RunTaskAsync`** may issue bounded
additional LLM calls when the completion result carries **`ContextLengthExceeded`**, after rebuilding prompts with
progressively tighter history compaction.

**Error propagation:** `CoreAiChatService` does not swallow exceptions; `CoreAiChatPanel` catches them and splits the
failure between **two audiences** via **`LlmErrorPresentation`** (portable core):

- **Player** — `ToUserMessage(ex)` in the chat bubble: a message the backend authored for the player wins (parsed out of
  `LlmClientException.ProviderErrorBody`), otherwise a phrase for the typed `LlmErrorCode`. JSON bodies, stack traces
  and over-long text never reach the transcript, and a `401` body is never shown (providers echo the submitted key back
  in it).
- **Log** — `ToDiagnosticText(ex)` plus the exception itself: typed code, HTTP status, retry hint, raw provider body
  (redacted for `401`) and stack trace.

Override `CoreAiChatPanel.ResolveErrorMessage(Exception)` / `ResolveStreamErrorMessage(string)` to localize or re-route
the player-facing text; the log line is written first, so an override cannot hide diagnostics.

**Timeout vs cancellation.** `LlmCancellation` (portable core) decides how an interrupted request is classified, and
every layer applies the same rule:

- **Caller token cancelled:** every fault is the caller's cancellation (`LlmErrorCode.Cancelled`, error text
  `cancelled`) — an `OperationCanceledException`, a library timeout, a typed `LlmClientException`, an untyped transport
  fault, a failed result or a terminal error chunk alike. This holds for the user-facing code, the completion metrics
  and `CircuitBreakerLlmClientDecorator` (which records no verdict and releases its half-open probe slot). A layer that
  must throw after a caller cancel throws an `OperationCanceledException` with the fault attached as `InnerException`
  (`LlmCancellation.WrapAsCancellation`; `LlmCancellation.FindClientException` finds it again).
- **Caller token alive:** `LlmOperationTimeoutException` (also inside an `AggregateException`) is a `Timeout`; any other
  `OperationCanceledException` is `Cancelled` (someone else stopped the work: `CoreAi.StopAgent`, a scope, a disposed
  orchestrator); anything else is classified by the layer itself (typed code, else `ProviderError`).
- **Metrics:** a terminal timeout — thrown, or a `Timeout` chunk from `TimeoutLlmClientDecorator` on the streaming
  path — is recorded as `DeadlineCancellation`; a library timeout after the caller already cancelled counts as the
  caller's cancellation.
- **Endpoint health** is the one consumer that still looks at the raw fault
  (see [RUNTIME_BACKEND_SWITCHING](RUNTIME_BACKEND_SWITCHING.md)): a permanent refusal (`AuthExpired`,
  `PaymentRequired`) is reported even when a caller cancel raced it; transport, timeout and provider faults after a
  caller cancel are not.

In the chat panel a turn that ends interrupted goes to exactly one of two hooks: `ResolveTimeoutMessage(false)` for a
library timeout (`LlmOperationTimeoutException`, or a terminal `LlmErrorCode.Timeout` chunk while the caller's token was
alive) or a fired host deadline, and `ResolveCancelledMessage()` for every cancellation — the external caller's token,
the panel's own stop source, or `CoreAi.StopAgent` from elsewhere. The default cancelled text is `null`, so a cancelled
turn adds nothing to the transcript; a UI Stop reaches neither hook. The log line is
`[CoreAiChatPanel] Turn interrupted (reason=timeout|cancelled)`. `SubmitMessageFromExternalResultAsync` reports the same
split in `Completion.ErrorCode`. A host that runs its own deadline passes it as
`CoreAiChatExternalSubmitOptions.DeadlineCancellationToken`: the panel hands it to `CoreAiChatService` separately, so it
stops the turn and is reported as a timeout — in the panel and in the metrics — while the caller's token is alive. A
deadline armed on the caller's token itself is indistinguishable from a stop and is reported as a cancellation. An
already-elapsed deadline admits nothing: the string API `SubmitMessageFromExternalAsync` adds no user bubble, raises no
`OnUserMessageSent`, makes no service call, shows `ResolveTimeoutMessage(false)` once and returns `null`; with an
already-cancelled caller it does nothing at all. The typed API rejects both before admission with `Timeout` /
`Cancelled`. When a hook runs, the base class has already released the busy flags, the typing indicator and the
streaming bubble.

## Test Integrity Rule

See also `Assets/CoreAiUnity/Tests/README.md` for the full EditMode + PlayMode test requirements.

Tests must measure whether the system under test works. They must not rescue the implementation or the model with
answer-shaped hints after a failure.

- Prompts and fixtures should describe the user/game goal in domain language. They may mention a capability only when
  that capability is the actual feature under test, but they must not dictate exact tool payloads, exact Lua bodies,
  exact response text, or private expected values unless the test is explicitly a parser, serializer, repair, or
  deterministic extraction fixture.
- A retry may handle infrastructure only: model startup, transport retry, rate-limit/backoff, or a fresh user turn that
  a real player could reasonably send. A retry must not say "previous answer failed; now call this exact tool with these
  exact arguments".
- Assertions must verify resulting state, emitted commands, tool traces, memory contents, or UI output. Avoid asserting
  exact natural-language text from a real LLM; assert the semantic fact that matters.
- Tool-backed integration tests must prove the tool-backed behaviour actually happened. A Lua test should require a
  completed `execute_lua` trace or the runtime Lua state it produced; a memory test should require the memory tool or
  persisted memory contract; a merchant/economy test should require the economy state change. Do not accept prose,
  memory-only text, or final JSON as a substitute for the tool/runtime contract under test.
- Forced tool choice is allowed only when the test explicitly validates a specific tool binding/execution path. It must
  not be used in tests that claim to measure whether the model autonomously chooses the correct tool.
- Mandatory live-model PlayMode should contain the strongest representative scenario for each behaviour. Long
  duplicates, same-path variants, and exploratory stress probes should be `[Explicit]` targeted tests with their
  diagnostic purpose documented, so the full suite remains a stable product gate rather than a stochastic benchmark
  collection.
- Timeout is diagnostic data. Medium single-turn live-model tests should use 120 seconds. Complex tool, SkillSet,
  crafting, Lua, or multi-agent turns should use 240 seconds. Do not exceed 600 seconds without a separate investigation
  note. If a test hits timeout, first inspect whether the prompt, routing, tool schema, cancellation path, or model
  reasoning mode is wrong; do not blindly raise the timeout.
- EditMode and stubbed PlayMode tests may use exact strings and exact payloads only when the exact bytes are the
  contract under test: parser extraction, JSON repair, serialization, migration, deterministic sandbox execution, or
  regression fixtures. Keep those tests clearly named and separate from live-model verification.
- Integration tests should not assert implementation details that are not part of the public contract. If a test needs
  an exact internal call sequence, prefer a narrower unit/parser test or add a trace contract that makes the sequence
  observable.

## WebGL Rule

`LocalModel` cannot use native LLMUnity in WebGL. WebGL projects should use `ServerManagedApi` for production, or
`ClientOwnedApi` only for local/dev scenarios where key exposure is acceptable. Timeout and retry delays in WebGL use
UniTask PlayerLoop scheduling through `UnityMainThreadLlmAsyncMarshaler`; `CancellationTokenSource.CancelAfter` and
finite `Task.Delay` are not functional in Emscripten.

**HTTP LLM on WebGL player:** Unity forbids `System.Net` / `HttpClient` in browser builds. When
**`CoreAISettingsAsset.WebGlNativeStreaming`** is **`true`** (the default), **`MeaiLlmClient.CreateHttp`** uses
**`WebGlCompositeOpenAiTransport`**: streaming requests go through **`FetchSseOpenAiTransport`** +
**`CoreAiSseFetch.jslib`** — real incremental **`fetch`** SSE (see [`HTTP_TRANSPORT_SPEC.md`](HTTP_TRANSPORT_SPEC.md)) —
and non-streaming requests through **`UnityWebRequestOpenAiTransport`**. When **`false`**,
**`UnityWebRequestOpenAiTransport`** alone is used — it does not deliver incremental SSE; **`MeaiOpenAiChatClient`** may
use **non-streaming** completion and **simulate** streaming updates. Cross-origin APIs need **CORS** (see [
`TROUBLESHOOTING.md`](TROUBLESHOOTING.md) § WebGL).

**Lua on WebGL player:** runtime Lua execution through **`LuaCsSecureEnvironment`** (Lua-CSharp,
`com.neoxider.coreaimods`) is supported on WebGL player builds whenever `COREAI_LUA` is compiled in.
`ICoreAISettings.EnableLuaOnWebGl` is obsolete: nothing reads it, and a WebGL build without Lua leaves the mods scope
out. The Full `unity_*` reflection tier is granted only by `CoreAiModsLifetimeScope.FullLuaAccessEnabled`; keep it off
in browser builds. Lua-CSharp is a managed, AOT-safe VM; the package `link.xml` preserves `Lua`, `Lua.Annotations` and
`CoreAI.Mods`, because binding trampolines and registered game callbacks are reached generically and would otherwise be
stripped at Managed Stripping Level Medium or higher.

**Local-model capability boundary:** unsupported players do not register `ILlmAgentProvider` or
`LlmUnityAutostartEntryPoint`. `LocalModel` resolves to an actionable failure client (`UnsupportedLocalModelLlmClient`),
while HTTP and
Offline composition and runtime hot-swap remain valid without a local provider. The Hub removes new
local-model choices, disables a persisted local selection, and displays
`LocalModelPlatformSupport.BrowserUnavailableMessage` instead of misclassifying the result as merely
"no live scope".

**LLMUnity build containment:** the installed LLMUnity package has an eager native initializer that
can execute before CoreAI runtime composition. For unsupported targets, CoreAI therefore removes
LLMUnity behaviours from staged scene copies and replaces `LLMUnitySetup.InitializeOnLoad` only in the
current build's reported `Temp/StagingArea/Data/Managed/undream.llmunity.Runtime.dll`. The build
callback rejects persistent Bee caches, fails closed when the current staging assembly is absent, and re-opens the
written DLL to
assert that the initializer contains only `ret`. It never patches Assets, Packages,
`Library/ScriptAssemblies`, `Library/PackageCache`, or general Bee/player-script caches. Supported
native targets bypass both scene stripping and assembly rewriting.

**Runtime late-host containment:**
[`CoreAiWebGlLlmUnitySceneGuard`](../Runtime/Source/Features/WebGl/CoreAiWebGlLlmUnitySceneGuard.cs) is
installed automatically on an unsupported player and disables loaded LLMUnity behaviours without
disabling unrelated components on their GameObjects. It rescans scene loads and later frames, but it
cannot intercept an arbitrary third-party `Awake` or static initializer before that code runs. The
Editor Cecil pass is consequently a build-compatibility containment layer, not the ideal
RUNTIME-first primary design. Removing that debt requires an upstream platform gate, an
unsupported-target assembly split, or a maintained LLMUnity fork; see `KNOWN_ISSUES.md`.

**VContainer / IL2CPP:** `CoreServicesInstaller` registers **`IAiGameCommandSink`** with an explicit factory so player
builds do not require constructor reflection on `MessagePipeAiCommandSink`. The package ships **`link.xml`** at
`Assets/CoreAiUnity/link.xml` (it preserves `CoreAI.Core`, `CoreAI.Source`, `CoreAI.Mods`, the Roblox API assemblies and
`VContainer`, among others). EditMode guard: `CoreServicesInstallerEditModeTests`.

**Async continuations (split by layer):** outside WebGL, `QueuedAiOrchestrator`, `SmartToolCallingChatClient` and the
buffered call in `LoggingLlmClientDecorator` await the inner LLM call with **`ConfigureAwait(false)`**; WebGL players
keep the Unity context on those awaits. `AiOrchestrator`, `ToolExecutionPolicy`, `MeaiOpenAiChatClient`,
`HttpClientOpenAiTransport`, `FetchSseOpenAiTransport`, `MeaiLlmClient` and `RoutingLlmClient` never use
`ConfigureAwait(false)`: a WebGL player has a `SynchronizationContext` but no thread pool, so a context-free
continuation would never run. Because a tool body can still resume off the main thread, **`ToolExecutionPolicy`** routes
each **`AIFunction.InvokeAsync`** through **`ICoreAISettings.ToolInvocationMarshaler`**: pass-through in Core;
**`CoreAISettingsAsset`** supplies **`UnityMainThreadLlmAsyncMarshaler`**, which **`UniTask.SwitchToMainThread`s** in
Play Mode and built players. In the Editor with **`!Application.isPlaying`** (Edit Mode) the marshaler runs the tool
body **inline** (no player-loop hop) so **`Task.Wait` / `.Result`** on the editor managed main thread cannot deadlock.
In Editor Play Mode, **`RuntimeInitializeOnLoadMethod` (BeforeSceneLoad / AfterSceneLoad)**,
**`Application.onBeforeRender`**, and **`EditorApplication.update`** prime the Editor **`Application.isPlaying`
mirror**, reducing stale **`0`** during Test Runner and low-render-loop situations. Off the mirrored main thread the
marshaler uses **`_editorMirrorIsPlaying != 1`** to decide **inline** (so unknown **`-1`** inlines and **Edit Mode**
stacks that **`Task.Run(...).Wait()`** on the main thread do not deadlock on **`SwitchToMainThread`**).
**`MeaiOpenAiChatClient`** delegates HTTP I/O to **`IOpenAiHttpTransport`**; **`UnityWebRequestOpenAiTransport`** awaits
**`UnityWebRequestAsyncOperation.completed`** instead of polling. **`CoreAiChatPanel`** may
**`UniTask.SwitchToMainThread`** or **`Task.Yield`** for UI repaint where documented.

## Background work on every platform

`CoreAI.Core` defines `IWorkScheduler`, `IWorkItem` for resumable managed work, and `IRangeKernel` for independent
ranges. A plain .NET host can supply `ThreadPoolWorkScheduler.Default` or call
`SlicedWorkScheduler.PublishCompleted()` and then `Pump(budget)` once per tick. The pool scheduler honors captured
contexts. The sliced host drains a continuation queue during publication, including callbacks registered after
publication and posts from `Task.Yield()`. Keep each step or range bounded. A zero budget runs one step.

Unity hosts supply `UnityWorkScheduler` from the main thread. In native players and Editor Play Mode, the adapter
runs detached managed work on the .NET thread pool. Web runs managed work in PlayerLoop slices. `ForceSliced`
selects slices on any platform. The adapter uses native jobs for registered Burst kernels when available and
slices Burst kernels when registration or the job backend is unavailable. For each new Burst kernel, add an assembly
`RegisterGenericJobType` for `BurstRangeJob<YourKernel>` and pass the declaring assembly to
`UnityWorkScheduler.RegisterBurstKernel<YourKernel>()` at startup. `IBurstRangeKernel` implementations use
native result data for domain failures. Set the slice budget with `FrameBudget`. Web Burst workers require Unity 6.4 or later and
native Web multithreading. [Unity Web multithreading guide](https://docs.unity3d.com/6000.4/Documentation/Manual/web-multithreading-burst.html)

Capture Unity objects, Lua state and live Rbx instances on their owning thread. Workers take detached data.
Keep unmanaged buffers alive and exclusively owned through the await, including on cancellation. Unity dispatches
success, faults, and cancellation through its main-thread queue. A scheduled Unity job or an active worker
finishes using its data before session cancellation reaches the caller. The queue logs a throwing callback once and
proceeds with later callbacks. Await the scheduler's `ValueTask` directly. Code reachable on Web must preserve
the await context, including Task wrappers around `CoreAiWork`. Keep `ConfigureAwait(false)` out of those
callers. Managed exceptions propagate with their original type. Registered Burst ranges attach their
completion observer before scheduling and report registration or scheduling failures through the awaitable.

Warmed CoreCLR measurements show 32 bytes per native thread-pool dispatch process-wide and zero bytes for
slice compute and publication. Caller async state machines and Unity player runtimes have their own costs.
World package checkpoints capture live state on its owning thread. Native checkpoints run detached package
proof and compression on the worker before handing completed data back to the owner. Native forced-sliced
checkpoints advance in PlayerLoop units. On a finish-now request, the native encoder hands off after any
unit already running, then finishes on the calling thread without waiting for Update. Web checkpoints use
the original proof, frame pacer, and finish-now path. The encoder feeds ZIP deflate
at most 4 KiB of input per write. `ZipArchive` writes and entry close are synchronous and cannot be
paused partway through a call. Keeping the same input boundaries also preserves archive bytes on
runtimes whose deflate output depends on write sizes.

## Audit Log

The append-only audit log records every LLM request/response, tool call, and world mutation event to a single
SHA-256-chained JSONL file. Entries carry `prevHash`/`hash` so the chain detects accidental corruption and reordering
(an unkeyed integrity checksum, not tamper-proof against the file owner; an opt-in keyed HMAC chain is available — see
`AUDIT_LOG.md`).

- **Portable core** (`CoreAI`): `IAuditLog`, `AuditEntry` (struct with `AuditEntryKind` discriminator), `AuditHash`,
  `AuditContext` (traceId-keyed prompt hash + model cache).
- **Unity layer** (`CoreAiUnity`): `AuditLogWriter` (background flush loop, rotation at 50 MB), two interceptors that
  subscribe to the existing MessagePipe events (`LlmAuditInterceptor`, `ToolCallAuditInterceptor`), and the
  `AuditedWorldCommandExecutor` decorator over `CoreAiWorldCommandExecutor` (applied by `WorldCommandsInstaller`).
- **Activation:** `CoreServicesInstaller.RegisterCore` → `AuditLogInstaller.RegisterAuditLog()` — no setup needed after
  install.
- **Zero main-thread blocking:** `IAuditLog.Record()` enqueues; the writer flushes every ~500 ms on a background loop.
- **Design:** [AUDIT_LOG.md](AUDIT_LOG.md).

## Source code documentation and comments

Applies to **`Assets/CoreAI`** (portable) and **`Assets/CoreAiUnity/Runtime`** unless noted.

- **Language:** All source-code documentation is **English-only**: public XML documentation (`///`), member summaries,
  inline implementation remarks, `TODO`/`HACK` notes, and region labels. XML comments must describe intent and contract
  in domain terms; avoid mechanical phrases such as `Gets or sets X`, `Stores X`, or `Represents X`.
- **Product-facing strings:** In-game prompts, Inspector **tooltips** localized for a shipped locale, sample dialogue,
  etc. **do not** need to match this rule; only **developer-facing** artifacts in `.cs`.
- **Allowed comment forms:** `///` XML documentation, **`// WHY:`** (the reason behind a non-obvious decision),
  **`// TODO:`** (planned follow-up) and **`// HACK:`** (an invariant or constraint callers must respect). Prefer a
  **short** phrase after the keyword.
- **Other `//` comments:** no narrative or change-description comments in production runtime code; if the code is clear,
  write no comment. **`Tests`** (`Assets/*/Tests`) may retain richer comments for Arrange/Assert clarity.
- **Regions** (`#region`) are optional; keep **English** labels if used.
