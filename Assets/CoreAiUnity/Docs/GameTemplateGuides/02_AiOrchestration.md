# AI orchestration

**Current code map:** [DEVELOPER_GUIDE.md §3](../DEVELOPER_GUIDE.md) (flow `RunTaskAsync` → `ILlmClient` + tools
(`execute_lua`, `world_command`, …) → `ApplyAiGameCommand` → world commands / `CommandReceived`).

**Normative:** [DGF_SPEC.md §3.4 and §6](../DGF_SPEC.md) — **`QueuedAiOrchestrator`**, priorities
(**`AiTaskRequest.Priority`**), **`CancellationScope`**, LLM timeout, **`LlmRoutingManifest`**, metrics
(**`GameLogFeature.Metrics`**). Queue behaviour: [DEVELOPER_GUIDE.md §3.1](../DEVELOPER_GUIDE.md).

**Extension points in code:**

- Task dispatch: **`IAiOrchestrationService`**, **`AiTaskRequest`** (role, hint, Lua repair fields, optional
  **`TraceId`**, **`Priority`**, **`CancellationScope`**).
- Model calls: with the `COREAI_LLM` define the container resolves **`ILlmClient`** as `TimeoutLlmClientDecorator` →
  **`LoggingLlmClientDecorator`** (portable, `CoreAI.Core`; uses **`ILog`** instead of `IGameLogger`) →
  `RetryingStreamingLlmClientDecorator` → `RoutingLlmClient`; without it, `LoggingLlmClientDecorator` →
  `RoutingLlmClient` over stub/offline clients. Inside the router: `OpenAiChatLlmClient` (HTTP APIs and LLMUnity's local
  server) / stub; timeout and **`[Llm]`** logs —
  see [DEVELOPER_GUIDE §3–4](../DEVELOPER_GUIDE.md), [LLMUNITY_SETUP_AND_MODELS §1](../LLMUNITY_SETUP_AND_MODELS.md).
  Streaming is the default execution path: when **`ICoreAISettings.EnableStreaming`** is on, `RunTaskAsync` obtains each
  completion via **`CompleteStreamingAsync`** (through a `CompleteForTaskAsync` helper) so non-interactive tasks share
  the execute-as-you-stream tool path with chat; it falls back to non-streaming **`CompleteAsync`** only when streaming
  is disabled.
- Tool-call lifecycle: **`ToolExecutionPolicy`** (portable, `CoreAI.Core`) publishes via **`IToolCallEventPublisher`** →
  **`MessagePipeToolCallEventPublisher`** (Unity adapter) → `GlobalMessagePipe` and the `CoreAi.OnToolCall*` events.
  Per-call `[ToolCall]` diagnostic line is written via **`ILog`** (`Log.Instance`).
  See [DEVELOPER_GUIDE §3.3–3.4](../DEVELOPER_GUIDE.md).
- After the model responds: **`ApplyAiGameCommand`** (`AiEnvelope` + **`TraceId`**). Lua runs during the turn through
  the `execute_lua` tool; **`LuaExecutionSucceeded`** / **`LuaExecutionFailed`** are published only by the opt-in
  `LuaCsAiEnvelopeProcessor` if your host registers it.
- Roles and prompts: **`BuiltInAgentRoleIds`**, chain in **`AgentPromptsInstaller`** (manifest →
  `Resources/AgentPrompts/System` → built-in defaults).

Queueing, priorities and per-actor fairness already ship in `QueuedAiOrchestrator`. Per-role model
choice: [AI_AGENT_ROLES.md §6](../AI_AGENT_ROLES.md).
