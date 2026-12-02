# 🏗️ Agent Builder — Custom Agent Constructor

## Quick start: the player's agent in three lines

In a scene with a CoreAI scope and a configured model, the player's agent answers from code:

```csharp
string answer = await CoreAi.Agent.AskAsync("Build a red tower next to me");
await foreach (string text in CoreAi.Agent.StreamAsync("Explain the last mod")) Debug.Log(text);
string idea = await CoreAi.Agent.AskAsync("Name this level", new AgentAskOptions { UseSession = false });
```

`CoreAi.Agent` talks to the built-in universal agent (`BuiltInAgentRoleIds.Agent`). To define an agent of your own
(an NPC, a shopkeeper, a quest giver), use `AgentBuilder` below.

## CoreAi.Agent: the player's agent from code

`CoreAi.Agent` (Unity, `Assets/CoreAiUnity/Runtime/Source/Api/CoreAi.cs`) is one front door to the agent the T overlay
and the F2 chat talk to: the same role (the Agent), the same history and the same orchestrator session. It is a
`CoreAiAgent` (portable core, `Assets/CoreAI/Runtime/Core/Features/Chat/CoreAiAgent.cs`) over a port:
`CoreAiChatServiceAgentPort` in Unity, `OrchestratorAgentPort` for plain C# and tests
(`new CoreAiAgent(new OrchestratorAgentPort(orchestrator, policy, memoryStore, identity))`).

| Member | What it does |
|---|---|
| `AskAsync(message, options, ct)` | Asks and returns the answer. A failed turn throws `LlmRequestFailedException`; no model throws `AgentNotConfiguredException`. |
| `AskResultAsync(message, options, ct)` | Asks and returns the whole `LlmCompletionResult`; never throws for a failure (`Ok = false` with the error, also when no model is set). A stopped turn throws `OperationCanceledException`. |
| `StreamAsync(message, options, ct)` | `IAsyncEnumerable<string>` of the answer's text as it arrives; a failed turn throws at its end. |
| `Send(message, options)` | Starts a turn without awaiting it (a button, a UnityEvent); the answer and any failure arrive through `StatusChanged`. |
| `Stop()` | Stops the session's running turns, the chat windows' included; one-offs keep running. |
| `IsBusy` | True while a session turn this agent started runs. |
| `StatusChanged` | `AgentAskStatus`: `Phase` (`Started`, `Completed`, `Failed`, `Stopped`), `UsesSession`, `Text`, `Error`. |
| `Session` | `History` (the conversation, oldest first), `Clear()`, `Snapshot()` (an `AgentSessionCopy`: role, history, mode, thinking, busy, persisted). |
| `Mode` | The role's runtime tool mode (`AgentToolMode`), from the next request. |
| `Thinking` | The reasoning effort of its calls (`LlmReasoningEffort`; `Default` inherits). |

`AgentAskOptions` (every member optional, per call):

| Option | Default | Meaning |
|---|---|---|
| `UseSession` | true | False is a one-off: no history read or written, no long-term memory writes, its own cancellation scope, so it never waits for the chat's turn and is not stopped with it. |
| `Mode` | null | `NoTools` turns tools off for this call, `ReadOnly` keeps only tools that change nothing; null uses `Mode`. |
| `Thinking` | null | Reasoning effort for this call; null uses `Thinking`. |
| `RoutingProfileId` | empty | Model and endpoint for this call; empty uses the role's routing. |
| `Attachments` | null | Images or text files sent with the message. |
| `SystemPromptAddition` | empty | Instructions for this call only, in the request tail after the cached system prompt. |

Rules:

- **Concurrency.** Session turns are the chat's turns, so start one at a time; a second one sent while one runs is
  queued by the orchestrator. A one-off has no history and its own cancellation scope, so it runs beside the session
  (the orchestrator has no default cap on concurrent runs: `MaxConcurrentOrchestrations` is 0; set 1 for an endpoint
  that answers one request at a time).
- **WebGL.** Everything is async and never blocks a thread. Await the tasks; never call `.Result` or `.Wait()`.
- **No model.** Without a configured endpoint, `AskAsync` and `StreamAsync` throw `AgentNotConfiguredException` and
  `AskResultAsync` returns `Ok = false`, all with: "No model endpoint is configured: open F2 > AI Settings and choose a
  model, or set the backend, base URL and model on the CoreAISettings asset (or call CoreAi.GetSettings() and configure
  it from code)."
- **One-offs are an option, not a second object.** `UseSession = false` covers "ask once without touching the
  conversation", so there is no separate `OneShot` API with copies of every method.
- **Lua.** `AIService:GetAssistant()` talks to the same Agent role and history through the chat's turn engine. The T
  overlay feed and the F2 panel still keep their own transcripts; one shared transcript is planned.
- **Other roles.** The role-addressed calls `CoreAi.AskAsync`, `AskResultAsync`, `StreamAsync`, `SmartAskAsync` and
  `OrchestrateAsync(..., roleId)` stay as they are: they address any role by id (NPCs, other agents).

## Usage without Unity

`AgentBuilder`, `SkillSet`, tool and memory contracts belong to the portable core. It can be built into
`CoreAI.Core.dll` for `netstandard2.1` without the Unity
Editor: [building and referencing in .NET](../../../tools/portable/README.md).

[The console sample](../../../examples/dotnet/README.md) shows a real HTTP client, tool loop, and a skill with
`SKILL.md` plus an extra document. The `CoreAi` Unity facade, scene components, and UI belong to CoreAiUnity; a plain
host provides its own storage, settings, and lifecycle.

## Overview

**AgentBuilder** is a fluent API for quickly creating custom agents with unique tools, prompts, and operating modes. It
makes it easy to add new NPCs to a game without changing the CoreAI core.

## Asynchronous skill readiness

Use `BuildAsync(cancellationToken)` when a registered host policy should be ready before the
builder returns. To prepare configuration without publishing it, use `BuildDetached()` followed by
`await config.ApplyToPolicyAsync(policy, cancellationToken)`. `BuildAsync` also returns a detached
configuration when no global policy has been initialized.

```csharp
AgentConfig merchant = await new AgentBuilder("Merchant", settings)
    .WithSystemPrompt("Help the player trade using the available skills.")
    .WithSkill(tradingSkill)
    .WithSkillAuthoring(skillStore, versionStore)
    .WithAsyncMarshaler(hostMarshaler)
    .BuildAsync(cancellationToken);

await merchant.AskAsync("Which trades are available?", cancellationToken: cancellationToken);
```

The async paths require stores implementing `IAsyncSkillStore` and, when configured,
`IAsyncLuaScriptVersionStore`. Built-in stores provide these capabilities. A legacy custom store can
use the explicit `InlineAsyncSkillStoreAdapter` or `InlineAsyncLuaScriptVersionStoreAdapter` only
when its implementation is already fast and nonblocking. These adapters execute inline; they do
not make filesystem or network work asynchronous. `Build()` and `ApplyToPolicy()` remain synchronous
compatibility paths and may perform inline storage work.

`WithAsyncMarshaler` supplies the existing host callback boundary for hydration and publication.
When omitted, the builder uses `settings.ToolInvocationMarshaler`, then the portable passthrough
marshaler. Unity hosts must supply their initialized host settings or marshaler; passthrough does
not dispatch callbacks to the player loop.

Skill hydration builds a private catalog before publishing the role's tools, prompt, and memory
settings together. An error or cancellation before publication preserves the previously ready role.
Policy skill lookup, dynamic skill additions, and the agent's `read_skill`/`call_skill_tool` proxies
then share the same live catalog. Multi-file skills retain their main document and named references:
the agent reads the complete main document first and can request individual references or all parts.

Concurrent first `AskAsync` calls share one hydration and cannot dispatch before it finishes. Canceling
any waiter, including the first caller, stops only that wait; the remaining callers can still finish.
Failed hydration is retryable. A ready role takes the existing readiness path without rebuilding
its catalog or rereading storage. Two configurations for the same role therefore keep the first-ready
behavior on `AskAsync`; use explicit `ApplyToPolicyAsync` to replace a role. Explicit replacements
serialize, and canceling a waiting replacement does not release the active owner's registration.

An explicit skill configuration or authoring store defines the replacement catalog; it does not
silently copy skills or tool permissions from the old generation. A legacy configuration with no
skills and no authoring preserves already registered skill proxies. Role registration follows the
policy's trimmed, case-sensitive role IDs. Use one consistent role spelling throughout a host.

Async readiness removes waiting on storage from the caller's thread; it is not a guarantee that
arbitrary custom store work or unbounded parsing is cheap. WebGL persistence and frame-time checks
remain host responsibilities. A skill mutation that has already reached storage must settle its
durability/publication outcome: `SkillStoreDurabilityException` means local data was committed but
durability is unconfirmed, while `SkillStorePublicationException` means the committed data was not
published successfully. Neither outcome permits blindly replaying the edit. Revision recording can
fail separately after a skill commits; inspect the existing authoring result's revision warning.

### Capabilities

- ✅ **Unique tools** — any `ILlmTool` for a specific agent
- ✅ **Skills** — named tool+instruction groups with per-request activation
- ✅ **Three response modes** — `ChatOnly`, `ToolsAndChat`, `ToolsOnly`
- ✅ **Memory** — persistent agent memory (read/write/append/clear and granular edits)
- ✅ **Wait tool** — optional `wait(seconds)` tool for polling/cooldowns inside a tool-calling turn
- ✅ **Chat history** — automatic saving of conversation context
- ✅ **Per-agent output budget** — `WithMaxOutputTokens(...)` for roles that should stay short or verbose
- ✅ **Minimal code** — 3–5 lines per agent
- ✅ **Single MEAI pipeline** — the same tool calling for HTTP API and LLMUnity

---

## Per-request system prompts and validation

A custom role normally reports `AgentBuilderIssueCode.MissingSystemPrompt` when it has no
builder-level prompt or built-in fallback. If the host intentionally supplies a non-empty
`AiTaskRequest.SystemPrompt` on every call, declare that contract explicitly:

```csharp
AgentConfig teacher = new AgentBuilder("Teacher")
    .WithPerRequestSystemPrompt()
    .WithOverrideUniversalPrefix()
    .Build();

await orchestrator.RunTaskAsync(new AiTaskRequest
{
    RoleId = teacher.RoleId,
    SystemPrompt = serverPrompt,
    Hint = playerMessage
});
```

`WithPerRequestSystemPrompt()` does not store or inject prompt text. It only tells builder validation
that the host owns the per-request prompt contract. Without either `WithSystemPrompt(...)`, this explicit
declaration, or a built-in fallback, `MissingSystemPrompt` is still reported. No indirect setting such as
`WithOverrideUniversalPrefix()` suppresses the issue.

---

## Skills

`SkillSet` — a group of tools + instructions that the model loads **on demand** via two meta-tools:

- `read_skill(skill_name)` — load instructions + tool schemas
- `call_skill_tool(tool_name, arguments_json)` — execute a skill's tool (the arguments are checked against that tool's
  parameters first)

Skills add two meta-tools, regardless of the number of nested tools. Their schemas load on demand; the catalog of names
and descriptions grows with the skill set. The role's regular tools may be available at the same time.

### Creating skills

```csharp
// name, description (catalog), instructions (loaded via read_skill), tools
SkillSet crafting = new SkillSet("Crafting",
    "Forge weapons and armor from raw materials",
    "1. Call get_recipes to see available recipes.\n" +
    "2. Check inventory via check_inventory.\n" +
    "3. Craft via craft_item with recipe_id and quality.",
    new DelegateLlmTool("get_recipes", "List recipes", new Func<string, string>(type => ...)),
    new DelegateLlmTool("craft_item", "Craft an item", new Func<string, float, string>((id, q) => ...)));

// Without instructions — model relies on tool descriptions
SkillSet combat = new SkillSet("Combat", "Fight enemies",
    new DelegateLlmTool("attack", "Attack target", new Func<string, string>(target => ...)));
```

`DelegateLlmTool` takes a `System.Delegate`. Unity compiles C# 9, where a lambda has no type of its own,
so always wrap it in an explicit delegate type (`new Func<...>(...)`, `new Action(...)`); a bare lambda
fails with CS1660.

Skill tools may be normal tools or actions. A `DelegateLlmTool` backed by `Action`, `Func<T>`, or an async delegate can
live inside a `SkillSet`; the model still calls it through `call_skill_tool`. Void actions return
`{"success":true}` so the next model step receives an explicit tool result. For hosts that need a fully explicit
JSON contract, implement `IJsonInvocableLlmTool`; the skill proxy invokes that interface directly instead of using
manual reflection.

A `DelegateLlmTool` carries the same per-tool contract flags as a tool class, as settable properties:
`AllowDuplicates`, `EndsTurn`, `ToolTimeoutMsOverride`, and `IsMutating`. Set `IsMutating = true` on any
delegate with a side effect (spawn, save, server write) so the policy never runs it concurrently with another
mutating call — the default `false` means "read-only, safe to overlap". See
[TOOL_AUTHORING_GUIDE.md](../../CoreAiUnity/Docs/TOOL_AUTHORING_GUIDE.md) for the full semantics.

### From file

```csharp
// Instructions from a .txt file
SkillSet quiz = SkillSet.FromFile("Quiz", "Quizzes and tests",
    "Assets/Skills/quiz.txt", tool1, tool2);

// From TextAsset (Resources, WebGL)
SkillSet quiz = SkillSet.FromTextContent("Quiz", "Quizzes", textAsset.text, tool1, tool2);
```

A skill can be authored across several files. The first document is the complete main file, usually `SKILL.md`;
the rest are references, examples, and case-specific rules. Empty additional documents
are skipped, but an empty main file is never replaced by a reference.

