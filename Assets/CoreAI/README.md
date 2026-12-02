# CoreAI Core (`com.neoxider.coreai`)

An engine-free C# library that turns a chat model into an agent your application controls: roles and
prompts, C# tools the model may call, multi-document skills, scoped memory, provider routing, and a
streaming turn loop that executes tool calls while the model is still generating.

No `UnityEngine`. The assembly definition declares `noEngineReferences: true`, and the same sources
build as a plain `netstandard2.1` DLL through [`tools/portable`](../../tools/portable/README.md).

Hosts supplying multiple players should start with [multiplayer sessions](../../Docs/CoreAI/MULTIPLAYER_SESSIONS.md): an
actor, connection session, persistence partition and role have different purposes. Players may share a role. Supply the
admitted `ActorContext` on each request, and use actor/session cancellation for a player stop; global role/scope
operations are administrative. The host owns authentication, admission and view lifetimes.

Hosts that reuse a role's conversation store across logical sessions can set
`AiTaskRequest.TurnCommitGuard`. Implement `IAiTurnCommitGuard.TryCommit` with the same lock the host
uses to revoke the session, invoke the action synchronously only while active, and return whether it
ran. Revoke before clearing or reassigning the store, then release the lifetime lock before clearing
or calling cancellation callbacks. Pass cancellation separately so transport and already-running tools
can stop. A revoked turn cannot append its transcript, publish its command, or start a marshaled tool.
Tools that await before their own side effects must still honor the request's cancellation.

Built-in summary stores also guard publication of a deferred summary. A custom asynchronous summary
store used with guarded turns must expose `ITransactionalConversationSummaryStore` and supply the
guard-aware `ConversationSummaryTransaction` callback. Guard only the final compare-and-save
mutation, after any asynchronous preparation. Requests that omit the guard use ordinary orchestration.

For an internal result based on a role's conversation, set `AiTaskRequest.IsEphemeral` and call
`RunTaskResultAsync` directly. Keep the role's prompt and put turn-local instructions in
`RequestSystemInstructions` so they follow the transcript. Use the ordinary turn's `AllowedToolNames`
to preserve the same provider definitions. If that turn requires a specific tool, set `RequiredToolName`
to its name to match the first provider request. CoreAI sends native definitions in the same order as
declaration-only functions with `tool_choice: "none"`. Text-only endpoints keep their stable textual
contract and omit native fields. Neither channel can invoke a tool in this mode.

The caller still receives the result and diagnostics. For live history, CoreAI uses the role's ordinary
compaction and memory projection policies. These can include an auxiliary compaction request when the
role enables it. CoreAI discards the resulting summary and projected memory changes and skips
transcript writes and game command publication. The projected prompt can change as conversation or
context budgets advance. Measure cache reuse with the target provider.

Hosts that switch tool scopes can install `ToolSchemaCaptured` on an ordinary `AiTaskRequest` or
`LlmCompletionRequest`. The MEAI adapter reports the final ordered declarations immediately before
the first provider call. Keep the latest snapshot under the owning session or turn guard. Supply it
as `ToolSchemaOverride` on a service request to replay those exact declarations with tool choice
disabled and without rebinding runtime tools. A captured empty snapshot explicitly replays no
declarations. The host owns the snapshot lifetime and any deferred handoff.

When the host owns a retired transcript, pass it through `ChatHistoryOverride`. CoreAI keeps its
chronological order within the role's message and token budgets. An empty list omits conversation
history. Any supplied list implies an ephemeral turn and excludes the live transcript and summary.
The role's separately stored memory remains available. Keep the list unchanged until the turn completes.

