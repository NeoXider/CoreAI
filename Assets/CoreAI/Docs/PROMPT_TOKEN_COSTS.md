# Prompt, skill and tool-contract token costs

What the shipped skills, tool contracts and built-in prompts cost in tokens, counted with CoreAI's own
counter instead of estimated by hand. Use it to see what a role pays on every request (its prompt and its
tool definitions) and what it pays only when it asks for more (a skill read with `read_skill`).

## How the numbers are produced

- **Counter.** `PromptTokenCostMeter` (`Assets/CoreAI/Runtime/Core/Features/AgentPrompts/PromptTokenCostMeter.cs`)
  over `BpeTokenCounter`. The package ships no tokenizer rank files, so the counter runs on its fallback
  estimator (`CalibratingTokenEstimator`, uncalibrated: 0.25 tokens per Latin character, 0.4 per Cyrillic or
  CJK character). The first line of the generated tables names the counter that produced them. With rank
  data supplied through `IBpeRanksProvider`, the same tests produce exact BPE counts.
- **Ground truth.** A provider's reported usage (`LlmUsageRecord`) is the real cost for one model. The explicit
  model run of the prompt fixture set (`PromptRegressionEditModeTests.RealModel_PicksTheExpectedFirstTool`) is
  where provider-reported counts are recorded next to this table.
- **Tool contracts** are measured as a provider receives them: the compact JSON array of function definitions
  (`{"type":"function","function":{"name","description","parameters"}}`) in the request's `tools` field, one
  entry per function the tool publishes (`camera` publishes five: `camera_capture`, its `screenshot` alias,
  `camera_look`, `camera_orbit` and `camera_list`). `memory` is measured as the function the
  client binds over a memory store.
- **Skill rows.** "Resources" is the text the game loads (`Assets/CoreAiUnity/Resources/AgentSkills/*.txt`), the
  "C# literal" is the built-in fallback the installer uses when no Resources text exists, "read_skill result"
  is the JSON tool result the model receives when it reads the skill, and "catalog entry" is the one line a
  skill adds to a system prompt that carries a skill catalog. For a skill written in sections (Rbx API),
  "read_skill result" is the bare read (the core and the section list), and one "read_skill result, section
  ..." row follows for every section the model can read on its own.
- Text is measured with LF line endings, so the numbers do not depend on the operating system.

## Regenerating

The tables below are generated; do not edit the numbers by hand.

- Portable tables (skills, core tools, prompts): run the explicit test
  `PromptTokenCostTableEditModeTests.PrintCurrentTables` (portable suite:
  `dotnet test tools/portable/Tests/CoreAI.Portable.Tests.csproj -c Release --filter Name=PrintCurrentTables`),
  then replace the block between the generated markers with its output. The test fails while the document is
  out of date.
- Host tool table (Lua, world package, world command, camera): run the explicit Unity EditMode test
  `ToolContractTokenCostEditModeTests.PrintCurrentRows` and replace that table's rows.
- `PromptTokenCostTableEditModeTests.Document_HasAMeasuredRowForEveryShippedSkillAndCoreTool` and
  `ToolContractTokenCostEditModeTests.Document_HasAMeasuredRowForEveryShippedHostTool` fail when a shipped skill
  or tool has no row here.

## Skills, core tool contracts and prompts

<!-- generated: PromptTokenCostTableEditModeTests.PrintCurrentTables -->
Counter: BpeTokenCounter fallback estimator

