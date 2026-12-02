# Agent Session Inspector

Open **CoreAI > Agent Session Inspector** to inspect the prompt, memory, tools, chat history, and token budget for a
role.

Use **Copy stats**, **Copy session**, **Copy system**, **Copy history**, or **Copy stats+session** to copy the readable
text panes. Use **Copy JSON** to copy the full inspected `AgentSessionSnapshot` as indented JSON, including the same
role config, budget, prompts, memory, tools, chat history, notes, and Edit Mode sentinel values shown in the text views.
That dump mirrors the C# fields; the stable machine-readable form for code and agents is `AgentSessionSnapshot.ToJson()`
([From code](#from-code)), also served over MCP ([Through MCP](#through-mcp)).

## Saved vs Live turn

A **Saved | Live turn** toggle sits above the detail panes.

- **Saved** is the default behavior described above: it shows the persisted `AgentSessionSnapshot`, whose chat history
  comes from `IAgentMemoryStore.GetChatHistory`. Messages only reach this view *after* a turn completes successfully and
  is persisted, so mid-turn and failed-turn content is not visible here.
- **Live turn** reads the most recent turn trace for the selected role directly from the running container, via
  `IAgentTurnTraceReader.TryGetLatestTrace(roleId, out trace)`. It renders the composed **user prompt**, each **tool
  call** (name, `ok`/`FAILED` status, duration, discovery source, and result/detail), the turn's **reasoning** (its length,
  and its text up to `TraceReasoningMaxChars`), the **assistant response**, the
  turn **status** (`Completed` / `Failed`) and timing, plus token counts and the system-prompt preview. Because the
  trace is recorded for both successful *and* failed turns and does not depend on persisted chat history, this view
  surfaces in-flight and failed turns that never reach the Saved snapshot.

Click **Refresh live turn** to re-read the sink; **Copy live turn** copies the rendered text.

### Enabling Live turn

Live turn requires a readable turn-trace sink in the active container. The default registration is
`NullAgentTurnTraceSink`, which is *not* readable — in that case the view explains that no readable sink is registered.
To opt in, register an `InMemoryAgentTurnTraceSink` (or any `IAgentTurnTraceReader`) as the `IAgentTurnTraceSink`, after
CoreAI's own registrations, for example:

```csharp
// Register an instance: the constructor's optional capacity arguments are not resolvable by VContainer.
builder.RegisterInstance<IAgentTurnTraceSink, IAgentTurnTraceReader>(new InMemoryAgentTurnTraceSink());
```

The window resolves either an explicitly registered `IAgentTurnTraceReader` or an `IAgentTurnTraceSink` that also
implements `IAgentTurnTraceReader`. Reading a trace never mutates or persists anything. Live turn is only available in
Play Mode (it reads the running container); if no turn has been recorded for the role yet, the view shows a clear "No
turn recorded yet" message.

## From code

`AgentSessionInspector` is registered in the CoreAI container. `Inspect(roleId)` builds the same snapshot the window
shows from a neutral request with no user hint. `Inspect(roleId, request)` inspects a specific `AiTaskRequest`: it works
on a full copy of the request (`AiTaskRequest.CloneForRole`), so request-scoped fields (`RoutingProfileId`,
`RequestSystemInstructions`, `Attachments`, `ActorContext`, `MaxToolCallRoundtrips`, …) reach runtime-context providers,
and the request's `SystemPrompt` override shapes the reported prompt exactly as `AiOrchestrator` would apply it.
Inspection is read-only: it does not call the conversation context manager, which may persist new summaries while
building a real request.

A game (or an agent writing one) reads the whole session in code without the window:

```csharp
AgentSessionSnapshot snapshot = inspector.Inspect(roleId: "Agent");
string json = snapshot.ToJson(options: new AgentSessionJsonOptions
{
    Sections = new[] { "system", "requests", "totals" }, // null: every section
    HistoryOffset = 0, HistoryLimit = 20,               // pages of each history list
    ClipChars = 400, Full = false,                      // clipping of messages and descriptions
    IncludeContent = true                               // false: sizes only
});
```

What the running agents did comes from the **request journal** (`AgentRequestJournal`, one per container): the
orchestrator puts it on every `LlmCompletionRequest`, the host client attaches it to its chat options, and the
OpenAI-compatible client (`MeaiOpenAiChatClient`) records **every HTTP request** where it sends it, each tool
roundtrip and retry included. Per role and member it keeps a ring of 32 records (`CapacityPerMember`, 64 agents at most
by `MaxMembers`) and running totals that are never trimmed. At record time each request is compared with the agent's
previous successful one (`PromptPrefixDiff`), so only the latest request's prompt parts are kept, not old bodies. The
journal records no URL, header or key. Its switches apply to the next request: `Enabled`, `RecordContent`,
`CapacityPerMember`, `MaxMembers`, `PriceSource` (the Hub's entered prices by default) and `TokenEstimator`;
`RequestCompleted` reports each finished record. Requests the orchestrator did not build (a direct `ILlmClient` call)
and backends other than the OpenAI-compatible HTTP client (the LLMUnity backend, the gateway client) are not journaled.

The inspector reads the journal, the background-job registry (`ToolJobRegistry`), the orchestrator-mode sessions
(`OrchestratorSessionRegistry`) and an optional `IAgentContextReportSource` through properties of the same names,
read at every inspection; the CoreAI installer sets them. `AgentSessionDiagnostics` (also registered) answers the
three queries the MCP tool exposes, from code: `List()`, `Get(roleId, options, member)`, `Stats(roleId, member, last)`,
or `Invoke(arguments)` with the MCP argument object.

### Privacy

Message and prompt text is included only while both allow it:

- recording: a request whose endpoint has input logging off (`LogLlmInput`) is recorded with sizes, positions and
  usage only; `AgentRequestJournal.RecordContent = false` does the same for every endpoint;
- output: `AgentSessionDiagnostics` follows the settings asset's `LogLlmInput` at every query (`ContentAllowed`);
  `IncludeContent` overrides it (true or false; null follows it), and a caller can always ask for sizes only.

Every text that leaves (JSON, MCP, journal errors) also passes `AgentSessionRedaction`, which masks bearer tokens,
`Authorization` and API-key values, `sk-` style keys and key query parameters.

### JSON fields (`coreai.agent_session/1`)

The names below are stable within the schema; a renamed or removed field bumps `schema`.

| Field | Content |
|---|---|
| `schema`, `role_id`, `source`, `explicit_role` | schema id, the role, where the snapshot came from, whether the policy configures the role explicitly |
| `mode` | `snapshot` (`live` or `edit`), `orchestration` (`off`, `team`, `plan`) |
| `content` | `included` or `sizes_only` |
| `role_config` | `with_chat_history`, `persist_chat_history`, `context_tokens`, `max_chat_history_messages`, `max_output_tokens`, `temperature`, `use_memory_tool`, `tool_result_memory`, `use_llm_context_compaction`, `allow_duplicate_tool_calls` |
| `system_prompt` | `source` (`last_request`: the system or developer message, or Responses `instructions`, exactly as sent; `composed` when nothing was sent yet), `chars`, `tokens`, `text`, `request_seq`, `composed` (`chars`, `tokens`), `parts` (`universal_prefix`, `base`, `additional`, `memory`, `conversation_summary`, `runtime_context`, `with_memory_and_tools`, each `name`, `chars`, `tokens`) |
| `tools` | `count`, `tokens`, `items` (`name`, `description`, `description_chars`, `schema_chars`, `schema_tokens`, `tokens`, `allow_duplicates`) |
| `skills` | `count`, `items` (`name`, `description`, `tools`, `instructions_chars`) |
| `history` | `sent` (the latest request's messages in wire order), `stored` (the memory store), `request_estimate`; each a page: `count`, `offset`, `returned`, `next_offset` (-1 at the end), `tokens`, `messages` (`index`, `role`, `bytes` for sent, `chars`, `tokens`, `timestamp` for stored, `content`, `content_clipped`) |
| `budget` | `context_window_tokens`, `reserved_completion_tokens`, `fixed_prompt_tokens`, `history_budget_tokens`, `reserved_slack_tokens`, `system_tokens`, `user_tokens`, `tools_tokens`, `stored_history_tokens`, `request_history_tokens`, `token_estimate_scale` |
| `context_report` | from an `IAgentContextReportSource`, null without one: `source`, `total_tokens`, `tool_tokens`, `text_tokens`, `parts` (`name`, `chars`, `tokens`, `tool`) |
| `last_request` | the latest request's parts as sent: `seq`, `member_key`, `bytes`, `tokens`, `parts` (`index`, `label`, `role`, `bytes`, `tokens`) |
| `requests` | `count`, `returned`, `items`: `seq`, `member_seq`, `role_id`, `member`, `member_key`, `session`, `trace_id`, `endpoint`, `model`, `api` (`chat_completions` or `responses`), `streaming`, `attempts`, `status` (`running`, `ok`, `failed`, `cancelled`), `error_code`, `error`, `started_unix_ms`, `ttfe_ms` (first response event), `ttft_ms` (first text), `total_ms`, `effort` (`requested`, `resolved`, `sent`: the reasoning fields on the wire), `usage` (`reported`, `prompt`, `output`, `reasoning`, `cached`, `cache_write`, `cache_hit_rate`), `cost_usd`, `body_bytes`, `body_tokens`, `parts`, `prefix`, `reasoning_chars` and `reasoning_text` (the response's reasoning-channel text, the end kept to `TraceReasoningMaxChars`, text only with content; reasoning never goes back to the model), and for a sub-agent `lead_trace_id`, `lead_role_id` |
| `requests.items[].prefix` | null for an agent's first request; else `compared_to_seq`, `compared_to`, `common_bytes`, `common_tokens`, `previous_bytes`, `next_bytes`, `extends_previous`, `part_index`, `part`, `line`, `column` (escaped newlines of a JSON string count as lines), `explanation` (`request 5 vs request 4: differs at byte 1,312 of 9,880 (~328 tokens cacheable): message 0 (system), line 14, column 3`), `before`, `after` |
| `totals` | the role's lead requests since start: `requests`, `ok`, `failed`, `with_usage`, `prompt_tokens`, `output_tokens`, `reasoning_tokens`, `cached_tokens`, `cache_write_tokens`, `cache_hit_rate`, `cost_usd`, `unpriced`, `avg_ttfe_ms`, `last_ttfe_ms` |
| `members` | sub-agents of the role's sessions (journal members whose trace derives from the role's lead turns, and team members): `key`, `name`, `role_id`, `session`, `path`, `source` (`journal`, `team`, `journal+team`), `conversation`, `sub_agent_id`, `label`, `state`, `turns`, `steps`, `tool_calls`, `pending_messages`, `trace_id`, `elapsed_s`, `last_error`, `requests`, `totals`, `last_request`, and with `MemberHistory` `system_prompt` and `history_sent` |
| `jobs` | background jobs of the role's agents: `id`, `owner` (`key`, `session`, `path`, `name`), `kind`, `label`, `state`, `progress`, `fraction`, `elapsed_s`, `steps`, `detachable`, `output_lines`, `error` |
| `notes` | what the snapshot cannot know |

The per-part context report comes from `AgentContextReportRecorder`, the `IAgentContextReportSource` the CoreAI scope
registers: `AiOrchestrator.ContextReports` measures each turn's request with `AgentContextReport.FromRequest` (system
prompt, tail blocks, user message, every tool definition) and keeps the latest per role, so `context_report` shows what
the role's last turn cost at its start, part by part. In plain C#, set the same recorder on the orchestrator and the
inspector; a host with its own meter implements `IAgentContextReportSource` and builds the snapshot with
`AgentSessionContextReportSnapshot.From(parts)` (`Name`, `Characters`, `Tokens`).

## Through MCP

An external coding agent reads a running game (editor, standalone player, or WebGL through `tools/McpBridge`) with the
read-only MCP tool `agent_session`:

| Action | Arguments | Answer |
|---|---|---|
| `list` (default) | none | `roles` (`role_id`, `requests`, `last_seq`), `agents` (every journal agent: `key`, `role_id`, `session`, `path`, `name`, `lead`, `lead_role_id`, `requests`, `kept`, `last_seq`, `last_trace_id`), `sessions` (orchestrator sessions and their team members), `jobs` (`kept`, `running`), `journal` (its switches), `content` |
| `get` | `role` (default: the most recently active lead role), `member` (a sub-agent key or name), `parts` (sections: `config`, `system`, `tools`, `skills`, `history`, `budget`, `context`, `requests`, `totals`, `members`, `jobs`, `notes`), `content` (false: sizes only), `full`, `clip` (default 400), `system_chars` (default whole), `history_offset`, `history_limit` (default 20, at most 200), `requests` (default 10) | the snapshot JSON above with `success`; `content_note` when the privacy setting hid text |
| `stats` | `role` (default all), `member`, `last` (default 20, at most 200), `format` (`rows` or `text`) | `columns` (`seq`, `role`, `member`, `api`, `stream`, `status`, `prompt`, `cached`, `hit`, `write`, `out`, `reason`, `ttfe_ms`, `ttft_ms`, `total_ms`, `effort_sent`, `common_bytes`, `diff_at`, `cost_usd`) and `rows` (or `table`), `totals` per agent, `misses` (every request that broke the cached prefix, explained) |

Answers stay under 60,000 characters (`AgentSessionDiagnostics.MaxOutputChars`): a larger `get` is re-rendered with
smaller pages and clipped texts, then as sizes only, and carries `truncated: true`.

The Hub's **Statistics** page shows the same journal per endpoint: the cache hit rate next to the cached read and write
counts, and the last request's time to the first event and the first text.

## Edit Mode usage

The inspector first tries a live VContainer `AgentSessionInspector` when Play Mode is running. If no live container is
available, it falls back to the active scene's serialized `CoreAILifetimeScope` without entering Play Mode.

Edit Mode snapshots read:

- the effective `CoreAISettingsAsset` from the scene scope, falling back to `Resources/CoreAISettings`;
- the assigned `AgentPromptsManifest` plus resource and built-in prompt fallbacks;
- default role memory policy via `AgentMemoryPolicy` public read APIs;
- persisted memory, chat history, and conversation summaries under `Application.persistentDataPath/CoreAI`.

Runtime-only request data is marked `(unavailable in Edit Mode)`, including runtime context overlays, user payload
estimates, and estimated request chat history. The Edit Mode path is read-only and does not save, clear, or mutate
memory files, scene objects, or assets.