```csharp
SkillSet quiz = SkillSet.FromFiles("Quiz", "Quizzes and tests",
    new[] { "Assets/Skills/quiz-overview.md",
            "Assets/Skills/quiz-scoring.md",
            "Assets/Skills/quiz-edge-cases.md" },
    tool1, tool2);

// No file system (Unity TextAssets, WebGL): supply the parts by name
SkillSet quiz = SkillSet.FromTextParts("Quiz", "Quizzes and tests",
    new[]
    {
        new KeyValuePair<string, string>("overview.md", overviewAsset.text),
        new KeyValuePair<string, string>("scoring.md", scoringAsset.text)
    },
    tool1, tool2);
```

A skill built from exactly **one** source keeps its text unchanged and gets no heading, so `FromFile`
and `FromTextContent` behave exactly as they always did.

### Main file, single reference, or whole skill

`read_skill(skill_name)` returns the main document in full plus an index of the remaining documents.
`section` selects one document, while `all: true` loads the whole skill in registration order.
Passing `section` and `all: true` together is not allowed: the response contains an explicit error.

```text
read_skill("Quiz")
  → instructions: <overview.md body>      section: "overview.md"
    sections:     ["scoring.md", "edge-cases.md"]

read_skill("Quiz", "scoring.md")
  → instructions: <scoring.md body>       section: "scoring.md"

read_skill(skill_name: "Quiz", all: true)
  → instructions: <all documents in order>
```

A skill built from a **single** source is returned exactly as it always was — full text, no `section`,
no index. Nothing about existing one-document skills changes.

For a link such as `[API](references/api.md)`, register a document named `references/api.md`.
The agent can read it via `section: "references/api.md"`, including in WebGL without a file system.
Relative paths preserve directories: `examples/api.md` and `references/api.md` are different documents.
Absolute paths, `..`, and duplicate names after normalization are rejected when the skill is created.

```csharp
SkillSet skill = SkillSet.FromFiles("Crafting", "Item crafting", skillRoot,
    new[] { "SKILL.md", "references/api.md", "examples/api.md" }, craftTool);
```

For an embedded application, use `FromTextParts` with the same relative names and already
loaded strings. `SkillSetDefinition.Sections` preserves documents when moving between CoreAI
and Unity. `SkillSetAsset.SetInstructionAssets` accepts `TextAsset` instances and logical paths; it is a runtime API
that does not need `AssetDatabase`. Single-file `Instructions` stays compatible.

The MCP `read_skill` tool uses the same read result and `section`/`all` arguments, keeping
the historic `name` argument instead of `skill_name`.

Tool schemas are listed at **every** stage, entry and section alike: a reader that fetched one section
still needs to know what it may call, and hiding that would only cost it another round trip.

`MutableSkillCatalog` updates already created read and call tools without re-registration:
additions, replacements, and removals are visible to the next request. A narrowed permission list is not widened
by a catalog update. Different implementations of one tool name are rejected before publication:
the schema read by the agent must match the invoked implementation. The catalog carries a change
counter (`Version`); the tool map behind `call_skill_tool` and the index behind `read_skill` are derived
from it once per version, so a call on an unchanged catalog does not re-create the skill tools'
MEAI functions or re-serialize their schemas.

### Tools do not depend on reading the skill

`read_skill` defers the **instructions**, never the ability to invoke. A skill's tools are callable at
any point: a model that already knows the tool name can call it without reading the skill first,
reading one skill never gates another's tools, and a skill registered mid-session — including one the
model authored for itself — is invocable immediately. The catalog in the system prompt carries only
names and one-line descriptions; the body arrives solely through `read_skill`.

### SkillSetAsset — via Inspector

`Create → CoreAI → Skill Set Asset` — ScriptableObject for designers.

| Field                             | Purpose                                                                                           |
|-----------------------------------|---------------------------------------------------------------------------------------------------|
| **Skill Name**                    | Name shown in the catalog                                                                         |
| **Description**                   | Short one-liner                                                                                   |
| **Instructions Asset**            | `.txt` / `.md` TextAsset with full instructions                                                   |
| **Additional Instruction Assets** | More files for a skill written across several documents; they follow the one above, in list order |
| **Instruction Path**              | Logical path of the main document, e.g. `SKILL.md`; when empty, the TextAsset name is used        |
| **Additional Instruction Paths**  | Relative paths of additional documents in the order of the matching TextAssets                    |
| **Inline Instructions**           | Or type directly in Inspector (used if no TextAsset is assigned)                                  |

With more than one file assigned, each is introduced by a `## filename` heading. A single file keeps
its text exactly as written.

```csharp
[SerializeField] SkillSetAsset craftingAsset;

void Start()
{
    SkillSet skill = craftingAsset.BuildSkillSet(
        new DelegateLlmTool("get_recipes", "List recipes", new Func<string, string>(type => ...)),
        new DelegateLlmTool("craft_item", "Craft item", new Func<string, string>(id => ...)));

    new AgentBuilder("GameMaster")
        .WithSkill(skill)
        .Build()
        .ApplyToPolicy(policy);
}
```

Editor and bootstrap tooling can also create or update the asset from a portable definition:

```csharp
craftingAsset.ApplyDefinition(new SkillSetDefinition
{
    Name = "Crafting",
    Description = "Forge weapons and armor",
    Instructions = "Read recipes, check inventory, then craft."
});
```

### Registering skills

```csharp
AgentConfig gm = new AgentBuilder("GameMaster")
    .WithSystemPrompt("You are a Game Master. Read the relevant skill before using its tools.")
    .WithSkill(crafting)
    .WithSkill(combat)
    .WithMode(AgentMode.ToolsAndChat)
    .Build();
gm.ApplyToPolicy(policy);

// Or in bulk:
new AgentBuilder("RPG").WithSkills(crafting, combat, lore).Build();
```

### Invoking

```csharp
await orch.RunTaskAsync(new AiTaskRequest {
    RoleId = "GameMaster",
    Hint = "Craft me an iron sword"
});
// Model: sees catalog → read_skill("Crafting") → call_skill_tool("get_recipes", "{\"type\": \"sword\"}") → response
```

`call_skill_tool` checks the arguments against the target tool before binding it. A call that omits a
required argument (`call_skill_tool("get_recipes", "{}")` for the `type` parameter above) or passes a
value of the wrong type (`"yes"` for a `bool`) is refused: the model gets an error that names the tool
and the argument, lists the expected parameters, says the tool was **not** executed, and shows how to
retry. "Missing" means the key is absent or `null`; an empty string is a present value and reaches
the tool, so validate `""` inside the tool when it is not meaningful.

### Preloading a skill (force-inject, no model turn)

Sometimes the host wants a skill **loaded right now** — without waiting for the agent to call
`read_skill`. `CoreAi.InjectSkillIntoHistory` pushes the skill's `read_skill` payload (instructions +
tool schemas) straight into the role's history. It does **not** run a model turn: the agent does not
start answering, the content is just added to its history and read on its next turn.

```csharp
// Host already holds the SkillSet it built — push it into the agent's history at any moment.
CoreAi.InjectSkillIntoHistory("GameMaster", crafting);

// Portable core (no Unity): inject into any IAgentMemoryStore directly.
AgentSkillInjection.InjectSkillIntoHistory(memoryStore, "GameMaster", crafting);
```

The message is stored with the internal `"tool"` history role: it is **replayed to the model** (the
orchestrator maps `"tool"` history to a user-role context message) but **hidden from the visible chat**,
so the conversation stays clean. Returns `false` for a null store/skill or a blank role id.

### Saving authored skills and write errors

`SkillAuthoringCoordinator` first validates the change, then persists it via `ISkillStore`
and only after a successful write updates the `MutableSkillCatalog`. A create, update, or
delete error keeps the previous skill in the catalog; a disk error is never reported as a successful publication.
`NullSkillStore` deliberately keeps skills in the current process only.

Authored tool allowlists use the callable names advertised to the model. A multi-function wrapper
named `scene_tool` may expose `find_objects` and `get_hierarchy`; authoring a skill with only
`find_objects` retains that function alone through editing and rehydration. It does not grant its sibling.
Host-registered skills, including wrapper and profile skills, are read-only to `manage_skills`.
Create a differently named authored skill instead of editing or deleting a host skill. Ownership follows
the skill registered under a name now: a host skill added later under a name the agent had written is
read-only from then on, and names that only pass for a host skill (`rbx_api` next to `Rbx API`) are refused.
An authored skill grants no tool: `call_skill_tool` runs its tools only while the role still has them.

