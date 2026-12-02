# 🧠 Agent memory system

## Two memory types

### Type 1: MemoryTool (function call) — EXPLICIT MEMORY

**How it works:**

1. **Microsoft.Extensions.AI (MEAI)** `AIFunction`s run inside CoreAI's tool loop (`SmartToolCallingChatClient` / the
   streaming loop in `MeaiLlmClient`) through `ToolExecutionPolicy`
2. `MemoryTool.CreateAIFunction()` creates the `AIFunction` (exposed to a role through `MemoryLlmTool`)
3. The model calls the function using a **single JSON format**:
   `{"name": "memory", "arguments": {"action": "write", "content": "..."}}`
4. `ToolExecutionPolicy` validates the arguments and runs `MemoryTool.ExecuteAsync()`
5. On the next request the orchestrator sends the memory as ordered **tail messages** of the chat history (`## Memory`),
   never inside the cacheable system prompt

**Pipeline:**

```
LLM request (ILlmClient → OpenAiChatLlmClient, HTTP API or LLMUnity's local server)
                    ↓
            [Model: {"name": "memory", "arguments": {...}}]
                    ↓
            ToolExecutionPolicy → AIFunction (MemoryTool) executes
                    ↓
            [Tool result returned to the model]
                    ↓
            Final response → AiOrchestrator
```

**Supported actions (single format):**

```json
{"name": "memory", "arguments": {"action": "read"}}
{"name": "memory", "arguments": {"action": "write", "content": "Craft#1: Iron Blade damage:45"}}
{"name": "memory", "arguments": {"action": "append", "content": "Craft#2: Steel Longsword damage:72"}}
{"name": "memory", "arguments": {"action": "clear"}}
{"name": "memory", "arguments": {"action": "str_replace", "old_text": "damage:45", "new_text": "damage:50"}}
{"name": "memory", "arguments": {"action": "insert", "anchor": "Crafts:", "content": "Craft#3: Frost Axe damage:61"}}
{"name": "memory", "arguments": {"action": "delete", "old_text": "obsolete fact"}}
{"name": "memory", "arguments": {"action": "rename", "old_text": "Crafts", "new_text": "Craft History"}}
```

Granular edits operate on the canonical `AgentMemoryState.Memory` document that prompt assembly and inspectors already
read. Edits are exact and case-sensitive:

- `read`: returns the current memory document with its latest version number.
- `append`: adds `content` on a new line; a line that is already present is not added twice.
- `str_replace`: replaces the first exact `old_text` with `new_text` (or `content`). Set `replace_all: true` to replace
  every exact match.
- `insert`: adds `content` before a 1-based `line`, after the first line containing `anchor`, or at the end when neither
  is supplied.
- `delete`: removes the first exact `old_text` (or `content`). Set `replace_all: true` to remove every exact match.
- `rename`: renames the first leading section/key label `old_text:` or `# old_text:` to `new_text:` (or `content:`).

Every successful memory mutation records a bounded audit snapshot on `AgentMemoryState.Versions` (the newest 30 by
default, `AgentMemoryState.DefaultMaxMemoryVersions`): version number, UTC timestamp, action, full `contentAfter`, and a
short size-delta note. Stores that preserve the full `AgentMemoryState` retain those snapshots; custom stores can
persist them alongside `Memory`. Use the `AgentMemoryStoreExtensions` methods `store.ListVersions(roleId)` to inspect
retained snapshots and `store.Revert(roleId, version)` to restore one; revert itself creates a new version.

Two levels of "clear": the model-facing `memory(action=clear)` is a **versioned mutation** — it empties only the memory
**document** (`MemoryMutationPlan.Change("")`), so the row survives with empty memory plus a rollback version (see
`ListVersions`/`Revert`) and chat history/transcripts survive; the model cannot erase the user's conversation record.
The store-level `IAgentMemoryStore.Clear(roleId)` is a harder reset that also drops the version history and the
system-prompt snapshot: on `FileAgentMemoryStore` it **deletes the role's memory document** (`<stem>.json`) and leaves
the conversation file (`<stem>.history.jsonl`) untouched. An unreadable memory document is deleted too, so `Clear` is
also the way to give a role working memory back after its file was corrupted. Chat is cleared separately with
`ClearChatHistory(roleId)`.

