# Orchestrator mode

In orchestrator mode the agent you chat with can hand a big job to **sub-agents**: copies of the agent with one
task each (by default one kind, the `agent`), which work in the background while you keep talking. Small requests it
still does itself, at no extra cost. You see each sub-agent start, work and finish in the chat, and Stop ends all of
it at once.

The mode is **on by default in a CoreAI scope**: `CoreAISettingsAsset.EnableOrchestratorMode` defaults to true (an
asset that never saved the field reads true), and a `CoreAILifetimeScope` without a settings asset turns it on too.
The bare portable core (`OrchestratorModeOptions.Enabled`) stays off. With the mode off, or with no sub-agent
registered, every chat turn is the ordinary single-agent turn and nothing is added to it.

There are two styles (`OrchestratorModeOptions.Style`):

- **Team** (the default): the chat agent decides by itself when a job is big enough to delegate, and it has
  controls to start, message, continue, read and stop sub-agents. Sub-agents run in the background; your next
  message is answered at once.
- **Plan**: a new turn becomes a plan that a lead writes down and hands out task by task, waiting for each.
  Separate queued turns wait for the plan to end. Lines you add to the active turn reach its next tool
  request. See [Plan style](#plan-style).

## Switching it on

There are two switches.

- **Available or not** is decided by the project: the CoreAI lifetime scope registers the mode while its settings
  toggle (`EnableOrchestratorMode`, on by default) is on, when the scope's `OrchestratorMode` options are set with
  `Enabled = true` (for one scene, without the shared settings asset), or by code (below). A project that does not
  want it turns the toggle off.
- **On or off while playing** is the player's choice in the in-world chat: `/orchestrator on`,
  `/orchestrator off`, and `/orchestrator` (or `/orchestrator status`) to see the mode and the sub-agents.
  `/lead` is the short alias. From code the same switch is `OrchestratorChatDriver.IsActive`. The mode starts on
  when it is available.

From code, register it after `RegisterCore()` and give it the sub-agents the agent may use:

```csharp
builder.RegisterOrchestratorMode(
    new OrchestratorModeOptions { Enabled = true },          // Style = OrchestrationStyle.Team by default
    new[]
    {
        new SubAgentDefinition("agent", BuiltInAgentRoleIds.Agent,
            "Does one whole job in the background with the Lua tools.", new[] { "execute_lua", "get_mod_logs" })
    });
```

### The default sub-agent

A scope that supplies no sub-agents of its own gets the default set (`CoreAiDefaultSubAgents.CreateBuiltIn()`): one
sub-agent, **`agent`** (`CoreAiDefaultSubAgents.AgentId`), a copy of the Agent over the Lua tools, without the world
save and load tools, which stay with the agent you chat with. Its members are named `agent-1`, `agent-2`, and so on.
It is registered once the Lua tools exist; a scope without the mods package (no Lua tools) has no default sub-agent,
and a game that wants one adds a `DefaultSubAgentSpec` in one line. Older sub-agent ids are not read (the
CHANGELOG's Breaking list names them).

The copy gets the Agent's base prompt, byte for byte the chat agent's, plus the short WORKER add-on
(`CoreAiDefaultSubAgents.WorkerInstructions`: do the task with your tools, do not chat, answer in one or two
sentences with what you did and where) in its request tail. It also gets `manage_skills` when the host turned skill
authoring on for the Agent, so the two system prompts stay identical.

```csharp
coreScope.DefaultSubAgents = new CoreAiDefaultSubAgents(new[] { CoreAiDefaultSubAgents.CreateAgentSpec(), mySpec });
// or while the game runs, from the next lead turn:
container.Resolve<CoreAiDefaultSubAgents>().Add(mySpec);
```

`Add(spec)` and `Remove(id)` change the set; `DefaultSubAgentSpec` takes the role, the tool profiles, the
instructions, extra tool names and the tools of its profiles it leaves out.

For one scene, set the options on the scope before it builds (a play world module's `OnComposing` is the
place): `coreScope.OrchestratorMode = new OrchestratorModeOptions { Enabled = true };`.

Both chat surfaces pick it up: the chat panel and the in-world chat overlay send through the same chat
service, which hands every chat turn to the mode.

## Team style: what the agent does

The agent gets four tools and a short block of rules, the LEAD add-on (`DefaultLeadInstructionsProvider`, in the
request tail, so the system prompt stays the same as a copy's). The rule decides by cost: it does a job itself when it
is one or two quick tool calls (look, read, list, switch a mod, answer from what it knows, a small edit), and hands it
to a sub-agent when it means writing or changing a mod, building something sizeable, a multi-step investigation, or
anything it would have to wait for, and keeps talking with you. The lead keeps all its quick tools (the camera,
`manage_mods` list, enable, disable and grant, GUI inspection when present). While a sub-agent works you can keep
talking, ask something else, or start more jobs.

If you send a line while the lead is running tools, its next request receives the new line and instructions to
delegate it immediately when it is independent. An unacted line appears once at the tail of the request after
three lead requests. A tool call can acknowledge it by including the queue ID or by mentioning its terms.
Change `OrchestratorModeOptions.QueuedPlayerReminderRequests` while the game runs to set the count for the next
turn. Set it to zero to disable reminders.

Before publishing a final answer, the lead checks the live runtime errors since the latest load of each mod it
or its workers changed, including changes through `manage_mods` and mod paths in `file`, when the host supplies
`get_mod_logs`. A diagnostic note at the request tail lists the errors so the lead can investigate or report the
failure. The watch checks the live cursor again before publishing a revised answer. The count and first detail
cover the available log buffer. Change `OrchestratorModeOptions.VerifyLeadModLogs` at runtime for the next lead turn.

| Tool                                  | What it does                                                                                                                                                                                         |
|---------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `agent_start(subagent, task, label?)` | Starts one task and immediately returns its `task_id` (such as `t3`) and worker name (such as `agent-2`). Give it every fact it needs. |
| `agent_send(task_id, message)`        | Queues a message for an active task or resumes an open, paused task with its existing work. |
| `agent_read(task_id?, cursor?)`      | Lists tasks and their states, or reads the selected task's recent transcript and blocker. |
| `agent_stop(task_id, reason?)`       | Stops a task. Leave `reason` blank to keep it resumable. Use `done_by_lead` after doing the work yourself, or `abandoned` to close it without success. |

Use the task ID from the start result or the hand-off news to continue or close that task. For example,
`task t3 (agent-2): not finished: ...`. A new start with the same label as a paused task in the same world
is refused and returns the existing ID. Label matching ignores case and spacing.
Task IDs carry their work and tool journals only within the world lifetime that admitted them. Start a new
task when the world changes.

When a sub-agent finishes, the agent is told: the result arrives in its next tool result, in your next
message's turn, or — when the agent is idle — as a turn of its own, whose answer appears in the in-world chat
like any answer (the status line follows it and `/stop` stops it). The agent is told not to guess a result
and not to check on a sub-agent in a loop.

States: **queued** (waits for a model slot; "started" before its first turn), **working**, **finished** (it
answered and waits for a message), **paused** (its job reached a budget; its work is kept and a message
continues it), **failed** (its turn failed for a reason a retry cannot fix; a message continues from what it
did), **stopped**.

The in-world and Hub chats update each task's row in place. Expand the row to read its full reason.

A sub-agent cannot start, message or stop sub-agents unless nesting is on (see [Sub-agents of sub-agents](#sub-agents-of-sub-agents)).

## One tool list, decided at call time

The role's base system prompt and shared tool order stay stable across lead and worker requests. When the
endpoint supports native tool calling, both tool lists carry the `finish_task` schema last for prompt caching.
Only a worker can submit its outcome through that schema.
The routing snapshot supplies endpoint capability at composition and serves that same request at dispatch.
The definition's allowlist controls the worker's gameplay tools at call time.

- a tool outside the allowlist (the world save and load tools, `memory`, the camera) answers with a typed refusal,
  for example "'save_world' is kept for the chat agent, not for this sub-agent (agent): do your part with your other
  tools and say in your answer what the chat agent should do with 'save_world'." The turn goes on; the refusal is
  logged and journaled like any failed call, and a second call of the same refused tool counts as an error;
- the four controls are there too and refuse past the nesting depth or a quota, naming the limit and the count;
- each step's request ends with one line saying where it stands, for example "Your position: depth 1 of 1;
  sub-agents of your own are off here, so do the whole task yourself."

`OrchestratorModeOptions.SubAgentToolSet` switches this: `SameAsLead` (the default) or `Reduced`, the former shape
(a sub-agent is offered its allowlist only: a smaller request that shares no cached start). `Reduced` suits local
models without a shared prompt cache or with a small context, providers with a shallow cache discount when sub-agents
run long tool loops, and games whose sub-agents need far fewer tools than the chat agent. It changes at runtime, from
the next step.

## Team style: long jobs

A long job does not fail because it is long. A sub-agent's turn is split into **steps** (one model request with
its tool calls each), and no clock ends a turn that keeps making progress:

- **A stalled request is cut.** When a step shows no progress for 3 minutes (no streamed text, no tool call
  starting or ending, no retry countdown), it is cut and the job **continues by itself** in a new step: the
  status line says `agent-1 continuing after a timeout (1/5)`, and the feed says so once.
- **A long step is checkpointed.** When a step has run for its step budget (5 minutes by default), it ends right
  after the tool call that finishes next, and the job continues in a new step. Nothing is lost.
- **A provider error that outlived its retries** continues the job too, after a short wait.
- Each new step is told the job, the lead's messages, and **what the earlier steps already did** (each tool
  call and its result), so it carries on instead of starting over.
- **Every world edit is applied once.** If a continuing step asks for a change an earlier step already applied,
  the change is not applied again and the sub-agent is told so. When a step was cut while a call ran, the world
  tells whether that call's change went in (the mods package's world gate reports it), and the sub-agent is
  told "its change is in the world" or "check the world before you repeat it" instead of guessing.
- For an interrupted request, a step that made progress through tool calls resets the count;
  only steps in a row without progress are counted, and after 5 of them (a sixth step without progress) the job
  **pauses** with its work kept (`agent-1: paused, work kept: ...`, with the reason "it made no progress in 6 steps
  in a row"); the agent is told, and a message (`agent_send`) continues it from there. There is no time budget for
  a turn by default, and a step has no tool-call cap of its own. Verified on a virtual clock: 68 minutes, 320 tool
  calls, 14 steps (`SubAgentLongTaskEditModeTests`).
- A provider error that carries Retry-After makes the next step wait at least that long.
- A failure a retry cannot fix (a refused request, a missing model) reports what was done and what is left.
- After its other tool results, a worker calls `finish_task` with a boolean `done` and a short string
  `report`. Supply `remaining` when `done` is false. The accepted call ends the step and supplies its outcome,
  including when the same assistant message contains prose.
  A plain-text reply leaves the task unfinished and gets one short `finish_task` reminder when continuation
  is enabled. An endpoint that advertises no native tool calling uses the `DONE:` and `NOT DONE:` fallback.
  Task rows, lead notices and session diagnostics show the worker's outcome text with protocol markers removed.
- Set `blocked_by` on an incomplete outcome when another attempt cannot help, for example `needs the player`
  or `missing API`. Give the exact next action in `remaining`. The worker pauses and the lead explains what
  the player must do or what is missing. Resume it by task ID once the blocker is resolved.
- Unblocked incomplete work continues under the limits below. Only write calls reset its no-progress count.
  `execute_lua` counts when an actual world change was observed for that call.
- Stop, cancellation, and retirement of the admitted world route prevent another step. The continuation
  limits are read again before dispatch. A paused task can wake the lead from the Hub or the in-world chat.
  If tools are disabled for the request, the notice waits for the next tool-enabled lead turn.

## Team style: what you see

- The feed updates one line per task as it starts, works, continues, pauses, or finishes. Open the line for
  the full result or reason.
- The status line shows the busy sub-agents between your turns, and while the agent's own turn is thinking:
  `agent-1 working: step 2, 5 tool calls, 4m 10s, running execute_lua; agent-2 started`. The step shows
  from the second one on, the time after 10 seconds. A sub-agent that another one started names it once:
  `agent-3 (for agent-1) working`.
- `/agents` (or `/subagents`) lists every sub-agent and what it is doing (children indented under their parent);
  `/agents stop` stops them all and `/agents stop agent-1` stops one with the sub-agents it started, also between
  your turns.

## Sub-agents of sub-agents

Off by default: the lead may start sub-agents, a sub-agent may not start its own.
`OrchestratorModeOptions.MaxSubAgentDepth` sets how many levels may exist: `1` (the default) lets only the agent you
chat with start sub-agents; `2` lets a sub-agent start sub-agents of its own; `3` one level more; at most 4. The value
is read at every start and every step, so a change applies from the next step. The Block World demo runs `2` as an
experiment.

- Every sub-agent has the four controls (the chat agent's tool list); they act only on the sub-agents it started. At
  the deepest level they refuse: "Nesting is off here (depth 1 of 1): do this part yourself with your own tools."
  A sub-agent that may delegate also gets a short block of rules.
- A child reports to the sub-agent that started it, never to you or the agent you chat with: an idle parent takes a
  turn for the report, a busy one reads it with its next control or in its next turn, and the parent reports the
  whole job upward.
- One budget window for the whole tree (the runs and tokens of your message); at most
  `MaxTeamMembers` (16) sub-agents working at
  once in the whole conversation, every level counted. A refused start names the limit and the count ("16 of 16
  sub-agents are working in this session: wait for one with agent_read or do it yourself."). Agents that mods create
  (`AIService:CreateAgent`, 16 per mod) and NPCs (64 per world) are counted apart and take none of the 16.
- Stop cascades: stopping a sub-agent stops the ones it started; Stop stops every level.
- Each sub-agent keeps its own task journal, so a continued child still applies each of its edits once.
- Plan style does not nest.

## Plan style

`Style = OrchestrationStyle.Plan` keeps the earlier behaviour. When you type a request, the lead:

1. splits it into small tasks, one job each;
2. writes the plan down (`declare_tasks`), so the plan shows up before anything runs;
3. hands each task to a sub-agent (`delegate_task`) with every fact it needs, and waits for its answer;
4. waits for a task that depends on another before starting it;
5. reads every result and continues any incomplete task, or takes it over;
6. checks the outcome with its own tools when it can (logs, a camera capture);
7. answers you in a few sentences: what was done and what did not work.

The overlay's status line shows the plan (`agent: Build four walls 1/3`), the feed gets one line per task (`planned:`,
`working on:`, `done:`, `not done:`, `done by lead:`, `abandoned:`, `failed:`, `stopped:`) and one when the plan ends (`Plan done 3/3.`). A
new instruction sent while a plan runs waits in a queue (`waiting: ...` on the status line) and starts as its
own plan when the current one ends; up to 8 can wait.

`delegate_task` asks at most once for a missing worker outcome. An incomplete result returns
`ok:false`, `done:false`, `error:"task_incomplete"`, `remaining`, and any `blocked_by` value. In the same
world, use the existing `task_id` to carry forward the worker's report and recorded tool work into a retry,
including in a later plan. A failed attempt keeps the task incomplete. After completing the work yourself, call
`declare_tasks` with that `task_id` and `resolution:"done_by_lead"` in the current or a later plan.
Use `resolution:"abandoned"` to close it without success. Unresolved work stays visible in the task row
on both chat surfaces.

## Stop

Stop (the panel's Stop button, or `/stop` in the overlay) ends everything of that agent at once: its running
turn, every sub-agent's running turn and every wait (a sub-agent waiting for a model slot or before it
continues after a timeout), every message and result still waiting, and (in Plan style) every queued
instruction. Nothing of the stopped work starts afterwards. Between your turns, when the overlay's
`/stop` has no answer to stop, `/agents stop` stops the sub-agents. In Team style the stopped sub-agents keep
their memory and what their job already did, so a later request can continue them without repeating an edit. World changes a sub-agent already made stay; undo them as
you would any other change.

## Limits

| Limit                                  | Default   | Meaning                                                                                                                                                                                                   |
|----------------------------------------|-----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Sub-agent runs                         | 64        | `MaxSubAgentCallsPerPlan`, a runaway guard: per player message in Team style (starts, continuations, extra turns for messages), per plan in Plan style; `0` is no cap. One more is refused with the count ("64 of 64 sub-agent runs of this player message are used") and the agent reports what is done; your next message opens a new budget. |
| Tokens                                 | no cap    | A positive `MaxTokensPerPlan` reserves the prompt estimate plus the finite output limit before each provider dispatch, including retries. Concurrent requests wait while in-flight reservations can free enough budget. A request whose allowance exceeds the remaining cap is refused. Reported usage settles the reservation. Missing usage charges the reserved amount. |
| Parallel model requests                | no limit  | `MaxParallelSubAgents` (0) for one conversation's sub-agents, and the CoreAI settings' "Concurrent orchestrator runs" (`AiOrchestrationQueueOptions.MaxConcurrent`, 0) for everything. Set `1` for an endpoint that answers one request at a time (a one-slot local server); otherwise its queued requests time out, and the error names these settings. |
| Turns a completion may start by itself | 4         | Per player message (Team style); later results wait for your next message.                                                                                                                                |
| Sub-agents working at once             | 16        | `MaxTeamMembers`, per conversation, every level counted (Team style); a finished one is remembered for `agent_send` and makes room when a new one starts. |
| Messages waiting for one sub-agent     | 4         | Team style; one more is refused.                                                                                                                                                                          |
| Waiting instructions                   | 8         | Plan style; one more is refused.                                                                                                                                                                          |
| Stall timeout of one step              | 3 minutes | `SubAgentStallTimeoutSeconds`. A step that shows no progress for this long is cut and the job continues. Every chunk, tool call and retry countdown restarts it. `0` turns it off.                         |
| Step budget                            | 5 minutes | The sub-agent's `Deadline`, or `SubAgentStepTimeBudgetSeconds` for all of them (negative turns it off). The step ends after the next finished tool call and the job continues; a wait for a slot does not count. |
| Steps in a row without progress       | 5         | `MaxSubAgentAutoContinues`: continuations after steps without progress. An incomplete reply requires a completed write to reset this count. `0` turns automatic continuation off. |
| Automatic continuations after incomplete replies | 6 | `MaxNotDoneContinuations`: total for the open Team task, across manual resumption. Progress does not reset it. `0` disables those continuations and the single Plan clarification. |
| One turn, all its steps                | none      | `SubAgentTaskTimeBudgetSeconds`, an optional budget; reaching it pauses the job at its next step.                                                                                                        |
| Tool calls in one step                 | none      | `SubAgentMaxToolRoundtripsPerStep`, an optional budget; a definition's `MaxToolCallRoundtrips` (12) bounds a Plan-style delegation only. |
| Background job                         | 10 min without progress | `ToolJobSettings.MaxJobIdleSeconds`; a job that keeps reporting progress is never cut. `MaxJobLifetimeSeconds`, an optional total cap, is off. |
| Wait before continuing after an error  | 2 seconds | `SubAgentAutoContinueDelaySeconds`; not used after a stall or a checkpoint. Stop ends it at once.                                                                                                          |
| Applied edits answered from the journal | on       | `ReplayAppliedSubAgentChanges`: a repeat of an edit an earlier step applied is not applied again.                                                                                                          |
| Levels of sub-agents                   | 1         | `MaxSubAgentDepth`: the lead may start sub-agents, a sub-agent may not start its own; up to 4 (see [Sub-agents of sub-agents](#sub-agents-of-sub-agents)). |
| Tool list of a sub-agent               | the lead's | `SubAgentToolSet`: `SameAsLead`, or `Reduced` (its allowlist only); see [One tool list](#one-tool-list-decided-at-call-time). |
| Children of one sub-agent at work      | no limit  | `MaxSubAgentsPerSubAgent`, an optional cap with nesting on (`0`, the default, is none); the one limit by count is the 16 of the whole tree. It never applies to the agent you chat with. |

- A sub-agent starts from a clean slate: no chat history and no long-term memory of its role, unless its
  definition opts in to memory (`useRoleMemory: true`). When it continues a job, its earlier work on that job
  is sent with the new message (up to 6,000 characters).
- Lua written in a sub-agent's reply is not run; a sub-agent changes the world only through its tools.
- With a request timeout set in the CoreAI settings, a waiting lead and a sub-agent that keeps calling tools
  are not cut off: their progress keeps the timeout from running out. A request that shows no progress for the
  whole window still times out.
- Every request of the chat agent pays for the four tool definitions and the rules: about 690 tokens (tools 500,
  lead add-on 189, measured by `SubAgentTeamToolCostEditModeTests`, which keeps it under a budget). With the mode
  off, or no sub-agent registered, nothing is added. The whole chat start of the Agent is in
  [PROMPT_TOKEN_COSTS.md](../../CoreAI/Docs/PROMPT_TOKEN_COSTS.md#the-start-of-a-game-measured-on-the-request).
- The agent's instructions can be replaced per game (`ILeadInstructionsProvider`, which is told the style), and
  so can the sub-agents and the tool names (`OrchestratorModeOptions`).
- Every limit in the table is a property of the registered `OrchestratorModeOptions` instance and can be
  changed while the game runs; a change applies from a sub-agent's next step.
- From code, `SubAgentTeam.ToolCalls("agent-1")` lists the calls of a sub-agent's current job and how each
  ended (`Succeeded`, `Failed`, `Interrupted` with what the world reported, `Replayed`).
- Plan style uses the same idea for `delegate_task`: the sub-agent's `Deadline` is an idle window there, so a
  delegation that keeps working is never cut by it.

## Troubleshooting

| You see                                            | Why                                                                             | What to do                                                                                  |
|----------------------------------------------------|---------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------|
| The agent never delegates                          | The mode is off, no sub-agent is registered (a scope without the Lua tools has no default one), or the job looked like one or two quick tool calls | `/orchestrator on`; check the project registers sub-agents; ask for a bigger job explicitly |
| `sub-agent budget of this player message is spent` | This message used all its sub-agent runs                                        | Send another message, or raise the limit in the options                                     |
| `agent-1: failed: ...`                            | The sub-agent could not do it; the agent got the reason                         | Read the agent's answer; ask again with more detail                                         |
| `agent-1: paused, work kept: ...`                 | Its job reached a budget (continuations or time); nothing is lost               | Ask the agent to continue it, or raise the limit in the options                             |
| `continuing after a timeout` again and again       | The model server stalls on every step                                           | Check the model server; raise `SubAgentStallTimeoutSeconds` for a slow local model          |
| A result never shows                               | The chat panel runs no turn of its own; the result comes with your next message | Use the in-world chat, or send a message                                                    |
| Every sub-agent fails at once                      | No model is configured for the sub-agents' roles                                | Check the model routing of those roles                                                      |
| (Plan style) the agent answers alone, no plan      | The mode is off, or the turn did not come from a chat surface                   | `/orchestrator on`; check the project registers the mode                                    |