A role built with `WithSkillAuthoring` is switched at runtime, from its next turn, with
`policy.SetSkillAuthoringEnabled(roleId, enabled)` and `policy.SetSkillAuthoringLimits(roleId, limits)`;
`policy.IsSkillAuthoringEnabled(roleId)` reports whether the role offers `manage_skills`. Off removes the
tool and its prompt line and keeps the authored skills readable. A request that does not offer `manage_skills`
(a restricted sub-agent of the role) gets no authoring line. See
[LLM_TOOLS.md](LLM_TOOLS.md#agent-authored-skills-manage_skills) for the safety rules and the measured cost.

#### Per-world authoring: one opt-in switch, including at runtime

Framework defaults and built-in roles do not enable authoring. In Unity, apply the host configuration
after installing tools/skills, and retain the provider for the lifetime of the policy:

```csharp
WorldSkillStoreProvider stores = new();
WorldSkillAuthoringOptions options = new() { Enabled = true };
stores.Apply(policy, options, () => currentPublishedWorldId);
options.Enabled = false;
stores.Apply(policy, options, () => currentPublishedWorldId);
```

Both types are in `CoreAI.Infrastructure.Llm`. Reapplying changes the next turn without rebuilding an
agent; off removes `manage_skills` and its one prompt line but retains stored skills for reading, also when the
provider is first applied with authoring off. Off adds no tool or prompt token to a role.
`Roles` defaults to `Agent`; limits and `RequireKnownTools` are configured on the same options
and changed through the same `Apply` API. The default store is
`CoreAI/Skills/worlds/<sha256(exact world id)>/{skills/,versions.json}` under `CoreAiStorageRoot`.
Use the currently published world's stable id so existing tools follow world switches. Any game may
use this block; the Block World scene opts in through its module's `skillAuthoring.Enabled` setting
and exposes `SetSkillAuthoring(options)` at runtime. Restricted Team definitions also allow the three
skill tools explicitly. For a custom store/non-Unity host, `ScopedSkillAuthoring.Enable` accepts a
callback returning a `SkillAuthoringScope` backed by the host's stores.
See [LLM_TOOLS.md](LLM_TOOLS.md#per-world-authoring-and-runtime-switching-unity-host) for layout,
resource limits, Team access and measured token overhead.

A custom LLM adapter binds declarative memory targets for the admitted role with
`CallSkillToolLlmTool.BindForRole(proxy, memoryStore, roleId)`. Build one invocation-local effective
tool list and use it for both execution policy and native function expansion. The returned proxy keeps
the catalog and restrictions; it never changes shared skill objects. The role comes from the admitted
request, not from model arguments. Other callable targets keep their original bindings and metadata.

`SkillRecord.Sections` preserves the skill structure: the first document is the complete main file,
the rest are addressable references. Legacy JSON without `Sections` stays single-file and uses
`Instructions`. On `Update`, `instructions: null` keeps all documents; a non-empty
or empty string value replaces **only the main document**, keeping its path and all
additional files. Changing the description or allowlist does not flatten the package. `Instructions`
is kept as a compatible rendering of the whole skill; `Sections` is the structural source.

`FileSkillStore` uses a shared canonical-directory lock across all instances for reading,
legacy-file discovery, migration, `Save`, `Delete`, and publication. This serializes operations even
across different skills in one directory; separate directories are independent. On Windows, case and
a trailing path separator do not create a second lock. Do not access one
store via different file symlinks/aliases or from several processes at once: this synchronous adapter provides no
inter-process lock.

Directory state is leased by live stores and admitted operations, including queued waiters. Disposal
rejects new operations and lets admitted work settle before releasing the lease. Completed, disposed
directories without pending confirmation leave the shared registry; `SharedDirectoryStateCount` and
`HasPendingDurabilityConfirmation` expose the retained state.

When `confirmDurabilityAsync` is supplied, synchronous mutation APIs reject create/update/delete
with `NotSupportedException` before writing or publishing. Use the asynchronous coordinator/store APIs
to await that hook. A rejected synchronous call has no committed effect to replay. Engine-owned WebGL
persistence without a custom asynchronous hook continues to support synchronous writes; its receipt
means automatic persistence is armed. A failed confirmation after an asynchronous commit retains the
explicit committed/unconfirmed outcome and must be reconciled before retrying a mutation.

A skill's logical name is case-insensitive on Windows, Linux/Android, and WebGL. A new path looks like
`skill-v2-<SHA-256>.json`, where the hash is computed over the strict UTF-8 bytes of the originally persisted
`Id.Trim()`.
Case-variant lookup uses `OrdinalIgnoreCase`; an update keeps the original `Id` and path.
Upper-casing is not used as identity: different Unicode names may share
the same upper-cased form. Malformed Unicode identifiers are rejected by strict UTF-8 encoding so that replacing damaged
characters cannot create the same key. Colons and other name characters no longer depend on file-system
rules. Writes go through a unique temporary file plus atomic replacement.

Legacy JSON files are discovered by persisted `Id`, checking the old Windows
or Unix file name as well as the former `skill-<SHA-256>.json`. A single found copy is moved by atomic rename in the
same directory,
byte-for-byte, then the content change is applied. If the change fails, the previous
content is preserved; the name may already be canonical. Deleting by a different case removes the same
logical skill and leaves no stale copy behind for recovery on the next start.

If two copies of one name are found, the store picks no winner and publishes neither
via `List`. A corrupt, inaccessible, or misnamed existing JSON blocks
mutations in that directory: it cannot be safely proven that it holds no mutable skill.
`TryLoad` returns `false` with an empty result and diagnostics; writes/deletes throw.
To recover, stop using the store, back up the directory, inspect
the `Id` and contents of the conflicting files, then manually keep one verified record under its
correct legacy or canonical name. Do not delete an unknown copy just to bypass the error;
there is no automatic conflict resolution.
A store with its own transactions may implement `ICommittedSkillStore.MutateAndPublish`:
the publication callback runs after the write, before the key lock is released. Coordinator order is
the directory lock first, then the store lock. The callback must be short, synchronous, and must not re-enter
the store or coordinator; re-entry is rejected before waiting on the lock. If the callback
throws, `SkillStorePublicationException` explicitly reports that the write already completed
and was not rolled back. Such an operation must not be retried as a failed write without checking state.
For legacy implementations, the extension orders the transaction and publication within one instance;
shared physical storage behind different instances must provide its own committed contract.

`ListSkills` and `GetSkill` return content and version from a single record snapshot. In the no-persistence
mode, versions are kept within the live catalog, including across
coordinator replacement; separate catalogs do not share this data. Deletion clears both the record and its metadata.
`ScopedSkillAuthoring` with a `NullSkillStore` keeps one session store per store instance, shared by every role and
call of that scope.
History recording follows the main commit and publication inside the same store lock, so
another coordinator cannot write the next revision before the previous one. If only
history is unavailable, the change is already in effect: `manage_skills` returns `success: true`, `committed: true`,
`revision_recorded: false` plus a warning. Do not retry such a change: restore the history
store separately. Without configured history, `revision_recorded` is `null`.
`ListRevisions` accepts name case variants, including after a skill deletion. Re-creating
with different case (`Guide` → delete → `guide`) plus a restart uses the single
surviving history key `skill:Guide`: the original revision is preserved and the new body is written as
the next revision. This rule applies to skills only; plain Lua-key comparison is unchanged.
Matching uses `OrdinalIgnoreCase`, without converting Unicode names to upper or lower case.
If legacy data already holds several keys for one skill (`skill:Guide` and `skill:guide`),
CoreAI merges and overwrites neither. After a skill change, `committed: true`,
`revision_recorded: false` and a warning are returned; history reads and conflicting-skill loads explicitly
report an error. Fix the key conflict separately, keeping both histories. Without surviving
history, creation seeds it as usual. Key resolution and writes are ordered across coordinators of one
revision-store instance; on catalog load, keys are read in one batched snapshot.
`ListSkills` takes one batched store snapshot per call and merges only live-catalog records.

On WebGL, the synchronous `FileSkillStore` acknowledges the write to the virtual file system and calls
`CoreAiWebGlPersistence.Sync()`, which reports whether the engine's automatic `persistentDataPath`
persistence is armed for this page. `true` means the write has been handed to it; it is **not** a
claim that the IndexedDB transaction has committed, because Unity exposes no such signal. `false`
means the page never armed that persistence, so the write dies with the tab — the store surfaces that
as a visible failure. Nothing here waits: `SyncAsync` returns the same answer immediately, and a busy
lock on WebGL fails explicitly without blocking the thread.

### Registration and execution

1. `WithSkill()` stores the `SkillSet` — tools are **not** added to the model's tool list
2. `ApplyToPolicy()` appends the static skill catalog to the stable system prompt prefix and registers `read_skill` +
   `call_skill_tool`
3. Model sees the catalog (skill names + descriptions), calls `read_skill(name)` to load instructions + tool schemas
4. Model calls `call_skill_tool(tool_name, arguments_json)` to execute tools through the proxy; a
   missing required argument or a type-mismatched one is refused before the tool is bound, and the
   refusal tells the model the expected parameters
5. The two meta-tools stay constant; the catalog and read documents occupy context as skills grow.
6. Tool results are returned to the model as normal tool output; empty or void action results become
   `{"success":true}` instead of disappearing.

### API

| Member                                         | Description                                                      |
|------------------------------------------------|------------------------------------------------------------------|
| `Name`                                         | Skill name                                                       |
| `Description`                                  | Short description (catalog)                                      |
| `Instructions`                                 | Full instructions (on-demand)                                    |
| `Tools`                                        | Tools in this skill                                              |
| `ToolNames`                                    | `string[]` of tool names                                         |
| `MergeToolNames(params SkillSet[])`            | Merge names from multiple skills                                 |
| `FromFile(name, desc, path, tools)`            | Create from file                                                 |
| `FromFiles(name, desc, paths, tools)`          | Create from several files, joined under `## name` headings       |
| `FromTextContent(name, desc, text, tools)`     | Create from text                                                 |
| `FromTextParts(name, desc, namedParts, tools)` | Create from several named parts, joined under `## name` headings |
| `JoinInstructionParts(namedParts)`             | Join named parts under `## name` headings                        |
| `IJsonInvocableLlmTool`                        | Optional direct JSON invocation contract for skill proxy tools   |

### Best practices — when to use skills vs direct tools

**Use `WithSkill()` when:**

- The agent has **many tools** it doesn't always need (e.g. 5 skills × 4 tools = 20 tools, but any single request uses
  2–4)
- Tools require **detailed instructions** (complex protocols, multi-step workflows, secret parameters)
- You want to **reduce context window usage** — only 2 meta-tools are sent regardless of total tool count
- Different game scenarios activate **different tool subsets** (crafting vs combat vs trading)

**Use `WithTool()` directly when:**

- The agent has **few tools** (1–3) that it always needs
- The tool is simple enough that its description is self-sufficient
- You need **minimum latency** — direct tools skip the read_skill → call_skill_tool round-trip

**Mixing both:**

```csharp
AgentConfig agent = new AgentBuilder("GameMaster")
    .WithTool(memoryTool)            // always needed → direct
    .WithSkill(craftingSkill)        // used sometimes → on-demand
    .WithSkill(combatSkill)          // used sometimes → on-demand
    .Build();
// Model sees: memory (direct) + read_skill + call_skill_tool = 3 tools total
```

### Context optimization tips

| Technique                        | Savings                        | How                                                                                                            |
|----------------------------------|--------------------------------|----------------------------------------------------------------------------------------------------------------|
| **Skills for rarely-used tools** | ~50-100 tokens per hidden tool | Move tools into skills, model loads only what it needs                                                         |
| **Short tool descriptions**      | ~10-20 tokens per tool         | Use concise descriptions: "List recipes" not "Returns a list of all available crafting recipes in JSON format" |
| **File-based instructions**      | 0 tokens until read            | `SkillSet.FromFile()` — instructions load only when `read_skill` is called                                     |
| **Skill grouping**               | Fewer read_skill calls         | Group related tools into one skill (e.g. all crafting tools together)                                          |

**Token math example:**

- 10 skills × 5 tools = 50 tools
- Without skills: ~50 tools × ~80 tokens/tool = **~4,000 tokens** per request
- With skills: 2 meta-tools × ~80 tokens + catalog ~200 tokens = **~360 tokens** per request
- **Saving: ~91%** of tool-related context

This is arithmetic on the assumed sizes above, not a measurement. The measured table for the tools,
skills and prompts this package ships is [PROMPT_TOKEN_COSTS.md](PROMPT_TOKEN_COSTS.md): the three bundled
skills cost about 366 tokens per request behind the two meta-tools against about 14,126 inlined (counted
with the repository's fallback counter, about 0.25 tokens per Latin character, so an estimate of the
provider's count). Real tool definitions and catalogs vary, so count your own with the provider-reported
token usage before relying on a figure.

### How the proxy works (for advanced users)

The proxy does not manually reflect delegate parameters or `Task.Result`. It first uses `IJsonInvocableLlmTool`
when the tool implements it; otherwise it falls back to the existing MEAI `AIFunction` contract exposed by
`IAIFunctionLlmTool` / `IAIFunctionsLlmTool`.

```
User: "Craft me an iron sword"
  ↓
Model sees system prompt with catalog:
  - Crafting — Forge weapons and armor
  - Combat — Fight enemies
  ↓
Model calls: read_skill("Crafting")
  → Returns: instructions + tool schemas:
    { tool_name: "get_recipes", parameters: [{name: "type", type: "string"}] }
    { tool_name: "craft_item", parameters: [{name: "recipe_id", type: "string"}] }
  ↓
Model calls: call_skill_tool("get_recipes", "{\"type\": \"sword\"}")
  → Proxy finds get_recipes delegate, parses JSON, checks required arguments and types, invokes it
  → Returns: [{recipe_id: "iron_sword_01", materials: [...]}]
  (call_skill_tool("get_recipes", "{}") would be refused here: "type" is required,
   the tool is not executed, and the error lists the expected parameters)
  ↓
Model calls: call_skill_tool("craft_item", "{\"recipe_id\": \"iron_sword_01\"}")
  → Proxy routes to craft_item
  → Returns: {success: true, item: "Iron Sword"}
  ↓
Model: "Your Iron Sword has been forged! ⚔️"
```

---

## Quick start

### 1. Create an agent

```csharp
AgentConfig merchant = new AgentBuilder("Blacksmith")
    .WithSystemPrompt("You are a blacksmith. When player asks to buy, call get_inventory first.")
    .WithTool(new InventoryLlmTool(myInventoryProvider))
    .WithMemory()  // Persistent memory
    .WithWaitTool(10) // Optional: let the model wait before polling again
    .WithMode(AgentMode.ToolsAndChat)
    .Build();

// Registers the agent's tools, memory, and chat history in the shared policy.
// The orchestrator uses the policy so that when the "Blacksmith" role is invoked,
// the correct tools and settings are wired automatically.
merchant.ApplyToPolicy(policy);
```

### 2. Configure the backend (unified settings)

```
Assets → Create → CoreAI → CoreAI Settings
```

In the Inspector, choose **LLM Backend**:

- **Auto** — picks LLMUnity or HTTP API automatically
- **LlmUnity** — local GGUF model
- **OpenAiHttp** — HTTP API (LM Studio, OpenAI, Qwen)
- **Offline** — no model (stub)

### 3. Invoke the agent

**🟢 Primary — `AskAsync` (await):**

```csharp
// Returns the model's text response:
string response = await merchant.AskAsync("Show me your swords");
Debug.Log(response);

// With an explicit orchestrator (for tests / custom setups):
IAiOrchestrationService orch = container.Resolve<IAiOrchestrationService>();
string response2 = await merchant.AskAsync(orch, "Show me your swords");
```

**🟡 Convenience — `AskWithCallback` (fire-and-forget, no async):**

```csharp
// One line! No await, no container. Errors are logged, not thrown.
merchant.AskWithCallback("Show me your swords");

// With a callback when done (receives the text response):
merchant.AskWithCallback("Show me your swords", (response) => Debug.Log(response));
```

> 💡 Both use the global `CoreAIAgent.Orchestrator` — it auto-initializes at scene start with `CoreAILifetimeScope`.
> `AskWithCallback` is for callback-style call sites (UI buttons, UnityEvents); the old `Ask(...)` is an `[Obsolete]`
> alias of it.
> The callback is marshaled to the caller's `SynchronizationContext` when one exists (for example, the Unity main
> thread); when called from a thread without a `SynchronizationContext`, the callback may run on a background thread and
> must not touch `UnityEngine` APIs.

**🔴 Advanced — full control:**

```csharp
// Via the orchestrator directly:
await orch.RunTaskAsync(new AiTaskRequest
{
    RoleId = "Blacksmith",
    Hint = "Show me your swords",
    Priority = 10,
    SourceTag = "npc_dialogue"
});

// Or via a manual LLM client (for tests / custom pipeline):
// supportsNativeToolCalling comes from an explicit setting or from probing the chosen endpoint.
// Never assume true for LLMUnity without checking: whether the native tool_calls channel is open
// depends on the llama.cpp build behind it, and assuming it when it is closed loses every call.
MeaiLlmClient client = MeaiLlmClient.CreateHttp(coreAiSettings, logger,
    supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore);
LlmCompletionResult result = await client.CompleteAsync(new LlmCompletionRequest
{
    AgentRoleId = "Blacksmith",
    SystemPrompt = merchant.SystemPrompt,
    UserPayload = "Show me your swords",
    Tools = merchant.Tools
});

// WHY: UI and persistence consume only the assistant answer.
Debug.Log(result.Content);

// WHY: Reasoning is optional ephemeral diagnostics, never agent memory or chat history.
Debug.Log(result.ReasoningContent);
```

> **Response contract (7.0.7+):** `LlmCompletionResult.Content` is the only final assistant answer.
> Provider `reasoning_content`, `reasoning`, `reasoningContent`, and inline `<think>` spans live only in
> `ReasoningContent`. Empty provider content stays empty (and may surface as `LlmErrorCode.EmptyResponse`);
> CoreAI never substitutes reasoning as an answer.

> 🛡️ **Built-in spam protection (call cancellation):**
> Both methods (`AskWithCallback` and `AskAsync`) pass the actor's session id as `CancellationScope`, and the
> queued orchestrator scopes cancellation per (session, role).
> That means **if you call `merchant.AskWithCallback()` again while the first request is still generating, the old
> request is stopped and reported as `Cancelled`** and the new one runs. This saves CPU and tokens on double-clicks or
> message spam to the same NPC.
> A stopped request is never retried or sent to a fallback backend, and a fault it reports while stopping is
> not presented as a provider error. A request whose *own* caller token was cancelled is `Cancelled` in every
> layer whatever the transport reports; only a deadline that fires while the caller is still waiting is a
> `Timeout`.

---

## 📋 Ready-made recipes — copy and use

> 💡 Each recipe is **complete** working code. Copy, rename, done.

### Recipe 1: Blacksmith (sells items + remembers purchases)

```csharp
// 1. Create the agent
AgentConfig blacksmith = new AgentBuilder("Blacksmith")
    .WithSystemPrompt(@"You are a blacksmith NPC. When player asks to buy,
FIRST call get_inventory tool. Then respond in-character with items and prices.
Remember what the player bought using memory.")
    .WithTool(new InventoryLlmTool(myInventoryProvider))
    .WithMemory()
    .WithChatHistory()
    .Build();

// 2. Invoke (one line!) — the first Ask auto-registers the agent with the global
//    CoreAIAgent.Policy, so no manual registration step is needed.
blacksmith.AskWithCallback("What do you have?");
```

> **`ApplyToPolicy` is now optional.** `AskAsync`/`AskWithCallback` register the built config with the
> global `CoreAIAgent.Policy` on first use, so newcomers can go straight from `Build()` to `Ask*()`.
> Call `blacksmith.ApplyToPolicy(policy)` explicitly only when you target a **custom** `AgentMemoryPolicy`,
> or want the role registered up front (e.g. before routing a task to it through the orchestrator directly).

### Recipe 2: Storyteller (chat only, no tools)

```csharp
AgentConfig storyteller = new AgentBuilder("Storyteller")
    .WithSystemPrompt("You are a campfire storyteller. Share tales about the game world.")
    .WithChatHistory()           // Remembers the conversation
    .WithTemperature(0.7f)       // More creative replies
    .WithMaxOutputTokens(512)    // Cap this role's response length
    .WithMode(AgentMode.ChatOnly)
    .Build();

// Build() registers the role when CoreAI is already running; Ask* registers it otherwise.
// Call ApplyToPolicy only for a custom AgentMemoryPolicy.

// Fire-and-forget with callback (logs the response):
storyteller.AskWithCallback("Tell me a story", (s) => Debug.Log(s));
```

### Recipe 3: Guard (fires an action on trigger)

```csharp
AgentConfig guard = new AgentBuilder("Guard")
    .WithSystemPrompt(@"You are a city guard.
If the player admits to a crime, you MUST call the 'alarm' tool immediately.")
    .WithEventTool("alarm", "Sound the alarm when player confesses a crime")
    .WithChatHistory()
    .Build();

guard.ApplyToPolicy(CoreAIAgent.Policy);

// In any script, subscribe to the event:
CoreAiEvents.Subscribe("alarm", () => audioSource.PlayOneShot(alarmSound));
```

### Recipe 4: Background analyzer (tool calls only, no text)

```csharp
AgentConfig analyzer = new AgentBuilder("SessionAnalyzer")
    .WithSystemPrompt("Analyze session telemetry. Save key observations to memory.")
    .WithMemory(MemoryToolAction.Append)
    .WithTemperature(0.0f)         // Strictly deterministic
    .WithMode(AgentMode.ToolsOnly) // Does not reply with text
    .Build();

analyzer.ApplyToPolicy(policy);
```

### Recipe 5: Game Master (generates game mechanics on the fly)

Combining `AgentBuilder` and `LuaLlmTool` lets agents **write and change game rules at runtime.** If your game keeps
some logic in a global `LuaCsSecureEnvironment` (e.g. damage calculation, spawn odds, or item prices), you can expose
that environment to a Game Master agent. `LuaLlmTool` and the sandbox ship in `com.neoxider.coreaimods`;
`MySharedLuaExecutor` stands for your own `LuaTool.ILuaExecutor` over that sandbox.

```csharp
// 1. You have a shared Lua sandbox the game uses for damage
LuaCsSecureEnvironment sandbox = new();
LuaState state = sandbox.Create(new LuaCsApiRegistry());
sandbox.RunChunk(state, "function calculate_damage() return 10 end");

// 2. Create a tool for the agent with access to that sandbox
AgentConfig master = new AgentBuilder("GameMaster")
    .WithSystemPrompt("You are the GameMaster. You manage game mechanics. Change lua functions on the fly based on player complaints.")
    // Pass our executor
    .WithTool(new LuaLlmTool(new MySharedLuaExecutor(sandbox), settings, logger))
    // Allow the agent to change mechanics multiple times in a row
    .WithAllowDuplicateToolCalls(true)
    .WithMode(AgentMode.ToolsOnly)
    .Build();

master.ApplyToPolicy(CoreAIAgent.Policy);

// In-game the player complains it's too hard...
master.AskWithCallback("Players say the game is hard. Multiply damage in calculate_damage() by 5!");

// The model will call execute_lua ("function calculate_damage() return 50 end")
// and from the next frame your game damage becomes 50!
```

---

## Agent response modes

### 1. ChatOnly — chat only

The agent **does not use tools**. It only replies with text based on the system prompt and chat history.

**When to use:** `PlainChat`, `SmartChat`, storyteller, guide NPC

```csharp
AgentConfig storyteller = new AgentBuilder("Storyteller")
    .WithSystemPrompt("You are a campfire storyteller. Share tales about the game world.")
    .WithChatHistory()  // Remember prior lines
    .WithMode(AgentMode.ChatOnly)
    .Build();
```

**Behavior:**

- ❌ Sends no tools only with `.WithModeEnforcement()`. Without it, tools, skills or tool profiles you added are
  still offered to the model in this release, and `Build()` reports `ChatOnlyModeOffersTools`; a ChatOnly agent
  with no tools added has none to call either way.
- ✅ Replies with text
- ✅ Remembers chat history when `WithChatHistory()` is configured; a memory store alone does not add
  tool results to the context because an enforced ChatOnly agent makes no tool calls.

---

### 2. ToolsAndChat — tools + chat (default)

The agent **calls tools** when it needs data, then **replies with text** based on the results.

**When to use:** merchant, crafter, advisor, quest giver

```csharp
AgentConfig merchant = new AgentBuilder("Merchant")
    .WithSystemPrompt("You are a shopkeeper. Check inventory before offering items.")
    .WithTool(new InventoryLlmTool(inventoryProvider))
    .WithMemory()  // Memory: what the player bought
    .WithChatHistory()  // History: prior conversations
    .WithMode(AgentMode.ToolsAndChat)
    .Build();
```

**Behavior:**

- ✅ Calls tools when needed
- ✅ Replies with text based on tool output
- ✅ Remembers memory and chat history
- ✅ By default uses a streaming override for stable tool calling in stream (single-cycle), unless you set
  `WithStreaming(...)` explicitly

**Example workflow:**

```
Player: "What do you have?"
  ↓
Merchant: {"name": "get_inventory", "arguments": {}}  ← calls tool
  ↓
Tool: [Iron Sword(50), Potion(25), Armor(100)]        ← receives data
  ↓
Merchant: "I have an Iron Sword for 50 coins..."     ← replies from data
```

---

### 3. ToolsOnly — tools only

The agent **only calls tools**. It does not reply with text to the player. Used for background tasks.

**When to use:** background analyzer, auto-crafter, telemetry collector

```csharp
AgentConfig analyzer = new AgentBuilder("BackgroundAnalyzer")
    .WithSystemPrompt("Analyze session telemetry and detect anomalies.")
    .WithTool(new TelemetryLlmTool(telemetryProvider))
    .WithMode(AgentMode.ToolsOnly)
    .Build();
```

**Behavior:**

- ✅ Calls tools
- ❌ Does not reply with text (or minimal reply)
- ✅ Suited for automated tasks
- ✅ By default uses a streaming override for tool calling in the streaming pipeline, unless you set `WithStreaming(...)`
  explicitly

---

## Memory vs chat history

The admitted actor's effective memory scope is immutable for the whole turn. A nonempty actor scope
wins; otherwise the host provider is consulted once. An empty provider result is captured too, so
changing learners while a request is queued or awaiting a tool cannot move its storage partition.
Scope components keep their exact values; case and leading/trailing whitespace remain distinct.

For out-of-turn history operations, bind the same trusted, host-issued actor and reuse it:

```csharp
ActorContext boundActor = AgentMemoryActorScope.Bind(issuedActor, scopeProvider, roleId);
using (AgentMemoryActorScope.Enter(boundActor))
{
    ChatMessage[] history = memoryStore.GetChatHistory(roleId);
}
```

The provider-aware `Enter(issuedActor, scopeProvider, roleId)` overload captures a binding for one
operation. Keep the bound actor when several operations must address the admitted turn's exact
partition. These APIs preserve principal identity and grants; the host owns authentication and session policy.

### Memory — persistent memory

**What it is:** Long-term agent memory. Persists across sessions.

> **Security rule:** model reasoning is per-turn scratch space, not knowledge. Never pass
> `LlmCompletionResult.ReasoningContent` or `LlmStreamChunk.ReasoningText` to the `memory` tool,
> `IAgentMemoryStore`, generated student/player notes, `ApplyAiGameCommand`, or automatic assistant records.
> Persist only explicit tool arguments intentionally chosen as facts and visible `Content` / `Text`.
> If a host needs reasoning for debugging, keep it in a separate opt-in diagnostic channel with its own
> redaction and retention policy.

**Use for:**

- What the player bought
- Which quests were completed
- Important world facts

**Control:**

```csharp
// The model manages memory via tool calls
{"name": "memory", "arguments": {"action": "write", "content": "Player bought Iron Sword"}}
{"name": "memory", "arguments": {"action": "append", "content": "Player is friendly"}}
{"name": "memory", "arguments": {"action": "clear"}}
```

**Enable:**

```csharp
AgentConfig agent = new AgentBuilder("Merchant")
    .WithMemory()  // Default: Append
    // .WithMemory(MemoryToolAction.Write)  // Or: Write (overwrite); call WithMemory once per agent
    .Build();
```

---

### ChatHistory — conversation history

**What it is:** Full dialogue context for a role. The framework **automatically** appends user and assistant turns to
`IAgentMemoryStore` (same abstraction as MemoryTool). The stored history is sent with every request, the same way for
every backend; LLMUnity is reached through its local HTTP endpoint like any other API.

Assistant history is built only from visible `LlmCompletionResult.Content` / accumulated
`LlmStreamChunk.Text`. Reasoning fields must not be copied into history, even when visible content is empty.

**Use for:**

- Remember what the player asked five minutes ago
- Context for follow-up replies
- Continuity across multiple `RunTaskAsync` calls in one session

**Enable:**

```csharp
AgentConfig agent = new AgentBuilder("Storyteller")
    .WithChatHistory()  // In-memory for this process; not written to disk unless you opt in (see below)
    .Build();

// Persist custom chat roles across app restarts (Unity: FileAgentMemoryStore, next to the role's memory file under persistentDataPath).
// Built-in PlainChat / SmartChat already have persistent ChatHistory enabled by AgentMemoryPolicy defaults.
AgentConfig agentPersistent = new AgentBuilder("Teacher")
    .WithChatHistory(persistBetweenSessions: true)
    .Build();
```

**How it works:**

```
Request 1: "Tell me about the forest"
  → Saved in ChatHistory (IAgentMemoryStore)

Request 2: "What was the forest about?"
  → ChatHistory is injected into context
  → The agent remembers the prior exchange
```

**Authoritative docs (Unity integration):** see package **[MemorySystem.md](../../CoreAiUnity/Docs/MemorySystem.md)**
(architecture) and **[README_CHAT.md](../../CoreAiUnity/Runtime/Source/Features/Chat/README_CHAT.md)** (UI restore,
`Load Persisted Chat On Startup`). For custom backends (PlayerPrefs, cloud), see
**[MEMORY_STORE_CUSTOM_BACKENDS.md](../../CoreAiUnity/Docs/MEMORY_STORE_CUSTOM_BACKENDS.md)**.

File-backed memory, conversation and summary names use `key-v2-<full SHA-256>` stems for every logical
storage key. Case-only role differences and former sanitized-name aliases remain separate on Windows.
Legacy migration validates a stored identity, or an exact unambiguous legacy filename, and retains the
original bytes in a `.legacy` backup. Ambiguous aliases and corrupt embedded history/version JSON are
refused before replacement. Back up and repair their identity explicitly rather than choosing an owner
automatically. A read-triggered migration is a real storage write: file memory settles it through the
existing flush/confirmation port after releasing its locks, and a summary read persists the migration
generation through the configured durability hook. When only the async summary hook is configured, a
synchronous summary read refuses the migration before changing storage instead of blocking. File aliases,
symlinks and concurrent processes require host-owned coordination.

`FileAgentMemoryStore` retains at most `maxResidentHistories` partitions per instance (default 128).
It evicts fully persisted partitions and reloads them when needed. Transient or failed-write data is
preserved; if it occupies the capacity, accessing another partition fails until one is persisted or
cleared. `ResidentHistoryCount`, `MaxResidentHistories` and `SharedPathStateCount` expose this policy.
Disposal releases resident caches after admitted operations settle. Shared state has a finite admission
limit and counts active owners, queued waiters and unresolved effects, so historic scope churn cannot
retain an unlimited set of gates.

Built-in memory and file summary stores implement `ITransactionalConversationSummaryStore`.
Context preparation captures a generation, releases storage locks, and later compares that generation
before saving. A reset or newer summary invalidates an old snapshot; committing it throws and the
caller must rebuild context. No storage lock spans the auxiliary model call. Third-party stores may
implement this optional capability with `ConversationSummaryTransaction`; the legacy summary
interfaces remain supported but do not provide cross-request compare-and-save/reset guarantees.
`ConversationContextSnapshot` implements `IDisposable`: dispose an abandoned deferred snapshot to
release its captured generation immediately. Preparation errors release untransferred generations
before escaping. Cancellation or a failed commit retains the prepared generation for an honest retry
until the snapshot is explicitly discarded. Disposal rejects later commits and preserves `Summary`,
`RecentMessages` and the other projection properties. If a commit was already admitted, disposal
requests cleanup after it settles; await that commit for its actual effect/confirmation result.
The built-in orchestrator owns this disposal around context preparation and commit.
The summarizing request of a compaction repeats the conversation's own prefix and ends with the compaction
instruction; the summary is cut once to its budget when written (see `Assets/CoreAiUnity/Docs/MemorySystem.md`).

---

### Both together

```csharp
AgentConfig merchant = new AgentBuilder("Merchant")
    .WithMemory()         // Long-term: what the player bought
    .WithChatHistory()    // Conversation context (enable persist if you need it after restart)
    .Build();
```

|                         | Memory (MemoryTool)                                                                                     | ChatHistory                                                                                                                                                                                                       |
|-------------------------|---------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Backed by**           | `IAgentMemoryStore` — default Unity: `FileAgentMemoryStore`, field `memory` of the role's `<stem>.json` | Same store — the role's `<stem>.history.jsonl`, one JSON line per message                                                                                                                                         |
| **Across app restarts** | Yes, when using the default file store (or any persistent `IAgentMemoryStore`)                          | Yes for built-in **`PlainChat`** / **`SmartChat`** and the **Agent**'s chat session by default; for custom roles use **`WithChatHistory(..., persistBetweenSessions: true)`** (and UI loads history if you use `CoreAiChatPanel`; see README_CHAT) |
| **Control**             | Model via `memory` tool call                                                                            | Automatic append of user/assistant messages                                                                                                                                                                       |
| **Use for**             | Facts, purchases, quests                                                                                | Conversation context                                                                                                                                                                                              |

---

## Quick Actions and Events (no classes)

**Recommendation:** start with **`WithAction`** whenever the tool maps to a concrete C# callback — **MEAI** infers the
JSON schema from the delegate. Use **`WithEventTool`** when you want loose coupling via **`CoreAiEvents`**. Reserve a
custom **`ILlmTool`** class ([next section](#building-a-custom-tool-via-classes)) for advanced control (custom schemas,
portability, or non-delegate wiring).

### 1. WithAction (recommended for direct C# tools)

Passes any C# `Delegate` (`Action` or `Func`) into the agent pipeline. **Microsoft.Extensions.AI** builds the tool
schema from the delegate parameters — no handwritten JSON Schema for normal cases.

```csharp
AgentConfig agent = new AgentBuilder("Helper")
    // Parameterless method
    .WithAction("heal_player", "Heals the player fully", new Action(() => player.Heal()))

    // Method with parameters (the agent infers amount(int) and item(string))
    .WithAction("give_item", "Gives an item", new Action<int, string>((amount, item) => {
        inventory.Add(item, amount);
    }))
    .Build();
```

Unity compiles C# 9: when a parameter is `System.Delegate`, wrap the lambda in an explicit delegate type
(`new Func<...>(...)`, `new Action(...)`). A method group works the same way:
`new Func<int, string>(GrantGold)`.

### 2. WithEventTool (decoupled events)

Lets the agent raise a global `CoreAiEvents` event that any `MonoBehaviour` can subscribe to.

**Agent setup (one line):**

```csharp
AgentConfig agent = new AgentBuilder("Storyteller")
    .WithEventTool("trigger_scare", "Use this to scare the player suddenly") // No payload
    .WithEventTool("give_gold", "Give gold to player", hasStringPayload: true) // With payload
    .Build();
```

**Any script in the game:**

```csharp
void Start()
{
    // Agent raised an event with no parameters:
    CoreAiEvents.Subscribe("trigger_scare", () => {
        audioSource.PlayOneShot(jumpscare);
    });

    // Agent raised an event with a parameter:
    CoreAiEvents.Subscribe("give_gold", (payload) => {
        int amount = int.Parse(payload);
        player.AddGold(amount);
    });
}
```

> 💡 **How does the model know when to call Action/Event?**
> No special system prompt for triggers is generated — everything goes through standard **tool calling**.
> For the model to call your tool reliably, do two things:
> 1. **Give a clear `description` for the tool.** The model reads it and understands intent (e.g. *"Use this ONLY IF
>    player is dying"*).
> 2. **Spell out rules in the agent's `WithSystemPrompt`.** If you add at least one Action or Event, it is **strongly
>    recommended** to add instructions on when to use that tool. For example:
>
>    `.WithSystemPrompt("You are a guard. If the player admits to a crime, you MUST call the 'alarm' tool immediately.")`

> ❓ **What's the difference between WithAction and WithEventTool?**
> - **`WithAction`** — wires a specific C# delegate. The agent invokes your method directly (e.g.
>   `new Action(() => player.Heal())`). Good for direct actions with a clear outcome.
> - **`WithEventTool`** — only publishes on the `CoreAiEvents` bus via `CoreAiEvents.Publish()`. The agent does not know
>   who handles it. Useful for decoupling: the agent fires `trigger_scare` while handlers live on audio, VFX spawners,
>   etc.

---

## Building a custom tool (via classes)

### Step-by-step

**Step 1: Create a tool class**

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Microsoft.Extensions.AI;

// LlmToolBase supplies the ILlmTool defaults (ParametersSchema "{}", AllowDuplicates false, ...);
// IAIFunctionLlmTool is the binding contract the pipeline looks for.
public sealed class MyTool : LlmToolBase, IAIFunctionLlmTool
{
    // 1. Unique name (used by the model to invoke)
    public override string Name => "my_tool_name";

    // 2. Description (the model reads this to know when to call)
    public override string Description => "Description of what the tool does";

    // 3. The function the model calls. Its schema comes from the delegate's parameters.
    public AIFunction CreateAIFunction()
    {
        return AIFunctionFactory.Create(
            new Func<CancellationToken, Task<string>>(ExecuteAsync),
            Name,           // Function name
            Description);   // Description
    }

    private Task<string> ExecuteAsync(CancellationToken ct)
    {
        // Your code here
        return Task.FromResult("{\"result\":\"success\"}");
    }
}
```

A class that implements only `ILlmTool` is **not** exposed to the model: `MeaiLlmClient` binds tools through
`IAIFunctionLlmTool` (one function) or `IAIFunctionsLlmTool` (several functions) and skips any other tool with
the warning *"does not implement a MEAI function binding interface"*. `ILlmTool` alone also declares
`AllowDuplicates` without a default, which is why deriving from `LlmToolBase` is the simplest start.

**Step 2: Add the tool to the agent**

```csharp
AgentConfig agent = new AgentBuilder("MyAgent")
    .WithSystemPrompt("You are an agent with custom tools.")
    .WithTool(new MyTool())  // ← add tool
    .WithMemory()
    .Build();
```

> 💡 **Tool design for token savings:**
> - Use **clear names** (`spawn_quiz`, `get_inventory`) — the model should grasp intent immediately.
> - Keep **short descriptions** (one line) — `Description` is sent on every request.
> - Use **short parameter keys** (`q`, `opts`, `correct` instead of `question_text`, `answer_options`,
>   `correct_answer_indexes`) — can save 30–50% tokens per call.
> - Prefer **indices over strings** (`"correct": [1]` instead of `"correct": ["full answer text"]`).
> - Set **defaults in code** so the model does not fill rarely used fields.
>
> More detail: [TOOL_CALL_SPEC.md](../../CoreAiUnity/Docs/TOOL_CALL_SPEC.md)

### Generation temperature, output tokens, and duplicate tool calls

#### Duplicate tool calls

By default CoreAI **disallows** calling the same tool with identical arguments repeatedly in a row
(`AllowDuplicateToolCalls = false`). This protects small local models (2B, 4B) from infinite loops. For stronger models
(API or 30B+ local), duplicates can be useful — for example a watchdog agent that polls a status tool until it returns
"ready", or an animation agent that legitimately re-fires the same `play_animation` call.

There are **three** layers, evaluated from broadest to narrowest:

| Layer    | Where                                            | Default                      | Effect                                                                                                                                                                                                                                                                                        |
|----------|--------------------------------------------------|------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Global   | `CoreAISettings.AllowDuplicateToolCalls`         | `false` (reject)             | Baseline for every agent that does not override                                                                                                                                                                                                                                               |
| Per-role | `AgentBuilder.WithAllowDuplicateToolCalls(bool)` | unset → falls back to global | Wins over the global setting                                                                                                                                                                                                                                                                  |
| Per-tool | `ILlmTool.AllowDuplicates`                       | `false`                      | If `true`, that *specific* tool is exempt from the echo check — regardless of the role/global setting, and regardless of whether its name is one of the built-in mutating ones. Built-ins that set it: `game_state`, `manage_skills`, `read_skill`, `wait`, and `get_mod_logs` (Mods package) |

Examples:

```csharp
// Strong model that polls a status tool — let it re-call.
AgentConfig watchdog = new AgentBuilder("Watchdog")
    .WithAllowDuplicateToolCalls(true)
    .Build();

// Small model that occasionally loops — keep the guard on for this agent
// even if the global default is true.
AgentConfig planner = new AgentBuilder("Agent")
    .WithAllowDuplicateToolCalls(false)
    .Build();
```

Suppression is per **call**, not per turn, and only against calls that **succeeded in an earlier turn of the same
request**. Identical calls emitted together in ONE turn all execute, and a call that failed stays repeatable with the
same arguments. A read repeated after a successful call that changed state runs again, because its earlier result may be
stale (`manage_mods get_source` -> `edit` -> the same `get_source`); calls that change state stay suppressed for the
whole request. See [TOOL_AUTHORING_GUIDE.md](../../CoreAiUnity/Docs/TOOL_AUTHORING_GUIDE.md) (`ILlmToolCallEffects`).

A suppressed call is a **no-op, not an error**. The tool is not executed and the model receives:

```json
{
  "ok": true,
  "duplicate": true,
  "message": "Duplicate tool call 'memory' with identical arguments: this exact call already succeeded earlier in this request and was NOT executed again. Use its earlier result; do not repeat the call."
}
```

The trace surfaces it as a SUCCESS with `source=duplicate` in the completion's compact tool summary. There is no
`[ToolCall]` line for it: that line is emitted per *executed* call, and this one was never executed.

```
LLM ◀ … | tools=[memory(ok,0ms,duplicate)]
```

Suppressed slots take no part in the consecutive-error counter, so a turn made only of echoes moves the agent neither
forward nor toward the max-errors abort. That matters for an ordinary user request: "show me that again" with identical
arguments used to be counted as a failed iteration, and three of them in a row ended the turn with an abort message. A
model that echoes endlessly is bounded by the roundtrip cap instead.

If you see this line repeatedly, that's the signal to either (a) flip `WithAllowDuplicateToolCalls(true)` for that
agent, (b) mark the specific tool with `AllowDuplicates = true`, or (c) tighten the system prompt to stop the model
retrying.

> 💡 *Note: `AllowDuplicates = true` wins everywhere, including for the built-in mutating names (`memory`, `manage_mods`,
> `manage_skills`, `world_command`, `component_command`, `execute_lua`, `call_skill_tool`) — the flag is the author's
> decision and nothing overrides it silently. It is not set on `world_command` or `execute_lua`: re-running the same
> spawn
> or the same chunk would duplicate the effect, so both keep the default `false` on purpose.*

#### Forced tool choice (`ForcedToolMode`)

Per call you can override how the model picks tools via `AiTaskRequest.ForcedToolMode` (`LlmToolChoiceMode` enum):
`Auto` (default — model decides), `RequireAny` (must emit some tool call), `RequireSpecific` (must call the tool named
in `AiTaskRequest.RequiredToolName`), or `None` (answer without tools). These map onto Microsoft.Extensions.AI
`ChatToolMode`.

> 💡 **Local servers:** CoreAI sends `RequireSpecific` as `tool_choice: "required"` over a tool list narrowed to
> the named tool (the full list returns after the first tool call), so local **llama.cpp** / **LM Studio**
> servers accept it — they would reject the OpenAI specific-function form with HTTP 400. If the named tool has
> no bound function for the request, the call fails with `LlmErrorCode.InvalidRequest` before the provider is
> contacted.

#### Generation temperature

Temperature controls **creativity**. Resolution is per-call `AiTaskRequest.Temperature` → per-agent
`WithTemperature(...)` → endpoint `LlmEndpointDescriptor.Temperature` → global temperature when
`ICoreAISettings.OverrideTemperature` is enabled. A non-null call, agent, or endpoint value is sent even
when the global override is off. A null endpoint value inherits. Direct client callers use
`LlmCompletionRequest.TemperatureOverride`; the legacy `Temperature` / `SendTemperature` pair remains supported.
With no resolved typed value, the provider uses its default or an explicit `ExtraBodyJson.temperature`.

| Value  | Behavior            | When to use                                                 |
|--------|---------------------|-------------------------------------------------------------|
| `0.0`  | Fully deterministic | Strict JSON, code, math                                     |
| `0.1`  | Minimal variance    | Tool calling, crafting (the global setting's default value) |
| `0.3`  | Light variance      | NPC dialogue, analytics                                     |
| `0.7`  | Creative            | Storyteller, content generation                             |
| `1.0+` | Maximum randomness  | Rarely, creative tasks only                                 |

```csharp
// Low temperature (strict JSON)
AgentConfig mechanic = new AgentBuilder("Crafting")
    .WithSystemPrompt("Calculate crafting stats. Output JSON only.")
    .WithTemperature(0.0f)  // Always deterministic
    .Build();

// Typical NPC dialogue temperature
AgentConfig npc = new AgentBuilder("Guard")
    .WithSystemPrompt("You are a city guard. Greet players.")
    .WithTemperature(0.3f)  // Light variance
    .WithChatHistory()
    .Build();

// No per-agent value — sends CoreAISettings.Temperature only when the override is enabled,
// otherwise the provider's default applies
AgentConfig creator = new AgentBuilder("Creator")
    .WithSystemPrompt("You are the Creator agent...")
    .Build();
```

> 💡 **Tip:** for tool calling use `0.0–0.2`. Higher temperature makes the model more likely to “improvise” instead of
> following the format.

#### Per-agent output token budget

Use `WithMaxOutputTokens(int? tokens)` when a role needs a stable response length without setting
`AiTaskRequest.MaxOutputTokens` on every call.

```csharp
AgentConfig shortNpc = new AgentBuilder("Guard")
    .WithSystemPrompt("You are a city guard. Reply in one or two short sentences.")
    .WithMaxOutputTokens(128)
    .Build();

AgentConfig planner = new AgentBuilder("QuestPlanner")
    .WithSystemPrompt("Plan quest beats with concise bullet points.")
    .WithMaxOutputTokens(1024)
    .Build();
```

Priority through the orchestrator is: `AiTaskRequest.MaxOutputTokens` (per-call) → `AgentBuilder.WithMaxOutputTokens`
(per-agent) → selected profile's `MaxOutputTokens` / endpoint override → `ICoreAISettings.MaxTokens` (global; on
`CoreAISettingsAsset` it is non-zero only when the max-tokens override is enabled) → provider default. Direct
`LlmCompletionRequest.MaxOutputTokens` wins when you call an `ILlmClient` yourself. Null inherits; an explicit zero
stops inheritance and omits the cap. An endpoint's positive `MaxTokens` enables its cap; `OverrideMaxTokens = true` with
zero explicitly removes inherited caps. The OpenAI reasoning dialect writes a positive cap as `max_completion_tokens`;
other dialects use `max_tokens`.

#### Reasoning and sampling

```csharp
AgentConfig planner = new AgentBuilder("QuestPlanner")
    .WithSystemPrompt("Plan quest beats with concise bullet points.")
    .WithReasoning(LlmReasoningEffort.High, budgetTokens: 8192)
    .WithSampling(new LlmSamplingOptions
    {
        TopP = 0.9f,
        Seed = 42,
        Stop = new[] { "END" },
        FrequencyPenalty = 0.1f,
        PresencePenalty = 0.2f
    })
    .Build();

AiTaskRequest task = new AiTaskRequest
{
    RoleId = planner.RoleId,
    Hint = "Plan a short rescue quest.",
    Reasoning = new LlmReasoningOptions(LlmReasoningEffort.None),
    Sampling = new LlmSamplingOptions { TopP = 0.7f }
};
```

`WithReasoning` sets the role default; `AiTaskRequest.Reasoning` overrides it for one call.
Effort `Default` inherits, while `None` explicitly requests no thinking. Sampling fields merge
individually: null call fields inherit the agent's values. Direct client requests expose the same
`Reasoning` and `Sampling` properties. Endpoint `ReasoningEffort` and `ReasoningDialect` supply the
provider defaults and wire format; [LLM_ROUTING.md](LLM_ROUTING.md#request-sampling-and-reasoning)
lists the dialect mappings. Typed values override the corresponding `ExtraBodyJson` fields only when
they write a value for that request. MEAI callers can also select `ChatOptions.ResponseFormat` for
`response_format` (`text`, `json_object`, or `json_schema`).

#### Per-agent tool-call roundtrip cap

One **roundtrip** = one LLM call + one tool-execution batch. The cap stops runaway tool-calling loops. Use
`WithMaxToolCallRoundtrips(int? roundtrips)` to tune it per role: `null` inherits the global default (20), `0` means
**unlimited** (no cap), and a positive value caps the loop.

```csharp
AgentConfig quietNpc = new AgentBuilder("Guard")
    .WithSystemPrompt("You are a city guard. Answer briefly.")
    .WithMaxToolCallRoundtrips(5)    // at most 5 tool roundtrips per turn
    .Build();

AgentConfig builder = new AgentBuilder("WorldBuilder")
    .WithSystemPrompt("Build whole scenes from primitives.")
    .WithMaxToolCallRoundtrips(0)    // unlimited: a big visual build can emit 24+ spawns
    .Build();
```

Priority mirrors the token budget: `AiTaskRequest.MaxToolCallRoundtrips` (per-call) →
`AgentBuilder.WithMaxToolCallRoundtrips` (per-agent) → per-role policy (`AgentMemoryPolicy`) →
`ICoreAISettings.MaxToolCallRoundtrips` (global, default 20; on Unity, set the asset field or call
`CoreAISettingsAsset.SetMaxToolCallRoundtrips`). The built-in **Agent** role (and the example **Creator** role, once
registered) set the per-role step to `0` (unlimited) because they routinely need many tool rounds per turn. When the cap is hit, the agent
stops and logs a warning that names the role, the cap, its source, and how to raise or disable it.

For free-build or visual agents that may emit 24+ spawns in one turn, set `.WithMaxToolCallRoundtrips(0)`.

**Step 3: The model calls the tool when needed**

When the model decides your tool is needed, it returns:

```json
{"name": "my_tool_name", "arguments": {}}
```

CoreAI invokes the `AIFunction` it bound from `MyTool.CreateAIFunction()` when it built the request, and
returns the result to the model.

---

### Basic tool (no parameters)

```csharp
public sealed class WeatherLlmTool : LlmToolBase, IAIFunctionLlmTool
{
    private readonly IWeatherProvider _weather;

    public WeatherLlmTool(IWeatherProvider weather)
    {
        _weather = weather;
    }

    public override string Name => "get_weather";

    public override string Description => "Get current weather in the game world.";

    public AIFunction CreateAIFunction()
    {
        return AIFunctionFactory.Create(
            new Func<CancellationToken, Task<string>>(GetWeatherAsync),
            Name,
            Description);
    }

    private async Task<string> GetWeatherAsync(CancellationToken ct)
    {
        WeatherInfo weather = await _weather.GetCurrentAsync(ct);
        return $"{weather.Condition}, {weather.Temperature} C, raining: {weather.IsRaining}";
    }
}
```

### Player questions with `ask_user`

Hub and the in-world chats supply `ask_user` on player turns that allow tools. The model can send one
to four questions with a header up to 24 characters, question text, and two to four unique option labels.
Each option can include a description. A question can set `multiSelect` to allow multiple choices.
Typed chat text answers the first unanswered question in display order. The card rejects text over
2,000 characters and keeps the question open. It also checks the serialized reply against the active
request's remaining context budget before accepting it. The continuation budget accounts for
sibling tool results, including the prompt that accompanies a lifted image. The check uses the
provider's reported input usage when it exceeds the local estimate. Escape or Dismiss returns
`{"declined":true,"answers":[...]}` with any answers already given. The same turn continues when the
batch closes. A cancelled turn closes its question too. Request idle timers pause while a question
is open. An explicit host deadline and Stop remain effective.

For a custom chat, own an `IAskUserSession` per player surface and call
`AskUserTool.Attach(request: request, session: questions)` before sending each `AiTaskRequest`.
Subscribe to `Opened`, `Changed`, `Answered`, `Cancelled` and `Closed`, and read `Current` if the UI
attaches mid-turn. The session emits one terminal event before `Closed`. Render
`AskUserBatch.Questions` and read answers with `GetAnswer`. Pass the displayed batch and a zero-based
question index to `TrySelect`, or use `TrySubmitText` and `TryDecline`. Route typed answers before
starting a turn or processing commands. While a batch is open, keep rejected input in the composer
and show `AskUserBatch.SubmissionError` in the card. Marshal serialized events to the UI thread as
needed. `ChatAgentTurn.Post` and Lua `turn:Post` return false on rejection while a card is open.
Keep the rejected line in the composer and use the card's error. Unsubscribe when the UI shuts down.

Set `IAskUserSession.Enabled` to change tool availability from the next turn. Use
`CoreAiChatPanel.Questions` for the built-in panel, `IChatOverlayQuestionView.Questions` for a desktop or
game overlay, or `ChatAgentTurns.Questions` for the external in-world chat. Lua uses
`turn.QuestionChanged`, `turn.Question`, `turn:SelectQuestionOptions(id, index, labels)` with a one-based
index, `turn:AnswerQuestionText(text)` and `turn:DeclineQuestion(id)`.

### Tool with parameters

```csharp
public sealed class CraftItemTool : LlmToolBase, IAIFunctionLlmTool
{
    public override string Name => "craft_item";

    public override string Description => "Craft an item from ingredients.";

    public override string ParametersSchema =>
        "{" +
        "  \"type\": \"object\"," +
        "  \"properties\": {" +
        "    \"ingredient1\": {\"type\": \"string\", \"description\": \"First ingredient\"}," +
        "    \"ingredient2\": {\"type\": \"string\", \"description\": \"Second ingredient\"}" +
        "  }," +
        "  \"required\": [\"ingredient1\", \"ingredient2\"]" +
        "}";

    public AIFunction CreateAIFunction()
    {
        return AIFunctionFactory.Create(
            new Func<string, string, CancellationToken, Task<string>>(CraftAsync),
            Name,
            Description);
    }

    // Parameter names must match the schema property names above.
    private async Task<string> CraftAsync(string ingredient1, string ingredient2, CancellationToken ct)
    {
        CraftResult result = await CraftingSystem.CraftAsync(ingredient1, ingredient2, ct);
        return result.Success ? $"Crafted {result.ItemName} ({result.Quality})" : "Error: crafting failed";
    }
}
```

`ingredient1` and `ingredient2` are required, so a call that omits one of them (or sends `null`) is refused
before `CraftAsync` runs. An empty string is a present value and reaches `CraftAsync` — reject it there if it
is not a valid ingredient.

---

## Full examples

### Merchant with full setup

```csharp
public static class MyGameAgents
{
    public static AgentConfig CreateMerchant(IInventoryProvider inventory)
    {
        return new AgentBuilder("Merchant")
            .WithSystemPrompt(@"You are a shopkeeper NPC.
When player asks to buy or browse, FIRST call get_inventory tool.
Then respond in-character with items and prices.
Remember what the player bought using memory.")
            .WithTool(new InventoryLlmTool(inventory))
            .WithMemory(MemoryToolAction.Append)
            .WithChatHistory()
            .WithMode(AgentMode.ToolsAndChat)
            .Build();
    }

    public static AgentConfig CreateQuestGiver(IQuestProvider quests)
    {
        return new AgentBuilder("QuestGiver")
            .WithSystemPrompt(@"You give quests to players.
When player asks for quests, call get_quests tool.
Track completed quests in memory.")
            .WithTool(new QuestsLlmTool(quests))
            .WithMemory(MemoryToolAction.Append)
            .WithChatHistory()
            .WithMode(AgentMode.ToolsAndChat)
            .Build();
    }

    public static AgentConfig CreateStoryteller()
    {
        return new AgentBuilder("Storyteller")
            .WithSystemPrompt("You are a campfire storyteller. Share tales about the world.")
            .WithChatHistory()
            .WithMode(AgentMode.ChatOnly)
            .Build();
    }

    public static AgentConfig CreateBackgroundAnalyzer(ITelemetryProvider telemetry)
    {
        return new AgentBuilder("BackgroundAnalyzer")
            .WithSystemPrompt("Analyze telemetry and detect anomalies.")
            .WithTool(new TelemetryLlmTool(telemetry))
            .WithMode(AgentMode.ToolsOnly)
            .Build();
    }
}
```

### Registering in the game

```csharp
void SetupAgents()
{
    AgentMemoryPolicy policy = new AgentMemoryPolicy();

    // Custom agents
    MyGameAgents.CreateMerchant(GameServices.Inventory).ApplyToPolicy(policy);
    MyGameAgents.CreateQuestGiver(GameServices.Quests).ApplyToPolicy(policy);
    MyGameAgents.CreateStoryteller().ApplyToPolicy(policy);
    MyGameAgents.CreateBackgroundAnalyzer(GameServices.Telemetry).ApplyToPolicy(policy);

    // Store policy in the DI container
    container.RegisterInstance(policy);
}
```

### Calling an agent

```csharp
async Task AskMerchant(string playerMessage)
{
    IAiOrchestrationService orch = container.Resolve<IAiOrchestrationService>();
    // Response comes directly from AskAsync:
    string response = await merchant.AskAsync(orch, playerMessage);
    Debug.Log(response);
}
```

---

## API reference

### AgentBuilder

| Method                                                                                 | Description                                                                                                     | Example                                                          |
|----------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------|------------------------------------------------------------------|
| `WithSystemPrompt(string)`                                                             | Replace the builder-level Layer 3 prompt fragment                                                               | `.WithSystemPrompt("You are...")`                                |
| `AppendSystemPrompt(string)`                                                           | Append to the builder-level Layer 3 prompt fragment                                                             | `.AppendSystemPrompt("Use short examples.")`                     |
| `WithSystemPrompt(string, SystemPromptWriteMode)`                                      | Replace or append explicitly                                                                                    | `.WithSystemPrompt("Extra rules", SystemPromptWriteMode.Append)` |
| `WithPerRequestSystemPrompt()`                                                         | Declare that every call supplies `AiTaskRequest.SystemPrompt`; suppresses only `MissingSystemPrompt` validation | `.WithPerRequestSystemPrompt()`                                  |
| `WithTool(ILlmTool)`                                                                   | Add a tool                                                                                                      | `.WithTool(new InventoryLlmTool(...))`                           |
| `WithTools(IEnumerable<ILlmTool>)`                                                     | Add multiple tools                                                                                              | `.WithTools(tools)`                                              |
| `WithAction(string, string, Delegate)`                                                 | ADD tool from C# delegate                                                                                       | `.WithAction("heal", "desc", new Action(() => Heal()))`          |
| `WithEventTool(string, string, bool)`                                                  | ADD tool that publishes an event                                                                                | `.WithEventTool("alarm", "desc")`                                |
| `WithSkill(SkillSet)` / `WithSkills(params SkillSet[])`                                | Register skills (on-demand via `read_skill` / `call_skill_tool`)                                                | `.WithSkill(crafting)`                                           |
| `WithSkillAuthoring(store, versionStore, requireKnownTools)`                           | Add `manage_skills` so the agent authors its own skills                                                         | `.WithSkillAuthoring(skillStore)`                                |
| `WithAsyncMarshaler(ILlmAsyncMarshaler)`                                               | Host callback marshaler for async skill hydration                                                               | `.WithAsyncMarshaler(hostMarshaler)`                             |
| `WithMemory(MemoryToolAction)`                                                         | Enable memory                                                                                                   | `.WithMemory()` or `.WithMemory(MemoryToolAction.Write)`         |
| `WithWaitTool(maxSeconds, asyncMarshaler)`                                             | Add the `wait` tool                                                                                             | `.WithWaitTool(10)`                                              |
| `WithChatHistory(contextWindowTokens, persistBetweenSessions, maxChatHistoryMessages)` | Enable chat history (on by default)                                                                             | `.WithChatHistory()`                                             |
| `WithoutChatHistory()`                                                                 | Disable chat history                                                                                            | `.WithoutChatHistory()`                                          |
| `WithLlmProfile(string)`                                                               | Select the routing profile for this agent                                                                       | `.WithLlmProfile("profile-id")`                                  |
| `WithTemperature(float)`                                                               | Per-agent temperature (always sent)                                                                             | `.WithTemperature(0.0f)`                                         |
| `WithReasoning(LlmReasoningEffort, int? budgetTokens)`                                 | Per-agent reasoning effort and optional budget                                                                  | `.WithReasoning(LlmReasoningEffort.High, 8192)`                  |
| `WithSampling(LlmSamplingOptions)`                                                     | Per-agent nucleus sampling, seed, stop sequences, and penalties                                                 | `.WithSampling(new LlmSamplingOptions { TopP = 0.9f })`          |
| `WithMaxOutputTokens(int?)`                                                            | Override response token budget                                                                                  | `.WithMaxOutputTokens(256)`                                      |
| `WithMaxToolCallRoundtrips(int?)`                                                      | Override tool-call roundtrip budget (`0` = unlimited)                                                           | `.WithMaxToolCallRoundtrips(0)`                                  |
| `WithToolResultMemoryPolicy(ToolResultMemoryPolicy)`                                   | How tool results are kept in chat history                                                                       | `.WithToolResultMemoryPolicy(ToolResultMemoryPolicy.ErrorsOnly)` |
| `WithCompactionTriggerRatio(float?)`                                                   | Per-agent compaction threshold: share of the context window (also the tool loop's)                              | `.WithCompactionTriggerRatio(0.7f)`                              |
| `WithLlmContextCompaction(bool)`                                                       | Whether the agent compacts automatically at the threshold (`false`: the fallback window; `/compact` still works) | `.WithLlmContextCompaction(false)`                               |
| `WithStreaming(bool)`                                                                  | Per-agent streaming preference                                                                                  | `.WithStreaming(false)`                                          |
| `WithOverrideUniversalPrefix(bool)`                                                    | Skip the global universal prompt prefix                                                                         | `.WithOverrideUniversalPrefix()`                                 |
| `WithMode(AgentMode)`                                                                  | Set mode                                                                                                        | `.WithMode(AgentMode.ToolsAndChat)`                              |
| `WithAllowDuplicateToolCalls(bool)`                                                    | Allow repeated identical tool calls                                                                             | `.WithAllowDuplicateToolCalls(true)`                             |
| `Build()`                                                                              | Build `AgentConfig` and apply it to `CoreAIAgent.Policy` when one exists                                        | `.Build()`                                                       |
| `BuildAsync(CancellationToken)`                                                        | Same, hydrating persisted skills asynchronously                                                                 | `await builder.BuildAsync(ct)`                                   |
| `BuildDetached()`                                                                      | Build `AgentConfig` without touching any policy                                                                 | `.BuildDetached()`                                               |

### AgentConfig

| Property                | Type                    | Description                                                                                                                     |
|-------------------------|-------------------------|---------------------------------------------------------------------------------------------------------------------------------|
| `RoleId`                | string                  | Unique agent ID                                                                                                                 |
| `SystemPrompt`          | string                  | Builder-level prompt fragment (Layer 3); the universal prefix and the role's base prompt are added when the request is composed |
| `Tools`                 | IReadOnlyList<ILlmTool> | Tool list                                                                                                                       |
| `Mode`                  | AgentMode               | Operating mode                                                                                                                  |
| `Temperature`           | float?                  | Per-agent temperature; null = no per-agent value                                                                                |
| `Reasoning`             | LlmReasoningOptions?    | Per-agent reasoning defaults; null = inherit                                                                                    |
| `Sampling`              | LlmSamplingOptions      | Per-agent sampling defaults; null fields inherit                                                                                |
| `MaxOutputTokens`       | int?                    | Per-agent response token cap; null = fallback                                                                                   |
| `MaxToolCallRoundtrips` | int?                    | Per-agent tool-call roundtrip cap; null = fallback, 0 = unlimited                                                               |

| Method                              | Description                                               | Example                                           |
|-------------------------------------|-----------------------------------------------------------|---------------------------------------------------|
| `ApplyToPolicy(policy)`             | Register agent in policy                                  | `merchant.ApplyToPolicy(CoreAIAgent.Policy)`      |
| `AskWithCallback(message, onDone?)` | 🟢 Fire-and-forget convenience, optional `Action<string>` | `merchant.AskWithCallback("Hi", (s) => print(s))` |
| `AskAsync(message)`                 | 🟡 Async (returns `Task<string>`)                         | `await merchant.AskAsync("Hi")`                   |
| `AskAsync(orch, message)`           | 🔴 Async with explicit orchestrator                       | `await merchant.AskAsync(orch, "Hi")`             |

> 💡 The primary idiom is awaitable `AskAsync`; `AskWithCallback` exists for callback-style call sites (UnityEvents,
> legacy code). The old `Ask(message, onDone?)` still compiles but is `[Obsolete]`.
> The callback is marshaled to the caller's `SynchronizationContext` when one exists (for example, the Unity main
> thread); when called from a thread without a `SynchronizationContext`, the callback may run on a background thread and
> must not touch `UnityEngine` APIs.

### RoleId (typed role identifiers)

Roles are plain strings under the hood, but instead of magic literals use the `RoleId` struct or `BuiltInAgentRoleIds`
constants. `RoleId` converts implicitly to/from `string`, so it works everywhere a role string is expected:

```csharp
AgentConfig npc    = new AgentBuilder(RoleId.AiNpc) /* ... */ .Build();               // built-in role
AgentConfig custom = new AgentBuilder(new RoleId("Blacksmith")) /* ... */ .Build(); // custom role
await CoreAi.AskAsync("Hi", roleId: RoleId.SmartChat);
```

Built-in statics: `RoleId.Agent` (the universal agent), `RoleId.Analyzer`, `RoleId.AiNpc`, `RoleId.PlainChat` and
`RoleId.SmartChat` (declared on `RoleId` and backed by `BuiltInAgentRoleIds`). Every other role is a game's own: a
`new RoleId("Merchant")` or a string. The example Creator's id is `ExampleAgentRoleIds.Creator` (see
[Example roles](#example-roles-how-an-agent-is-defined)). `roleId.IsBuiltIn` tells whether the id matches a built-in
role.

A request must name a role something defines. A role counts as defined when the policy configures it in any way
(`AgentMemoryPolicy.IsRoleConfigured`: a definition, an `AgentBuilder` registration, tools, a mode), when a prompt
provider (manifest, Resources, built-in) has a prompt for it, or when the request carries its own `SystemPrompt`. Any
other id fails loudly: the orchestrator returns `Ok = false`, `LlmErrorCode.InvalidRequest`, and
"Unknown agent role 'X': nothing registers it. Register it before sending: new AgentBuilder("X").WithSystemPrompt(...).Build().ApplyToPolicy(policy),
policy.ApplyRoleDefinition(new RoleDefinition("X")) or an AgentRoleDefinitionAsset. Built-in roles: Agent, Analyzer,
AINpc, PlainChat, SmartChat." An id that differs from a known one only in case gets "Role ids are case-sensitive: did
you mean 'Agent'?". `new RoleDefinition("X")` with no fields registers a role that runs with the defaults. A request
without a role id is the Agent's.

### Tool mode of a role

One agent covers what used to be separate roles by narrowing its tools, from code or data, applied from its next
request (the request's own tools included):

| `AgentToolMode` | Tools | Replaces |
|---|---|---|
| `Full` (default) | every tool of the role | - |
| `ReadOnly` | only tools that change nothing: no tool that declares `IsMutating`, none of `AgentToolModes.MutatingToolNames` (memory, Lua, mods, skills authoring, world commands, world save and load), no control that starts sub-agent work; camera, logs and skill reading stay | the Analyzer role |
| `NoTools` | none; the request carries no tool definitions | the PlainChat role |

```csharp
policy.SetToolMode(BuiltInAgentRoleIds.Agent, AgentToolMode.ReadOnly);   // from the next turn
policy.SetReadOnlyModeTool("inspect_quests", true);                           // a host tool that changes nothing
policy.SetToolModePromptNote(AgentToolMode.ReadOnly, "Look, explain, do not change anything.");
new RoleDefinition("Observer") { ToolMode = AgentToolMode.ReadOnly };          // or as startup data
```

Each mode other than `Full` adds one line after the system prompt (`AgentToolModes.DefaultReadOnlyPromptNote`,
`DefaultNoToolsPromptNote`); an empty note sends none. The role definition asset has the same **Tool Mode** field.

### Example roles: how an agent is defined

CoreAI's own agent is the one universal agent (Agent). The example pack shows how an agent is defined with the public
API and holds one role, the Creator (a session designer over the native `world_command` tool; the Roguelite Arena
plans its waves with it). Nothing registers it by default. A game that uses it registers it once:

```csharp
ExampleAgentRoles.Apply(policy);                                      // every example role: the Creator
ExampleAgentRoles.ApplyIfMissing(policy, ExampleAgentRoleIds.Creator); // keeps a Creator the game defined itself
```

The example is a plain `RoleDefinition` (`ExampleAgentRoles.CreateCreator`: unlimited roundtrips, the
`world-builder` tool profile) plus a prompt in `ExampleAgentRolePrompts`, which the default prompt provider answers
by id, so an `AgentPromptsManifest` or `Resources/AgentPrompts/System` override keeps winning. Its response check
(`CreatorResponsePolicy`) stays registered by id.

Migration from the former built-in roles: `Assets/CoreAI/CHANGELOG.md`, Unreleased, **Breaking** lists every
removed id and its replacement. None has an alias and stored data under an old id is not read. To keep an agent
under an old name, copy the Agent under it:
`policy.ApplyRoleDefinition(BuiltInRoleDefinitions.CreateAs(BuiltInAgentRoleIds.Agent, "OldName"));`.

A request that names a role nothing defines fails with the "Unknown agent role" error above, so a project that missed
a step learns it on the first request.

### CoreAI (static facade)

| Property                   | Type                    | Description                     |
|----------------------------|-------------------------|---------------------------------|
| `CoreAIAgent.Orchestrator` | IAiOrchestrationService | Global orchestrator (auto-init) |
| `CoreAIAgent.Policy`       | AgentMemoryPolicy       | Global policy (auto-init)       |
| `CoreAi.Agent` (Unity)     | CoreAiAgent             | The player's agent ([CoreAi.Agent](#coreaiagent-the-players-agent-from-code)) |

### AgentMode

| Value          | Description            |
|----------------|------------------------|
| `ToolsOnly`    | Tools only (no text)   |
| `ToolsAndChat` | Tools + text (default) |
| `ChatOnly`     | Text only (no tools)   |

### MemoryToolAction

| Value        | Description                        |
|--------------|------------------------------------|
| `Write`      | Replace memory entirely            |
| `Append`     | Append to existing memory          |
| `Clear`      | Clear memory                       |
| `StrReplace` | Replace exact text in memory       |
| `Insert`     | Insert text by line/anchor/end     |
| `Delete`     | Delete exact text from memory      |
| `Rename`     | Rename a leading section/key label |

The runtime `memory` tool also accepts `action = "read"` to return the current durable memory document without mutating
it.

---

## Delegation and world context

A Plan-style `delegate_task` or Team-style `agent_start` gives the copy a fresh user message containing the
task and any context from the lead. In a world with change history, the first step also gets the eight
latest changes. Before building next to another agent's work, use `world_history` to read the details by ID.
An auto-continued step can also read fresh history through the tool. Pass the place and object names in
the brief, or point the copy to the relevant change ID.

A hand-off row links to the change and shows whether it was undone. Its edit box summarizes the edit
in studs. `target.path_segments` identifies the selected instance and `target.origin` distinguishes
mod and unknown writes. `target.creation_origin` identifies creation inside a runtime mod scope.
Other creation has unknown origin, even when the entry identifies the agent that started the tool.
`target.box_studs` covers that object's sampled parts within the entry. Check `path_origin` and
`box_origin` when attributing the sampled path and geometry. `target.edit_box_studs` is the entry's edit box when no Model extent was sampled. Verify that
the target is live before building. Details show more of a clipped path when it was retained.
[World history tool](LLM_TOOLS.md#shared-world-changes-world_history)

In Plan style, `delegate_task` returns `world_changes` from the exact copy run, including failed and
stopped runs. Each row keeps the entry's origin. A running receipt with `observed_writes: false` still awaits an observed edit. Read that ID
again for later work. `expired: true` means the receipt remembers the ID after its detail left the ring.
The receipt keeps up to 32 changes. `world_changes_omitted` gives the count outside that limit or
evicted from shared receipt storage. `world_changes_capture_limited` signals a recorder capacity limit.
On failure and when edits are missing, `world_changes_note` tells the lead how to follow up.
The host's tool result budget can cut the returned receipt. To find the omitted or cut tail, use
`world_history` filtered by the copy's `agent_key`, also in Team style. Read the edits before changing
the brief or finishing the work directly.

The plan task has a receipt reference even when a cancellation stops the tool response. Completed
plans and pending hand-offs share space for 128 receipts, 512 rows and 65,536 UTF-16 characters.
Older payloads are evicted first. The next lead turn in the same world can receive IDs from up to
four interrupted runs with up to eight IDs each.
The host can supply an `ISubAgentWorldHistory` to the orchestration registry. CoreAIMods binds history
to the world generation admitted for the turn. When a world is loaded anew, previously issued history readers
and plan receipts report that the earlier history is gone, even if the new world uses the same ID.
A turn admitted before a history route exists stays without history. A new turn can use the route
or standalone provider configured for it. A host wrapper that represents a specific admitted world forwards
the provider's `WorldHistoryNotice`. Stored receipts and status snapshots keep the lifetime check without
owning the provider.


## Architecture

```
┌──────────────────────────────────────────────────────────────┐
│                       AgentBuilder                            │
├──────────────────────────────────────────────────────────────┤
│  new AgentBuilder("Merchant")                                │
│    .WithSystemPrompt("You are a shopkeeper...")  ← prompt    │
│    .WithTool(new InventoryLlmTool(...))          ← tools     │
│    .WithMemory()                                 ← memory     │
│    .WithChatHistory()                            ← history    │
│    .WithMode(AgentMode.ToolsAndChat)             ← mode       │
│    .Build()                                        ↓         │
└──────────────────────────────────────────────────────────────┘
                              ↓
┌──────────────────────────────────────────────────────────────┐
│                       AgentConfig                             │
├──────────────────────────────────────────────────────────────┤
│  RoleId: "Merchant"                                          │
│  SystemPrompt: "You are a shopkeeper..."                     │
│  Tools: [InventoryLlmTool, MemoryLlmTool]                    │
│  Mode: ToolsAndChat                                          │
└──────────────────────────────────────────────────────────────┘
                              ↓
┌──────────────────────────────────────────────────────────────┐
│               AgentConfig.ApplyToPolicy(policy)               │
├──────────────────────────────────────────────────────────────┤
│  policy.ApplyPreparedRole(...) publishes, atomically:        │
│    tools [InventoryLlmTool, MemoryLlmTool]                   │
│    memory, chat history, prompt fragment                     │
└──────────────────────────────────────────────────────────────┘
                              ↓
┌──────────────────────────────────────────────────────────────┐
│                    AiOrchestrator                              │
├──────────────────────────────────────────────────────────────┤
│  RunTaskAsync("What do you have?", roleId: "Merchant")       │
│    ↓                                                          │
│  → FunctionInvokingChatClient → tools=[inventory, memory]    │
│    ↓                                                          │
│  → Model: {"name": "get_inventory", "arguments": {}}         │
│    ↓                                                          │
│  → InventoryTool executes → [Iron Sword(50), Potion(25)]     │
│    ↓                                                          │
│  → Model: "I have Iron Sword for 50 coins..."                │
│    ↓                                                          │
│  → ChatHistory saves: user + assistant messages              │
└──────────────────────────────────────────────────────────────┘
```

---

## Testing

```csharp
[Test]
public void AgentBuilder_CreatesAgent_WithAllSettings()
{
    AgentConfig config = new AgentBuilder("TestAgent")
        .WithSystemPrompt("Test prompt")
        .WithTool(new MemoryLlmTool())
        .WithChatHistory()
        .WithMode(AgentMode.ToolsAndChat)
        .Build();

    Assert.AreEqual("TestAgent", config.RoleId);
    Assert.AreEqual("Test prompt", config.SystemPrompt);
    Assert.AreEqual(1, config.Tools.Count);
    Assert.AreEqual(AgentMode.ToolsAndChat, config.Mode);
}
```

---

## Settings

### CoreAISettings

```csharp
// Before system init:
CoreAISettings.MaxLuaRepairRetries = 5;        // Max consecutive failed Lua repairs (default 3)
// WHY: Set Tool Call Retries to 5 on the CoreAISettingsAsset: Advanced Settings -> General -> Tool Call Retries.
CoreAISettings.EnableMeaiDebugLogging = true; // MEAI debug logging
CoreAISettings.LlmRequestTimeoutSeconds = 600; // Chat/orchestrator idle timeout (CoreAISettingsAsset default 0, disabled)

// Resilience settings:
CoreAISettings.DefaultToolTimeoutMs = 15000;  // Per-tool timeout in ms (default 30000)
CoreAISettings.MaxResponseChars = 50000;      // Max response chars (default 0 = disabled)
CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
settings.ToolResultWarnChars = 32_000;
settings.SetMaxToolCallRoundtrips(30); // WHY: Global tool-call cap; 0 = unlimited.
```

### 🛡️ Resilience & Safety

Production agents face three classes of risk: tool result overflow, tool hangs, and model runaway. CoreAI has built-in
protections for all three:

| Setting                      | Default                 | What it does                                                                                                                                                                                                                                                                                                                                                  |
|------------------------------|-------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `ToolResultWarnChars`        | **32,000** | Reports the size above this threshold. JSON objects carry `result_size_note`. |
| `MaxToolResultChars`         | **0**      | Optional hard cap in characters. A cut carries a notice. Skill reads are exempt. |
| `DefaultToolTimeoutMs`       | **30000** (30s)         | Per-tool execution timeout. If a tool body hangs (e.g. HTTP to dead server), the call is cancelled and the model receives an error. A single tool can opt out of this value with `ILlmTool.ToolTimeoutMsOverride` (`null` = use this setting, `<= 0` = no deadline) — that is the lever for a tool that waits for a human, so raising this global one is not. |
| `MaxResponseChars`           | **0** (disabled)        | Hard cap on total model response text. Set to e.g. `50000` for production NPC chat to prevent runaway generation.                                                                                                                                                                                                                                             |
| `MaxToolCallRoundtrips`      | **20**                  | Maximum tool-call roundtrips per request. One roundtrip is one LLM call plus one tool-execution batch. Prevents infinite tool-calling loops. `0` = unlimited. Overridable per agent (`WithMaxToolCallRoundtrips`) and per call (`AiTaskRequest.MaxToolCallRoundtrips`); the built-in Agent role and the example Creator role default to unlimited.  |
| `MaxParallelToolCalls`       | **4**                   | How many tool calls of one turn may run at once; `1` = strictly sequential. Mutating calls are always serialized against each other.                                                                                                                                                                                                                          |

Set `ToolResultWarnChars` and `MaxToolResultChars` on the live `CoreAISettingsAsset` or
`CoreAISettingsOptions` instance the client uses. These two static `CoreAISettings` properties are read-only.
See the settings reference for the runtime API and saved asset migration.
[CoreAI settings](../../CoreAiUnity/Docs/COREAI_SETTINGS.md)

**Examples:**

```csharp
// High-volume game: tools may return huge inventories
CoreAISettingsAsset.Instance.ToolResultWarnChars = 64_000;

// Aggressive timeout for realtime NPCs
CoreAISettings.DefaultToolTimeoutMs = 5000; // 5 seconds

// Cap model output for chat bubbles
CoreAISettings.MaxResponseChars = 2000;
```

**What happens on truncation/timeout:**

```
[ToolPolicy] Tool 'get_inventory' result truncated: 45230 -> 4000 chars
[ToolPolicy] Timeout: Error: Tool 'fetch_weather' timed out after 5000ms
[SmartToolCall] Role 'Guard' hit the tool-call roundtrip cap (20, from global ICoreAISettings.MaxToolCallRoundtrips) and was stopped … set it to 0 (unlimited) via AgentBuilder.WithMaxToolCallRoundtrips(0), …
[SmartToolCall] Response text truncated at 2000 chars: a 2350-char part -> 2000 kept, 350 dropped.
[SmartToolCall] Trimmed 4 old tool call message(s), keeping 12 total.
```

### Tool call retry

`MaxToolCallRetries` (default **3**) is the tool loop's consecutive-error budget. A failed call (unknown tool
name, refused or unparseable arguments, an exception, a timeout) comes back to the model as an error result it
can read and correct, and the model tries again in the next roundtrip. A roundtrip in which every call succeeds
resets the counter. After `MaxToolCallRetries` roundtrips in a row with a failed call, the loop stops and makes
one final request with tools disabled, asking the model for a plain-text status of what is done and what
remains.

The same number bounds two corrective nudges: when `ForcedToolMode` requires a tool and the model answers
without one, and when the model returns an empty response after a successful tool call.

This helps small models (e.g. Qwen3.5-2B) that sometimes call a tool wrongly.

### 🔄 Dual-Backend with Auto-Fallback

Configure a secondary HTTP backend in Inspector (**Fallback Backend (secondary)** section). When the primary backend
fails with a transient error, the request is retried on the secondary. Cancellation, permanent refusals (out of credit,
bad credentials, malformed request) and a failed request that already executed a tool call stay on the primary:

```
Primary: http://127.0.0.1:1234/v1 (local Qwen3.5-4B)
Secondary: https://api.openai.com/v1 (GPT-4o)

Request → Primary fails (timeout/503) → Retry on Secondary → Success
```

**Setup in Inspector:**

1. Open `CoreAISettings` asset
2. Toggle **Enable Fallback Backend** ✓
3. Fill **Secondary API Base URL**, **Secondary API Key**, **Secondary Model Name**

> ⚠️ **Secondary API Key** is subject to the same build guard as the primary one: if the
> `CoreAISettings` asset lives under a `Resources/` folder, a non-empty `secondaryApiKey` **aborts the
> player build**. Keep it empty on the committed asset and set it at runtime.

**Setup via code:**

```csharp
// Call before the LLM pipeline is installed. Read the key at runtime; do not commit it on the asset.
coreAiSettings.ConfigureFallbackBackend(true, "https://api.openai.com/v1", "gpt-4o-mini",
    Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "");

// LlmPipelineInstaller then wraps: primary → FallbackLlmClientDecorator(primary, secondary)
```

**Use cases:**

- Local model for fast/free, cloud for complex queries when local fails
- Free tier + paid fallback
- A/B model testing

---

## Recommended models

| Model                     | Size   | Tool calling | When to use                           |
|---------------------------|--------|--------------|---------------------------------------|
| **Qwen3.5-4B**            | 4B     | ✅ Strong    | **Recommended** for local runs        |
| **Qwen3.5-35B (MoE) API** | 35B/3A | ✅ Excellent | **Ideal** via API — fast and accurate |
| **Gemma 4 26B**           | 26B    | ✅ Excellent | Great via LM Studio / HTTP API        |
| Qwen3.5-2B                | 2B     | ⚠️ Works     | Works but can err on multi-step       |
| Qwen3.5-0.8B              | 0.8B   | ⚠️ Basic     | Most tests pass; multi-step is harder |

> 🏆 **Qwen3.5-4B passes ALL PlayMode tests.** Recommended minimum for production.
> 💡 MoE models activate only part of the parameters (3B) — fast like 4B, accurate like 35B.

---

## Troubleshooting

### Agent does not call tools

- Ensure `Mode` is `AgentMode.ToolsAndChat` or `ToolsOnly`
- Confirm tools are passed via `.WithTool()`
- Check the system prompt — the model must know about the tools

### Memory does not persist

- Ensure `.WithMemory()` is called
- Verify the model calls the memory tool: `{"name": "memory", ...}`
- Enable logging: `GameLogFilter.SetFeatureEnabled(GameLogFeature.Llm, true)`

### Chat history does not work

- Ensure `.WithChatHistory()` is called on the role
- History is sent with each request for every backend; if it is empty, confirm the role has chat history enabled
  (`WithChatHistory()` is the default; `WithoutChatHistory()` turns it off)
- For **persistence after closing the game**, built-in **`PlainChat`** / **`SmartChat`** persist chat by default, and
  so does the **Agent**'s chat session (its chat-source turns, `RoleDefinition.PersistChatSession`;
  `policy.SetChatSessionPersisted(roleId, false)` turns it off). For custom roles, use `.WithChatHistory(persistBetweenSessions: true)` and a persistent `IAgentMemoryStore` (default:
  `FileAgentMemoryStore`). Chat is **not** written to disk when `persistBetweenSessions` is false — only in-memory for
  that process
- UI restore: see **[README_CHAT.md](../../CoreAiUnity/Runtime/Source/Features/Chat/README_CHAT.md)**
  (`Load Persisted Chat On Startup`, role policy)

---

## Related portable documentation

- [`README.md`](README.md) — index of all guides under `Assets/CoreAI/Docs`
- [`MEAI_TOOL_CALLING.md`](MEAI_TOOL_CALLING.md) — MEAI tool pipeline
- [`MEAI_TOKENS_FACT_VS_ESTIMATE.md`](MEAI_TOKENS_FACT_VS_ESTIMATE.md) — token `usage`, streaming, timeouts
- [`LLM_ROUTING.md`](LLM_ROUTING.md) — portable routing contracts