**When to use:**

- ✅ A game's own crafting role — craft history
- ✅ Creator (example role) — design decisions
- ✅ Agent — saved Lua formulas
- ✅ Analyzer — recommendations and observations

**Default configuration:**

```csharp
// AgentMemoryPolicy enables MemoryTool for every built-in role except PlainChat.
// PlainChat / SmartChat are built-in chat roles: PlainChat has MemoryTool off; SmartChat has it on; both persist ChatHistory.
AgentMemoryPolicy policy = new AgentMemoryPolicy();

// Disable for a specific role
policy.DisableMemoryTool("AINpc");

// Enable for all
policy.SetMemoryToolForAll(enabled: true);

// Configure default action per role (every built-in role defaults to Append)
policy.ConfigureRole("Crafting", defaultAction: MemoryToolAction.Append); // a game's own role
policy.ConfigureRole("Analyzer", defaultAction: MemoryToolAction.Write);
```

---

### Type 2: ChatHistory — RECENT DIALOGUE

**How it works (every backend):**

1. The role has `WithChatHistory` enabled in `AgentMemoryPolicy` (default for every built-in role except Agent; a
   request with `SourceTag = "Chat"` turns it on for Agent for that run only, and the Agent's chat session is
   persisted: see below).
2. For each request `AiOrchestrator` reads the role's stored history once from `IAgentMemoryStore.GetChatHistory` and
   sends the conversation as chat messages in `LlmCompletionRequest.ChatHistory`: the frozen summary of the last
   compaction, then every message stored since it. Between compactions the conversation only grows at its end, so a
   provider's prompt cache serves everything the previous request sent (see "Compaction" below).
3. After the turn it appends the user message and the visible assistant reply to the store.
4. The history reaches disk only with `PersistChatHistory`
   (`AgentBuilder.WithChatHistory(..., persistBetweenSessions: true)`).