See the [changelog](CHANGELOG.md) for release history and the
[Gateway Client guide](../../Docs/CoreAI/GATEWAY_CLIENT.md) for server-managed requests.
Portable [code-editing contracts](../../Docs/CoreAI/CODE_EDITOR.md#replaceable-ports) also let a
plain .NET host compose its own language, interpreter and view.

---

## Who this is for

| You are building                                                           | What you take                                                             | Notes                                                                                                             |
|----------------------------------------------------------------------------|---------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------|
| A **Unity game** — NPCs, an AI teacher, agents that change a running world | this package **+** [`com.neoxider.coreaiunity`](../CoreAiUnity/README.md) | The Unity layer adds DI, chat UI, persistence, LLMUnity, WebGL transports.                                        |
| A **plain .NET application** — CLI, desktop, worker                        | this package **only**, as a DLL                                           | See [`tools/portable`](../../tools/portable/README.md) and the [console sample](../../examples/dotnet/README.md). |
| A **server-side agent**                                                    | this package **only**                                                     | You own hosting, credentials, storage and concurrency; the library owns the turn.                                 |

If your host is not Unity, nothing here pulls Unity in. If your host *is* Unity, this package is still
the part that holds the logic — the Unity layer is adapters around it.

---

## Quick start

**A plain .NET host, no Unity.** Reference the portable project and run one turn with a tool and a
two-document skill. Every type and signature below is the one used by the compiled
[console sample](../../examples/dotnet/Program.cs). The tool's lambda is wrapped in an explicit
`Func<...>` so the same line also compiles in Unity, which uses C# 9 (a bare lambda passed to a
`System.Delegate` parameter fails there with CS1660).

```xml
<ItemGroup>
  <ProjectReference Include="../CoreAI/tools/portable/CoreAI.Core.csproj" />
</ItemGroup>
```

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

Dictionary<string, int> stock = new(StringComparer.OrdinalIgnoreCase) { ["iron"] = 12, ["wood"] = 30 };

DelegateLlmTool getStock = new("get_stock", "Read stock by item id: iron or wood.",
    new Func<string, string>(item => stock.TryGetValue(item, out int count) ? $"{item}: {count}" : "Unknown item."));

SkillSet inventory = SkillSet.FromTextParts("Inventory", "Read the application's supply stock.",
    new KeyValuePair<string, string>[]
    {
        new("SKILL.md", "Read references/items.md for item ids, then call get_stock."),
        new("references/items.md", "iron = pig iron bars; wood = timber planks.")
    }, getStock);

IReadOnlyList<SkillSet> skills = new[] { inventory };
ILlmTool[] tools = { ReadSkillLlmTool.Create(skills), CallSkillToolLlmTool.Create(skills) };

ChatOptions options = new()
{
    Tools = tools.Select(tool => (AITool)((IAIFunctionLlmTool)tool).CreateAIFunction()).ToList()
};
OpenAiHttpOptions http = new()
{
    ApiBaseUrl = Environment.GetEnvironmentVariable("COREAI_ENDPOINT"),
    ApiKey = Environment.GetEnvironmentVariable("COREAI_API_KEY") ?? "",
    Model = Environment.GetEnvironmentVariable("COREAI_MODEL"),
    RequestTimeoutSeconds = 60
};
CoreAISettingsOptions settings = new() { MaxToolCallRoundtrips = 8, DefaultToolTimeoutMs = 5000 };

using SmartToolCallingChatClient client = new(
    new MeaiOpenAiChatClient(http), NullLog.Instance, settings, false, tools, "Quartermaster");

ChatMessage[] messages =
{
    new(ChatRole.System, "You are a quartermaster. Read the relevant skill before calling a tool.\n"
        + SkillSet.BuildCatalog(skills)),
    new(ChatRole.User, "How much iron is in stock?")
};