| Skill text                                     | Characters | UTF-8 bytes | Tokens |
|------------------------------------------------|------------|-------------|--------|
| Lua Modding instructions (Resources)           | 14454      | 14454       | 3614   |
| Lua Modding instructions (C# literal)          | 14454      | 14454       | 3614   |
| Lua Modding read_skill result                  | 7635       | 7635        | 1909   |
| Lua Modding read_skill result, section loops   | 2034       | 2034        | 509    |
| Lua Modding read_skill result, section events  | 1963       | 1963        | 491    |
| Lua Modding read_skill result, section full    | 992        | 992         | 248    |
| Lua Modding read_skill result, section example | 1820       | 1820        | 455    |
| Lua Modding read_skill result, section errors  | 1502       | 1502        | 376    |
| Lua Modding catalog entry                      | 253        | 253         | 64     |
| Rbx API instructions (Resources)               | 103181     | 103273      | 25796  |
| Rbx API instructions (C# literal)              | 103181     | 103273      | 25796  |
| Rbx API read_skill result                      | 6595       | 6595        | 1649   |
| Rbx API read_skill result, section scripting   | 7526       | 7536        | 1882   |
| Rbx API read_skill result, section datatypes   | 4948       | 4950        | 1237   |
| Rbx API read_skill result, section instances   | 6748       | 6750        | 1687   |
| Rbx API read_skill result, section attributes  | 3904       | 3918        | 976    |
| Rbx API read_skill result, section parts       | 9924       | 9940        | 2481   |
| Rbx API read_skill result, section tweens      | 2219       | 2225        | 555    |
| Rbx API read_skill result, section messaging   | 1364       | 1364        | 341    |
| Rbx API read_skill result, section data        | 4997       | 4997        | 1250   |
| Rbx API read_skill result, section terrain     | 5141       | 5143        | 1286   |
| Rbx API read_skill result, section building    | 7207       | 7207        | 1802   |
| Rbx API read_skill result, section characters  | 6779       | 6799        | 1695   |
| Rbx API read_skill result, section rig         | 1899       | 1899        | 475    |
| Rbx API read_skill result, section input       | 7068       | 7072        | 1767   |
| Rbx API read_skill result, section vehicles    | 3871       | 3871        | 968    |
| Rbx API read_skill result, section camera      | 3820       | 3832        | 955    |
| Rbx API read_skill result, section gui         | 5371       | 5371        | 1343   |
| Rbx API read_skill result, section uxml        | 6743       | 6747        | 1686   |
| Rbx API read_skill result, section chat        | 2011       | 2011        | 503    |
| Rbx API read_skill result, section lighting    | 3981       | 3981        | 996    |
| Rbx API read_skill result, section ai          | 6780       | 6780        | 1695   |
| Rbx API catalog entry                          | 154        | 154         | 39     |
| Full Lua instructions (Resources)              | 2000       | 2004        | 500    |
| Full Lua instructions (C# literal)             | 2000       | 2004        | 500    |
| Full Lua read_skill result                     | 2272       | 2276        | 568    |
| Full Lua catalog entry                         | 367        | 367         | 92     |

| Tool contract     | Characters | UTF-8 bytes | Tokens |
|-------------------|------------|-------------|--------|
| `memory`          | 1207       | 1207        | 302    |
| `read_skill`      | 683        | 683         | 171    |
| `call_skill_tool` | 632        | 632         | 158    |
| `wait`            | 721        | 721         | 181    |
| `jobs`            | 560        | 560         | 140    |
| `get_inventory`   | 220        | 220         | 55     |

| Prompt                             | Characters | UTF-8 bytes | Tokens |
|------------------------------------|------------|-------------|--------|
| Universal prefix (package default) | 609        | 609         | 153    |
| Agent role prompt                  | 1893       | 1893        | 474    |
| Analyzer role prompt               | 334        | 334         | 84     |
| AINpc role prompt                  | 293        | 293         | 74     |
| PlainChat role prompt              | 310        | 310         | 78     |
| SmartChat role prompt              | 594        | 594         | 149    |
| Creator example role prompt        | 927        | 927         | 232    |
| Skill catalog header               | 107        | 107         | 27     |

<!-- end generated -->

## Host tool contracts

<!-- generated: ToolContractTokenCostEditModeTests.PrintCurrentRows -->

| Tool contract    | Characters | UTF-8 bytes | Tokens |
|------------------|------------|-------------|--------|
| `camera`         | 4376       | 4376        | 1094   |
| `execute_lua`    | 926        | 926         | 232    |
| `manage_mods`    | 3057       | 3057        | 765    |
| `get_mod_logs`   | 1198       | 1198        | 300    |
| `gui_tree`       | 934        | 934         | 234    |
| `save_world`     | 326        | 326         | 82     |
| `load_world`     | 347        | 347         | 87     |
| `list_autosaves` | 220        | 220         | 55     |
| `load_autosave`  | 317        | 317         | 80     |
| `world_command`  | 5874       | 5876        | 1469   |

<!-- end generated -->

## What a built-in role pays per request

Sums of the rows above for the shipped wiring (tool profiles filled by the shipped installers). They cover the
universal prefix, the role prompt and the tool definitions; the request's tool-contract text block, tool
availability and world-state tail messages, chat history and the user message come on top.

| Role      | Tools offered                                                                                                                             | Tool definitions | Prefix + role prompt | Total |
|-----------|-------------------------------------------------------------------------------------------------------------------------------------------|------------------|----------------------|-------|
| Agent     | memory, camera, execute_lua, jobs, manage_mods, get_mod_logs, gui_tree, save_world, load_world, list_autosaves, load_autosave, read_skill | 3380             | 632                  | 4012  |
| Analyzer  | memory                                                                                                                                    | 302              | 237                  | 539   |
| AINpc     | memory                                                                                                                                    | 302              | 227                  | 529   |
| SmartChat | memory                                                                                                                                    | 302              | 302                  | 604   |
| PlainChat | none                                                                                                                                      | 0                | 231                  | 231   |

The example role (`ExampleAgentRoles`, not built in) costs, once a game registers it: Creator 2156 (memory,
`world_command`: 1771 + 385). A game's own role pays for what it is given; a shopkeeper built with
`new AgentBuilder("Shopkeeper").WithTool(new InventoryLlmTool(provider)).WithMemory()` adds `get_inventory` (55) to
`memory` (302) and its own prompt.

A role in `AgentToolMode.ReadOnly` keeps only its tools that change nothing (the Agent: camera, `get_mod_logs`,
`gui_tree`, `list_autosaves`, `read_skill`); a role in `AgentToolMode.NoTools` sends no tool definitions at all.

Background tool jobs (2026-11-18) added `jobs` (140, with its line that the agent may cancel jobs it no longer
needs) and `execute_lua`'s `background` argument and building line (+38): 3938 before, 4116 after; `manage_mods`'
enable, disable and grant and its folder guidance added 66 more (4182, `manage_mods` 680). The GUI inspection tool
`gui_tree` (2026-11-18) adds 234 to the Agent and to its `agent` sub-agent copies (4416); a mode of an existing tool
was cheaper but would have overloaded its arguments. The prompt diet of the same day (one shorter Agent prompt, the
same bytes for the chat agent and every copy: 3530 characters and 883 tokens before, 2348 and 587 after) takes 296
off: **4120 per Agent request** before the request's tail. `camera` alone is a third of the Agent's tool
definitions, and the chat panel attaches it to the active chat role, so a SmartChat host with the panel pays 1017 more
per request. `call_skill_tool` (158) is offered only while a skill of the role has tools or the role authors skills,
so the Agent, whose three skills carry instructions only, does not pay for it (P16, 2026-11-12; before: 4525 tool
tokens, 5561 in total).

The whole first request, measured on what the orchestrator sends (`UniversalAgentStartBudgetEditModeTests`: the
lua-builder profile as `CoreAiModsInstaller` fills it, the three Lua skills, skill authoring on, Team mode; no camera,
which the Block World adds):

| First request                                                                  | System prompt | Tail blocks | Tools | Total |
|--------------------------------------------------------------------------------|---------------|-------------|-------|-------|
| Agent, chat start (lead)                                                       | 908           | 313         | 3921  | 5149  |
| `agent` copy, first step, `SubAgentToolSet.SameAsLead` (the default)          | 908           | 251         | 3921  | 5095  |
| `agent` copy, first step, `SubAgentToolSet.Reduced`                            | 908           | 257         | 2709  | 3889  |

With `SameAsLead`, the copy sends the same tool definitions and system prompt as the lead. That
stable prefix costs 4,829 estimated tokens, with a regression budget of 4,850. The request tail and
worker task cost about 266 more. The tool gate refuses `memory` and world-save calls for that copy.
With `Reduced`, the copy gets the smaller tool list. The shared prefix falls below the provider's
1,024-token cache minimum. The ceilings for the entire first request are 8,000 and 6,000, with a 4,000-token
start target in `AgentContextBudgetOptions`. See [Universal Agent design](../../../dev-docs/UNIVERSAL_AGENT_DESIGN.md).

The serialized skill results have separate regression budgets. A grounded terrain build reads the
Rbx API core, terrain and building sections within 4,800 tokens. A model-backed NPC mod reads
the Lua Modding core, Rbx API core and AI section within 5,350 tokens.

## Orchestrator mode on top of a chat role

What orchestrator mode adds to every request of the chat agent, on the same meter (measured by
`SubAgentTeamToolCostEditModeTests` with its test roster, which pins the definitions at 600 and the instructions
at 220; not generated, update these rows when that test's output changes). Orchestrator mode is on by default in a
CoreAI scope, so a chat agent with a registered sub-agent pays this from its first request:

| Added per request                                                                  | Tokens    |
|------------------------------------------------------------------------------------|-----------|
| Team style: `agent_start` 209, `agent_send` 105, `agent_read` 113, `agent_stop` 73 | 500       |
| Team style: instruction block (the LEAD add-on)                                    | 189       |
| Team style in total (the Agent above: 4012 + 689)                                  | 689       |
| Plan style: `delegate_task` + `declare_tasks`, and the plan instructions           | 457 + 355 |
| Mode off, or no sub-agent registered                                               | 0         |

With the shipped roster (the one `agent` sub-agent) the chat start above measures `agent_start` at 201 and the
request tail with the lead add-on at 197.

With `SubAgentToolSet.SameAsLead` (the default) every sub-agent step carries the four controls, the lead's tool
list, so they cost it nothing new: they are part of the cached start; at the deepest level they refuse with the
depth. With `Reduced` a sub-agent gets them only when nesting is on (`OrchestratorModeOptions.MaxSubAgentDepth` above
1) and it is not at the deepest level; otherwise they cost it nothing.

## The start of a game, measured on the request

What the universal agent's first request carries (system prompt with the tool-contract block, the request's tail
blocks, the user message and every tool definition), counted on the real request the orchestrator sends by
`AgentContextReport` (`UniversalAgentStartBudgetEditModeTests`, portable; `BlockWorldAgentStartBudgetEditModeTests`,
Unity, adds the camera and the Block World's world state). `AgentContextBudgetOptions` holds the ceilings the tests
pin: 8000 for the chat agent and for a sub-agent copy that sends the lead's tool list (`SubAgentToolSet.SameAsLead`,
the default), 6000 for a `Reduced` copy, and a report-only target of 4000.

| Request (2026-11-18)                                                                                             | Before the diet | After the diet | With `jobs`, `gui_tree`, `manage_mods` 680 |
|------------------------------------------------------------------------------------------------------------------|-----------------|----------------|--------------------------------------------|
| The Agent, chat start: Lua tools, 3 Lua skills, skill authoring on, Team controls, no camera                     | 4299            | 4030           | 4475                                       |
| The same with the camera and the Block World world state and skill (estimate from the rows: + 1017 + 508 + ...)  | about 5860      | about 5570     | about 6010                                 |
| The default `agent` sub-agent copy (its task, no Team controls, no world-save tools, `manage_skills` 235)        | 2763            | 2737           | 3187 (3211 with the position line, `Reduced`; 4377 with `SameAsLead`, 4167 of them cached) |
| The same copy without skill authoring                                                                            | -               | 2502           | 2952                                       |
| Block World copy (adds `call_skill_tool` 158 and the world state 508)                                            | about 3950      | about 3660     | about 4100                                 |

The Block World rows are estimates; the Unity test `BlockWorldAgentStartBudgetEditModeTests` prints the exact numbers.
The chat start misses the 4000 target by 30 tokens; it stays far under the 8000 ceiling.

The largest parts of the chat start: the system prompt 1010 (4037 characters: prefix 153, Agent prompt 587, tool
contract and skill authoring lines; 1302 and 5208 characters before), `manage_mods` 614, `memory` 369,
`get_mod_logs` 300, `manage_skills` 235, `execute_lua` 232, `agent_start` 201, the request instructions (the lead
add-on) 197 (174 before), `read_skill` 171. The copy's system prompt is the same 1010 tokens, byte for byte
(`UniversalAgentStartBudgetEditModeTests.ChatAndCopy_SendTheSameSystemPrompt_AndDifferOnlyInTheirAddOns`); only
the request tail differs: the lead add-on for the chat agent, the WORKER add-on (67) for the copy.

Proposed next cuts, for their owners: the `manage_mods` (614) and `get_mod_logs` (300) descriptions (Hub and
background jobs owners), the camera (about 1017 in the Block World; Vision owner: drop the
`screenshot` alias or offer only `camera_capture` by default), the `memory` tool (369), and about 100 tokens where
the universal prefix and the tool-contract block repeat each other.

## Progressive disclosure, measured

The Agent loads its three skills through `read_skill`. The table measures one schema per request
and the result for each read. A bare read of Lua Modding or Rbx API gives the core and the section
list. Reading only the sections the task needs keeps the working context small. Full Lua uses a
single read. `BuiltInSkillReadsFitTheToolResultCapEditModeTests` checks the per-read budget.

These figures replace the "~91% saving" arithmetic in [AGENT_BUILDER.md](AGENT_BUILDER.md), which assumed 50
tools of 80 tokens each; the shipped skills carry instructions, not tools, and their cost is dominated by the
Rbx API text.