**The Agent's chat session.** The Agent keeps history off for its non-chat turns (self-repair, MCP, non-chat Lua
`AIService` calls never touch the chat), but its chat-source turns read and write one conversation through the memory
store (a file, IndexedDB on WebGL), and that conversation is restored when the game starts again, bounded by the
role's compaction on the next turn. The switch is `RoleDefinition.PersistChatSession` (true for the built-in Agent,
also the **Persist Chat Session** field of a role definition asset) and, at runtime,
`policy.SetChatSessionPersisted(roleId, bool)` / `policy.IsChatSessionPersisted(roleId)`. A game that wants every chat
to start empty calls `policy.SetChatSessionPersisted(BuiltInAgentRoleIds.Agent, false)`. Stored history under a former
role id (the CHANGELOG's Breaking list names them) is not read.

**When to use:**

- ✅ PlainChat / SmartChat — conversation context with the player
- ✅ AINpc — sequential NPC lines
- ✅ When the model “forgets” what was in previous messages

**Do not use when:**

- ❌ You need control over **what** the model sees (prefer MemoryTool)
- ❌ Saving tokens (ChatHistory sends every message since the last compaction; older ones live in its summary)
- ❌ The model does not support a long context

---

## Comparison

| Aspect          | MemoryTool (Type 1)                                                 | ChatHistory (Type 2)                                                |
|-----------------|---------------------------------------------------------------------|---------------------------------------------------------------------|
| **Who decides** | Model calls the function                                            | Code saves automatically                                            |
| **Control**     | Model chooses **what** to remember                                  | **Everything** is saved                                             |
| **Size**        | Compact (model summarizes)                                          | Full (all messages)                                                 |
| **Tokens**      | Saves (important only)                                              | Spends (full history)                                               |
| **LLMUnity**    | Works                                                               | Works                                                               |
| **HTTP/OpenAI** | Works                                                               | Works                                                               |
| **Persistence** | `Persistent`: `FileAgentMemoryStore`; `SessionOnly`: process memory | `Persistent`: `FileAgentMemoryStore`; `SessionOnly`: process memory |

**Storage.** A compaction writes the summary that starts the conversation (**`## Conversation Summary`**) and its anchor
into the summary store. **`RegisterCorePortable()`** defaults to **`InMemoryConversationSummaryStore`** (per-role
checkpoints for the process). Unity **`CoreAILifetimeScope`**
defaults to `AgentMemoryPersistenceMode.Persistent` on every player, WebGL included: summaries go to
`FileConversationSummaryStore` (`persistentDataPath/CoreAI/ConversationSummaries`), memory/chat/transcript to
`FileAgentMemoryStore` (`persistentDataPath/CoreAI/AgentMemory`). Call
`SetAgentMemoryPersistenceMode(AgentMemoryPersistenceMode.SessionOnly)` before build to keep all four data sets in
memory and create no memory/summary files. Both `FileAgentMemoryStore` and `InMemoryAgentMemoryStore` implement
**`IConversationTranscriptStore`**.

**Isolation.** Every store is reached through a scoped decorator (`ScopedAgentMemoryStoreDecorator` and its
summary/transcript siblings) that maps a role id to a storage key. With the default empty `AgentMemoryScope` the key is
the role id, so each role has one memory and one history per process. A host serving several users supplies an
`IAgentMemoryScopeProvider` (tenant / user / session / topic); a non-empty scope is stored under `scope-v1-<SHA-256>`, a
named actor under `actor-v1-<SHA-256>`, so no raw id reaches a file name.
Details: [ARCHITECTURE.md — Runtime Context And Memory Scope](ARCHITECTURE.md#runtime-context-and-memory-scope).

**Compaction (like Claude Code).** The history is append-only: nothing already sent is trimmed, dropped or rewritten
between compactions (no moving window, no tool-result eviction, no per-request summary clipping).

- **When.** Before a request is sent, if the request (system prompt, tools, per-turn tail, payload, output reserve and
  the conversation) reaches `ConversationCompactionTriggerRatio` (default 0.8; per role
  `AgentBuilder.WithCompactionTriggerRatio` / `AgentMemoryPolicy.SetCompactionTriggerRatio`) of the role's context
  window, or the messages since the last summary pass the role's `MaxChatHistoryMessages` (0 = tokens only).
- **How.** ONE summarizing request through the session's own route (or `ConversationCompactionRoutingProfileId`)
  repeats the conversation's own prefix (the same tools, sent with `tool_choice` none, the same system prompt, the
  previous summary and the messages since it) and asks for a summary under four headings: task, decisions and
  constraints, state, open items. CoreAI appends the last user request verbatim. The summary is cut once to
  `ConversationRolledSummaryMaxTokens` (0 = an eighth of the window, 256 to 8,192) and is never edited afterwards.
- **After.** The conversation continues as: system prompt and tools, the summary, the messages since it. The next
  compaction replaces the summary together with what followed. The prompt cache breaks exactly once per compaction.
- **Checkpoint.** The summary and an anchor of what it covers are stored in `IConversationSummaryStore`, so a restart
  continues from it. The anchor survives repeated identical messages and a store that evicts its oldest messages. A
  summary written by an earlier version is migrated once.
- **Fallback.** Only when the summary cannot be written (an error, a timeout, an empty answer) or automatic compaction
  is off (`EnableConversationHistorySummarization`, or the role's `UseLlmContextCompaction` /
  `AgentBuilder.WithLlmContextCompaction(false)`): the oldest messages leave the prompt in one step (half of the
  conversation's room stays), a warning is logged, the context snapshot and the session snapshot record it, and the next
  compaction summarizes what was dropped. `ConversationCompactionFallback.None` sends the whole history instead.
- **A window that leaves no room.** When the system prompt, tools and output reserve alone come near the threshold,
  compactions after the first wait for a summary budget of new conversation (one warning), so a summarizing request
  does not run every turn.
- **On demand.** `/compact [instruction]` in the in-world chat and the Hub chat (`/compact keep the build plan`), or
  from code: `await orchestrator.CompactConversationAsync(new ConversationCompactionRequest { RoleId = "Agent",
  Instruction = "keep the build plan" })`, `CoreAi.CompactConversationAsync(roleId, instruction)`,
  `CoreAiChatService.CompactConversationAsync(...)`, `CoreAiChatPanel.CompactConversationAsync(instruction)`. It works
  with automatic compaction off. `ConversationCompactionResult.Describe()` says what happened.
- **The model does not compact on its own.** There is no compaction tool: the threshold compacts before the window is
  full, and a tool would let the model break the cache whenever it likes.
- **Inside a turn.** A long tool loop follows the same rule: every roundtrip appends; at the threshold one summarizing
  call replaces the older tool exchanges with a `## Tool loop summary` message. The turn's own message (a sub-agent's
  task) and the newest exchange stay verbatim. If the summary fails, the oldest exchanges are dropped in one step, with
  a warning.
- **Reasoning never goes back to the model.** A model's reasoning (the provider's reasoning channel or `<think>` text in
  the answer) is split off when the answer is decided: the stored answer, the command, the returned text and every later
  request carry the visible answer only. The reasoning is in `LlmCompletionResult.ReasoningContent`, the turn trace and
  `agent_session` (`TraceReasoningMaxChars`, default 4,000; 0 keeps only its length).