ChatResponse response = await client.GetResponseAsync(messages, options, CancellationToken.None);
Console.WriteLine(response.Messages.Last(message => message.Role == ChatRole.Assistant).Text);
Console.WriteLine($"Tool calls executed: {client.LastExecutedToolCalls.Count}");
```

Point `COREAI_ENDPOINT` at any OpenAI-compatible API with native tool calling (LM Studio, Ollama,
vLLM, a hosted provider). Nothing selects a model or a provider for you.

Run the finished version:

```powershell
dotnet run --project examples/dotnet/CoreAI.ConsoleSample.csproj -- "How much iron is in stock?"
```

In Unity you normally do not assemble the pipeline by hand — see the
[Unity quick start](../CoreAiUnity/README.md#quick-start). There the player's agent answers in three lines:

```csharp
string answer = await CoreAi.Agent.AskAsync("Build a red tower next to me");
await foreach (string text in CoreAi.Agent.StreamAsync("Explain the last mod")) Debug.Log(text);
string idea = await CoreAi.Agent.AskAsync("Name this level", new AgentAskOptions { UseSession = false });
```

`CoreAi.Agent` is a `CoreAiAgent` from this package over a Unity port; a plain .NET host builds the same object over
an orchestrator with `new CoreAiAgent(new OrchestratorAgentPort(orchestrator, policy, memoryStore, identity))`. See
[AGENT_BUILDER, CoreAi.Agent](Docs/AGENT_BUILDER.md#coreaiagent-the-players-agent-from-code).

---

## What is in this package, and what is not

Always present in this assembly:

- **Agents** — `AgentBuilder` (fluent, ~26 options) → `AgentConfig` → `AgentMemoryPolicy`.
- **Tools** — `ILlmTool` with the binding interfaces `IAIFunctionLlmTool` / `IAIFunctionsLlmTool`,
  `DelegateLlmTool`, `MemoryLlmTool` (backed by `MemoryTool`), `WaitLlmTool`.
- **Skills** — `SkillSet`, `SkillSection`, `read_skill`, `call_skill_tool`, `manage_skills`.
- **Memory and context** — `AgentMemoryScope`, the `Scoped*StoreDecorator` family,
  `CheckpointConversationContextManager` (append-only history, frozen-summary compaction),
  `ToolLoopCompaction`, `IContextBudgetPolicy`, `IConversationSummaryStore`.
- **Orchestration** — `IAiOrchestrationService`, `AiOrchestrator`, `QueuedAiOrchestrator`.
- **LLM plumbing** — routing contracts and `LlmRouteResolver`, `ILlmEndpointRegistry`, the timeout,
  logging and client-limited decorators, `LlmCancellation` (the one rule that keeps a caller's
  cancellation from being reported, retried or counted as a timeout or an outage).
- **Audit contracts** — `IAuditLog`, `AuditEntry`, `AuditHash`.

Compiled only when `COREAI_LLM` is defined (the portable DLL defines it; in Unity it is a project
scripting define):

- `ToolExecutionPolicy` (timeouts, duplicate detection, required-argument and argument-type checks
  before the body runs, retry-with-feedback, tool-name repair, bounded parallelism).
- `MeaiOpenAiChatClient` (OpenAI-compatible HTTP + SSE) over `HttpClientOpenAiTransport`, and
  `SmartToolCallingChatClient`.
- The retrying streaming decorator and an opt-in circuit-breaker decorator (not composed by the Unity
  pipeline; hosts add it).

Deliberately **not** here: Unity UI and DI, file-backed Unity stores, LLMUnity, the Lua sandbox, the
MCP server, the Mirror transport. Those ship as separate packages so the core stays engine-free.

| Optional package               | Add it for                                              | Without it                                                               |
|--------------------------------|---------------------------------------------------------|--------------------------------------------------------------------------|
| `com.neoxider.coreaiunity`     | Unity host: DI, chat UI, persistence, WebGL transports  | Core still works in any .NET host                                        |
| `com.neoxider.coreaimods`      | Lua sandbox, `execute_lua` / `manage_mods`, mod runtime | No Lua; nothing in the base references it                                |
| `com.neoxider.coreaihub`       | Built-in Hub window                                     | `HubPageRegistry` still lives in this package; you render pages yourself |
| `com.neoxider.coreaimcp`       | In-game MCP server                                      | No MCP endpoint; leaf package, nothing depends on it                     |
| `com.neoxider.coreaimirror`    | Mirror networking transport                             | Assemblies carry `defineConstraints: ["MIRROR"]` and never build         |
| `com.neoxider.coreaibenchmark` | PlayMode game-creation benchmark                        | Only the benchmark scenarios disappear                                   |

Two project-level scripting symbols gate provider and Lua code paths, both **opt-in and absent by
default**: `COREAI_LLM` (provider-backed HTTP/MEAI/LLMUnity) and `COREAI_LUA`. The positive-opt-in
contract is enforced by `tools/check_positive_module_opt_in.py`, and CI builds a four-leg matrix (`core` / `llm` /
`lua` / `full`).

---

## Building it as a DLL

```powershell
dotnet build tools/portable/CoreAI.Core.csproj -c Release
```

Output: `tools/portable/bin/Release/netstandard2.1/CoreAI.Core.dll`. The project compiles
`Assets/CoreAI/Runtime/Core/**/*.cs` with no exclusions and no Unity reference — a stray
`using UnityEngine;` in the core breaks this build, which is the first job in CI.

Full instructions, dependency pinning and the "what your app must supply" list:
[`tools/portable/README.md`](../../tools/portable/README.md).

---

## Properties worth knowing about (each verifiable)

**Tool calls execute while the model is still generating.** On the native tool-call channel,
`MeaiLlmClient.CompleteStreamingAsync` hands each `FunctionCallContent` to
`ToolExecutionPolicy.ExecuteStreamedAsync` as its deltas arrive, rather than waiting for the turn to
assemble. Proof:
`MeaiStreamingToolCallEditModeTests.CompleteStreamingAsync_NativeToolCallMidStream_ExecutesBeforeStreamEnds`.
Caveat: *text-shaped* tool calls (a small local model emitting JSON in prose) are extracted and run at
the end of each roundtrip, not mid-stream.

**Tool calls run in parallel, with mutations serialized.** Bounded by
`ICoreAISettings.MaxParallelToolCalls` (default 4; `1` = strictly sequential); mutating built-ins are
serialized against each other and result order is preserved. Proof:
`MeaiStreamingToolCallEditModeTests.CompleteStreamingAsync_TwoNativeToolCallsWithParallelLimit_OverlapAndResultsInCallOrder`,
`ToolExecutionPolicyEditModeTests`.

**Generation progress remains separate from the answer.** A proxy can emit
`generation_progress:{phase:processing}` with empty `choices` after receiving actual upstream
reasoning. Only the whitelisted phase becomes an additive `LlmStreamChunk.GenerationInProgress`
marker; embedded reasoning and arbitrary payloads are discarded. The marker has no text, reasoning,
or message boundary. Client-owned endpoints retain the first semantic delta watchdog: comments,
empty role frames, and unrelated JSON cannot disable it. Server-managed endpoints use their configured
request timeout for that window, since a proxy may hide reasoning entirely. Caller cancellation and
the caller's total turn deadline remain authoritative across retries.

Streaming completion requires `[DONE]` or a choice `finish_reason`. An EOF without either raises a
structured failure while preserving already emitted partial output. Error frames also raise a typed
failure with a fixed diagnostic message; provider error payloads are never copied into the exception.
After visible output or executed tools, the existing fallback decorator never switches providers.
Proof: `MeaiOpenAiChatClientSseEditModeTests` (nonsemantic prefix, managed keep-alive, partial EOF,
terminal finish reason, redacted error, metadata-only progress) and
`MeaiLlmClientEditModeTests.CompleteStreamingAsync_GenerationProgress_YieldsAdditiveMarkerWithoutVisibleText`.

**Skills are multi-document, and disclosed in stages.** `SkillSet.FromTextParts` /
`SkillSet.FromFiles` keep each document addressable as a `SkillSection`; `read_skill` returns the entry
document plus an index of the rest, and a second call fetches one section or `all`. The model's schema
cost stays at two meta-tools plus a one-line catalog entry per skill regardless of how many tools a
skill holds. Proof: `SkillSectionDisclosureEditModeTests` (including
`ReadSkill_StagedAnswer_IsSmallerThanTheWholeSkill`), `SkillSetEditModeTests`.

**Memory has real isolation boundaries.** `AgentMemoryScope(tenantId, userId, sessionId, topicId)`
combines with the role id — and optionally an actor id — into one canonical key used by memory, flat
chat, transcript and summary alike. Keys are opaque full SHA-256, so no user identifier lands in a
filename or an error log. Proof: `ScopedAgentMemoryStoreDecoratorEditModeTests` (including
`ScopedKeys_LowercaseGuid_IsNotPersistedInPlaintext`), `AgentMemoryActorScopeKeyEditModeTests`.

**The engine-free claim is a gate, not a wish.**
`dotnet test tools/portable/Tests/CoreAI.Portable.Tests.csproj -c Release`
runs the existing EditMode fixtures against the real `netstandard2.1` DLL with no Unity present, and runs
on every push as the CI job `portable-core`. Run it yourself for the current case count.

---

## Limits — read before you plan around them

- **The core has one file store and no scheduler.** It ships `FileConversationSummaryStore` (rolling
  conversation summaries). Agent memory, chat history and skills need your own `IAgentMemoryStore` /
  `ISkillStore` in a plain .NET host, or they die with the process; the Unity file stores live in
  `com.neoxider.coreaiunity`.
- **`SmartToolCallingChatClient` does not run the tool loop in streaming mode.** Its
  `GetStreamingResponseAsync` passes tool calls through unexecuted and logs that it did. The
  execute-as-you-stream path is `MeaiLlmClient.CompleteStreamingAsync` (Unity layer). Use the
  non-streaming `GetResponseAsync` for a portable tool loop, as the console sample does.
- **`netstandard2.1` is not .NET Framework.** Classic .NET Framework does not implement it. NativeAOT,
  trimming and IL2CPP each need their own check of type preservation and tool binding — compiling is
  not proof.
- **No provider abstraction beyond OpenAI-compatible HTTP.** `MeaiOpenAiChatClient` speaks the
  OpenAI chat-completions shape. Other provider APIs need your own `IChatClient` or a proxy.
- **Nothing measures frame time.** Async hygiene for Unity/WebGL is enforced by the Unity layer's
  guards, not by this package.

---

## Where to go next

| Topic                                   | Document                                                                   |
|-----------------------------------------|----------------------------------------------------------------------------|
| Guide index for this package            | [Docs/README.md](Docs/README.md)                                           |
| Building agents, tools, modes, recipes  | [Docs/AGENT_BUILDER.md](Docs/AGENT_BUILDER.md)                             |
| How `ILlmTool` becomes an `AIFunction`  | [Docs/MEAI_TOOL_CALLING.md](Docs/MEAI_TOOL_CALLING.md)                     |
| Endpoints, profiles, per-role routing   | [Docs/LLM_ROUTING.md](Docs/LLM_ROUTING.md)                                 |
| Writing tools that survive small models | [Docs/TOOL_CALLING_BEST_PRACTICES.md](Docs/TOOL_CALLING_BEST_PRACTICES.md) |
| Unity host                              | [../CoreAiUnity/README.md](../CoreAiUnity/README.md)                       |
| DLL embedding                           | [../../tools/portable/README.md](../../tools/portable/README.md)           |
| Release notes                           | [CHANGELOG.md](CHANGELOG.md)                                               |

License: [PolyForm Noncommercial 1.0](LICENSE.md) for everything after 7.56.0. Free for non-commercial use; commercial
use of any size needs a commercial licence: neoxider@gmail.com. Releases 7.55.0 and 7.56.0 keep PolyForm Small Business
1.0.0, and earlier releases keep the license they were published under.

## Gateway Client

The optional [Gateway Client](../../Docs/CoreAI/GATEWAY_CLIENT.md) composes server-managed OpenAI-compatible requests
from this portable package alone. It reuses the HTTP/SSE/vision/native-tool protocol, adds scoped dynamic auth and
optional consumed entitlement/usage contracts, and supports plain .NET hosts without Unity. The console sample accepts
--server-managed; model selection can remain on the server. Optional side calls are off by default. Streaming native
tool calls are forwarded; buffered SmartToolCallingChatClient remains the portable tool executor.