**Visible cuts (since 7.46.0).** Text CoreAI shortens before it reaches a model or a store carries a marker that names
the count, and the cut is logged with its numbers (log previews and on-screen previews are not listed):

| Where                                                                                      | Limit                                                                                                                                                                                                | Marker in the text                                                                  | Log (tag `Llm`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
|--------------------------------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Summary written by a compaction                                                            | `ConversationRolledSummaryMaxTokens` (0 = an eighth of the window)                                                                                                                                  | `…[+N chars]`                                                                       | one Info line per compaction: `compacted N message(s) (reason=..., ~T conversation tokens) into a summary of ~S tokens`; cut once when written, never again                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| Fallback window                                                                            | half of the conversation's room                                                                                                                                                                      | —                                                                                   | Warning per step: `could not compact (reason); dropped the oldest N message(s) from the prompt in one step (N wait for the next compaction)`, also in the context and session snapshot notes                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| Tool loop                                                                                  | the loop's threshold                                                                                                                                                                                 | `## Tool loop summary`                                                              | Info per loop compaction, Warning when the loop drops exchanges instead                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Tool-loop replies                                                                          | 200 chars of the last failure in the "tool calls in a row failed" reply; `MaxResponseChars`                                                                                                          | `…[+N chars]` / `…[response truncated at M chars: +N chars]`                        | Info per cut                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| Lua mods (`manage_mods get_source` page, revision previews, Lua result summaries / errors) | 16,000 source chars and 8,000 serialized chars per page / 240 / `MaxResultSummaryLength` / `MaxErrorMessageLength` | `--[[ …[+N chars] ]]` for a single oversized line / `…[+N chars]` | Info per cut line, result or error |
| Tool description in the tool contract / schema in a retry hint                             | 500 / 1200 chars                                                                                                                                                                                     | `…[+N chars]` (depends only on the text, so the cached prefix stays byte-identical) | Info once per tool and length                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| Stored Lua / data snapshot in a versioning prompt                                          | 6000 / 8000 / 5000 chars                                                                                                                                                                             | `…[+N chars]` on its own line inside the fence                                      | Info once per snapshot                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| Lua repair error / failed code                                                             | 500 / 1200 chars                                                                                                                                                                                     | `…[+N chars]`                                                                       | Info on each repair                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Tool results stored in history | Whole delivered details under `Full`. Explicit compact policies use 240 characters per summary line. | `…[+N chars]` in a clipped summary | Info per clipped summary block |

A rolling summary persisted by an earlier version is read once: its fold point is found (the legacy probes keep matching
the old bullets), it is cut once to the summary budget and stored as a checkpoint.

**LLMUnity as a local OpenAI server:** the LLMUnity backend does not call `LLMAgent.Chat()` in-process. Instead the
`LLM` component runs the GGUF model as its **built-in OpenAI-compatible server** (`llm.remote = true` +
`CoreAISettingsAsset.LlmUnityServerPort`, default 13333, set **before** the native service initializes) and CoreAI
drives it through the **native HTTP pipeline** (`OpenAiChatLlmClient` over `LlmUnityServerHttpSettings` →
`POST http://localhost:{port}/v1/chat/completions`). This yields **native structured `tool_calls`** (server-side jinja +
grammar) and SSE streaming, identical to LM Studio / any OpenAI backend. Context management is **only** CoreAI's
backend-agnostic history and compaction (above), which builds the whole prompt and sends it as ordinary OpenAI messages; the server
never manages history. `agent.overflowStrategy` is forced to `None` (`LlmUnityHostConfigurator`); it has no effect
because the agent's in-process `Chat()` path is not used.

---

## Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                     AiOrchestrator                          │
│                                                             │
│  ┌───────────────────┐    ┌──────────────────────────────┐  │
│  │ Type 1: MemoryTool│    │  Type 2: ChatHistory         │  │
│  │                   │    │  (every backend)             │  │
│  │ 1. Reads memory   │    │                              │  │
│  │    from store     │    │ 1. Reads recent history once │  │
│  │ 2. Sends it as    │    │ 2. Summary + messages since  │  │
│  │    tail messages  │    │ 3. Sends them as ChatHistory │  │
│  │ 3. Model calls    │    │ 4. Appends user + assistant  │  │
│  │    the memory tool│    │    to the store              │  │
│  │ 4. Persists       │    │                              │  │
│  └───────────────────┘    └──────────────────────────────┘  │
└─────────────────────────────────────────────────────────────┘
         ↓                              ↓
┌────────────────────────────────────────────────┐
│              IAgentMemoryStore                 │
│                                                │
│  TryLoad(roleId) → AgentMemoryState          │
│  Save(roleId, state)                         │
│  Clear(roleId)                               │
│  AppendChatMessage(roleId, role, content)    │
│  GetChatHistory(roleId, maxMessages)         │
└────────────────────────────────────────────────┘
         ↓
┌──────────────────────┐    ┌──────────────────────────┐
│ InMemoryAgentMemoryStore │ │ FileAgentMemoryStore     │
│ (SessionOnly, process)   │ │ (Persistent, Unity file)│
└──────────────────────┘    └──────────────────────────┘
```

---

## Custom persistence (PlayerPrefs, cloud)

The same `IAgentMemoryStore` contract backs **both** MemoryTool and ChatHistory. `CoreAILifetimeScope` defaults to
`FileAgentMemoryStore` (local JSON); `AgentMemoryPersistenceMode.SessionOnly` selects `InMemoryAgentMemoryStore` before
the container is built. For **PlayerPrefs**, **cloud saves** (REST, UGS, Steam, PlayFab, …), or a **local + upload**
composite, implement or wrap `IAgentMemoryStore` and register it in DI instead of the built-in backing.

See **[MEMORY_STORE_CUSTOM_BACKENDS.md](MEMORY_STORE_CUSTOM_BACKENDS.md)** for constraints, debounced upload, conflict
handling, and wiring notes.

---

## Memory configuration by role

These are **default policy choices**, not hard limits. The key distinction:

- **MemoryTool** stores compact facts/decisions the model deliberately chooses to preserve.
- **ChatHistory** stores raw dialogue turns. It is useful for conversations, but can be noisy or stale for
  state-changing agents.

| Role               | MemoryTool | Default action | ChatHistory default | Persisted chat default | Why                                                                                                                                                              |
|--------------------|:----------:|:--------------:|:-------------------:|:----------------------:|------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Agent**          |     ✅     |     Append     |         ❌          |   ✅ (chat session)    | History is off for non-chat turns; chat-source turns read and write one chat session, persisted (`PersistChatSession`); repair inputs stay the code context.     |
| **Analyzer**       |     ✅     |     Append     |         ✅          |           ❌           | Keeps recent discussion context, but summarized observations should still go through MemoryTool or structured telemetry.                                         |
| **AINpc**          |     ✅     |     Append     |         ✅          |           ❌           | Sequential NPC lines now keep recent conversation by default; persistence remains opt-in for named/long-lived NPCs.                                              |
| **PlainChat**      |     ❌     |       -        |         ✅          |           ✅           | Simple drop-in chat; session restore after restart.                                                                                                              |
| **SmartChat**      |     ✅     |     Append     |         ✅          |           ✅           | Chat + MemoryTool for durable facts; session restore after restart.                                                                                              |
| **Creator** (example role, once registered) | ✅ | Append   |         ✅          |           ❌           | Keeps short session continuity by default while durable design decisions still belong in compact MemoryTool facts.                                               |

A game's own role (a crafting role, a shopkeeper) gets the `AgentBuilder` defaults below unless it sets its own.

**Implementation note:** `AgentMemoryPolicy.RoleMemoryConfig` and `AgentBuilder` default `WithChatHistory` to **true**
with `MaxChatHistoryMessages = 30` (a compaction after 30 messages since the last summary), but **`PersistChatHistory`
remains false** unless you pass `true` (for example
**`PlainChat`** / **`SmartChat`** entries in the policy constructor, or `ConfigureChatHistory` /
`AgentBuilder.WithChatHistory(..., persistBetweenSessions: true)`). This improves continuity without implying disk chat
persistence. Use `AgentBuilder.WithoutChatHistory()` or `ConfigureChatHistory(roleId, enabled: false, ...)` for
token-sensitive/tool-only roles.

**Token-cost note:** ChatHistory sends recent raw turns, so it costs more prompt tokens than compact MemoryTool facts.
Keep durable facts in MemoryTool and disable ChatHistory explicitly for roles that must stay deterministic or very
small.

### "The conversation is empty after a page reload / app restart" — expected, not a lost write

Worth stating next to the symptom, because the memory *document* does come back while the transcript
does not, which reads like a bug.

- The **memory document** (MemoryTool facts) is always written to disk, so it survives a restart.
- The **chat transcript** reaches disk only when the role sets `PersistChatHistory` /
  `WithChatHistory(persistBetweenSessions: true)`. `AppendChatMessage(..., persistToDisk: false)`
  means "this process only" and never reaches the file, not even during compaction.
- A **chat-source request** (`SourceTag = "Chat"`) **against a role with history off** gets history for
  that run: `AiOrchestrator.ResolveRoleConfigForRequest` enables `WithChatHistory` and sets
  `PersistChatHistory` from `AgentMemoryPolicy.IsChatSessionPersisted(roleId)`. The built-in `Agent`
  persists its chat session, so its conversation comes back after a restart; a role with
  `PersistChatSession` off writes nothing to disk and the next process starts from an empty transcript.
- Restoring the *visible* panel history additionally needs **Load Persisted Chat On Startup** (on by
  default) in the panel's `CoreAiChatConfig` (see `README_CHAT.md`).

To carry a conversation across a restart, use the Agent, `PlainChat` / `SmartChat`, or opt the role in with
`WithChatHistory(persistBetweenSessions: true)` (or `PersistChatSession` for a role with history off). Pinned by
`AiOrchestratorHistoryEditModeTests.RunTaskAsync_ChatSource_EnablesShortTermHistory_ForAgent`,
`AgentBuilderChatHistoryEditModeTests` and `FileAgentMemoryStoreEditModeTests`.

The Rbx world has the same shape and the same answer: instances a Lua chunk creates live in the
running world only. `WorldStateManager` saves registered scene objects, not Rbx instances, and world
packages are captured and restored explicitly — a process restart intentionally returns to the
previously selected world plus the default source set rather than promoting an in-process session
(`Docs/CoreAIMods/WORLD_PACKAGE.md`).

Recommended opt-ins:

```csharp
// Interactive creator/designer assistant: keep the working conversation for the current design session.
new AgentBuilder("Creator")
    .WithMemory(MemoryToolAction.Write)
    .WithChatHistory(4096, persistBetweenSessions: false)
    .Build();

// Named story NPC: preserve conversation and relationship across restarts.
new AgentBuilder("BlacksmithNPC")
    .WithMemory(MemoryToolAction.Append)
    .WithChatHistory(4096, persistBetweenSessions: true)
    .Build();

// Analyzer dashboard chat: use history only if a human is discussing the report with the analyzer.
new AgentBuilder("AnalyzerChat")
    .WithMemory(MemoryToolAction.Append)
    .WithChatHistory(4096, persistBetweenSessions: false)
    .Build();
```

---

## Usage examples

### Example 1: a game's crafting role — craft history (MemoryTool)

```csharp
// Setup: "Crafting" is the game's own role (configuring it registers it; an unregistered id is refused)
AgentMemoryPolicy policy = new AgentMemoryPolicy();
policy.ConfigureRole("Crafting",
    useMemoryTool: true,
    defaultAction: MemoryToolAction.Append);

// Model request
await orchestrator.RunTaskAsync(new AiTaskRequest
{
    RoleId = "Crafting",
    Hint = "Craft a weapon from Iron + Fire Crystal and remember the result with the memory tool."
});

// The model calls: {"name":"memory","arguments":{"action":"append","content":"Craft#1: Iron Fireblade damage:45 fire:15"}}
// On the next request the model SEES this memory in the request tail
```

### Example 2: PlainChat — dialogue context (ChatHistory)

```csharp
// Works on every backend. PlainChat already has history on (and persisted);
// for a custom role, opt in explicitly:
AgentConfig chat = new AgentBuilder("MyChat")
    .WithChatHistory(4096, persistBetweenSessions: true)  // ← Type 2
    .Build();

// Dialogue 1
await orchestrator.RunTaskAsync(new AiTaskRequest
{
    RoleId = "PlainChat",
    Hint = "My name is Alex"
});
// Saved: user="My name is Alex", assistant="Nice to meet you, Alex!"

// Dialogue 2 — the model REMEMBERS the name
await orchestrator.RunTaskAsync(new AiTaskRequest
{
    RoleId = "PlainChat",
    Hint = "What is my name?"
});
// Model answers: "Your name is Alex" (sees the recent history, up to 30 messages by default)
```

### Example 3: Disable memory for a role

```csharp
AgentMemoryPolicy policy = new AgentMemoryPolicy();
policy.DisableMemoryTool("AINpc");       // PlainChat already has MemoryTool disabled by default
policy.SetMemoryToolForAll(false);        // Disable for ALL (ChatHistory only)
```

---

## Files

| File                                 | Purpose                                                                                                                                                                                                                                                                                      |
|--------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `AgentMemoryPolicy.cs`               | Configuration: who uses which type                                                                                                                                                                                                                                                           |
| `IAgentMemoryStore.cs`               | Store interface (+ ChatHistory methods)                                                                                                                                                                                                                                                      |
| `AgentMemoryState.cs`                | State: Memory, LastSystemPrompt, Versions, system-prompt memory snapshot                                                                                                                                                                                                                     |
| `MemoryTool.cs`                      | Microsoft.Extensions.AI function for the model                                                                                                                                                                                                                                               |
| `NullAgentMemoryStore.cs`            | Stub (saves nothing) — portable default when **`RegisterCorePortable`** is used without a host store; not the default for **`CoreAILifetimeScope`** (which registers **`FileAgentMemoryStore`**, WebGL player included)                                                                      |
| `InMemoryAgentMemoryStore.cs`        | Process-only memory, flat chat, structured transcript and atomic mutation backing selected by `AgentMemoryPersistenceMode.SessionOnly`                                                                                                                                                       |
| `FileAgentMemoryStore.cs`            | Unity: `<stem>.json` (memory document) + `<stem>.history.jsonl` (conversation) under `persistentDataPath/CoreAI/AgentMemory`; keeps at most 500 chat messages and 2000 transcript rows per key by default (**Chat History Message Cap** / **Transcript Entry Cap** on `CoreAILifetimeScope`) |
| `AgentMemoryScope.cs`                | Tenant/user/session/topic scope and the single role-to-storage-key mapping                                                                                                                                                                                                                   |
| `ScopedAgentMemoryStoreDecorator.cs` | The `IAgentMemoryStore` the container hands out: applies the scope key, and `ClearChatHistory` also clears the compaction checkpoint                                                                                                                                                               |
| `MEMORY_STORE_CUSTOM_BACKENDS.md`    | PlayerPrefs / cloud / composite `IAgentMemoryStore` patterns                                                                                                                                                                                                                                 |
| `AiOrchestrator.cs`                  | Orchestrator: reads the history once per request, sends memory and summary as tail messages, appends the turn                                                                                                                                                                                |
| `MemoryLlmTool.cs`                   | `ILlmTool` wrapper that exposes `MemoryTool` to the model                                                                                                                                                                                                                                    |

### Clearing saves in the Editor

**CoreAI → Delete All Persistent Saves...** (only when **not** in Play Mode) deletes the entire
**`Application.persistentDataPath/CoreAI`** tree. The confirmation dialog names **AgentMemory** (memory documents +
persisted chat), **ConversationSummaries**, **LuaScriptVersions** and **DataOverlayVersions**, but every other CoreAI
folder there goes too (skills, Lua mods and mod logs, world state, the audit log, saved endpoint settings). Use for a
clean persistence baseline while testing.
