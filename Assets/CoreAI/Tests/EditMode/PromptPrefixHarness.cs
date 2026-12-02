#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Config;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Builds real requests the way a game does, without a network: the real <see cref="AiOrchestrator"/> and role
    /// policy, the core message assembly (<see cref="LlmChatMessageAssembly"/>), the real tool loop
    /// (<see cref="SmartToolCallingChatClient"/>) over the real OpenAI client (<see cref="MeaiOpenAiChatClient"/>),
    /// and a transport that records every serialized request body and answers from a script.
    /// </summary>
    internal sealed class PromptPrefixHarness
    {
        public const string LeadRole = "CacheLead";
        public const string WorkerRole = "CacheWorker";

        /// <summary>
        /// The WORKER add-on's shape (<c>CoreAiDefaultSubAgents.WorkerInstructions</c>, which this assembly cannot
        /// reference): the copy's instructions, sent in the request tail.
        /// </summary>
        public const string AgentCopyAddOn =
            "## Your task\nUse your tools on the assigned task. Continue from the hand-off and existing work. " +
            "Keep the final report short. Give live evidence and relevant names or positions, or say what remains.";

        /// <summary>
        /// The old signature, for callers written when the history had a cache-stable mode; the history only grows
        /// now, so <paramref name="cacheStable"/> changes nothing.
        /// </summary>
        public PromptPrefixHarness(bool cacheStable, int maxChatHistoryMessages = 200, bool agentPrompt = false,
            bool anthropic = false)
            : this(maxChatHistoryMessages: maxChatHistoryMessages, agentPrompt: agentPrompt, anthropic: anthropic)
        {
        }

        /// <summary>
        /// Creates the harness. With <paramref name="agentPrompt"/> the lead and its copies run the built-in Agent role
        /// with the shipped prompt (<see cref="BuiltInDefaultAgentSystemPromptProvider"/>) and the Agent's own history
        /// and memory settings, over the same tools; otherwise two synthetic roles with long prompts. With
        /// <paramref name="anthropic"/> the client and the transport speak the native Anthropic Messages surface.
        /// </summary>
        public PromptPrefixHarness(int maxChatHistoryMessages = 200, bool agentPrompt = false, bool anthropic = false,
            int storeHistoryCapacity = 500)
        {
            Memory = new InMemoryAgentMemoryStore(maxChatHistoryMessages: storeHistoryCapacity);
            LeadRoleId = agentPrompt ? BuiltInAgentRoleIds.Agent : LeadRole;
            CopyRoleId = agentPrompt ? BuiltInAgentRoleIds.Agent : WorkerRole;
            Settings = new CoreAISettingsOptions
            {
                EnableStreaming = false,
                MaxLlmRequestRetries = 0,
                ContextWindowTokens = 200000,
                LlmRequestTimeoutSeconds = 30f,
                LogToolCallArguments = false,
                LogToolCallResults = false
            };
            Transport = new CapturingTransport { Anthropic = anthropic };
            // WHY native for the Agent: a production endpoint with tool calling gets the definitions in the request's
            // tool list only, not printed in the system prompt, which is the shape the Agent's checks are about.
            Client = new WireLlmClient(transport: Transport, settings: Settings) { NativeTools = agentPrompt, Anthropic = anthropic };
            if (agentPrompt)
            {
                Policy.SetToolsForRole(roleId: BuiltInAgentRoleIds.Agent, tools: Tools());
            }
            else
            {
                foreach (string role in new[] { LeadRole, WorkerRole })
                {
                    Policy.ConfigureChatHistory(roleId: role, enabled: role == LeadRole, tokens: 200000,
                        persist: false, maxChatHistoryMessages: maxChatHistoryMessages);
                    Policy.DisableMemoryTool(roleId: role);
                    Policy.SetToolsForRole(roleId: role, tools: Tools());
                }
            }

            // WHY the synthetic lead only: a copy of the Agent gets the Agent's runtime context too, and a ticking one
            // would measure the world state, not the prompt placement these checks are about.
            if (!agentPrompt)
                Policy.SetRuntimeContextProvider(roleId: LeadRoleId, provider: new TickingWorldState());
            IAgentSystemPromptProvider prompts = agentPrompt
                ? new BuiltInDefaultAgentSystemPromptProvider()
                : new SystemPrompts();
            Orchestrator = new AiOrchestrator(
                authority: new Authority(), llm: Client, commandSink: new Sink(), telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: prompts, userTemplates: new NoTemplates(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: Policy, settings: Settings),
                memoryStore: Memory, memoryPolicy: Policy, structuredPolicy: null, metrics: null, settings: Settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "prefix-test"),
                contextManager: new CheckpointConversationContextManager(summaryStore: SummaryStore,
                    tokenEstimator: new HeuristicTokenEstimator()),
                traceSink: TraceSink) { TraceContentAllowed = () => true };
        }

        /// <summary>
        /// Sets the context window the synthetic lead's and worker's requests must fit: their role budget and the
        /// setting, so the conversation and the tool loop compact at their share of it.
        /// </summary>
        public void SetWindow(int tokens)
        {
            Settings.ContextWindowTokens = tokens;
            foreach (string role in new[] { LeadRole, WorkerRole })
            {
                AgentMemoryPolicy.RoleMemoryConfig config = Policy.GetRoleConfig(roleId: role);
                Policy.ConfigureChatHistory(roleId: role, enabled: config.WithChatHistory, tokens: tokens,
                    persist: false, maxChatHistoryMessages: config.MaxChatHistoryMessages);
            }
        }

        /// <summary>Where the conversation's checkpoints (frozen summary and anchor) are kept.</summary>
        public InMemoryConversationSummaryStore SummaryStore { get; } = new();

        /// <summary>Every turn's trace (answer, reasoning, tokens).</summary>
        public InMemoryAgentTurnTraceSink TraceSink { get; } = new();

        public CoreAISettingsOptions Settings { get; }

        /// <summary>The role the lead's turns run.</summary>
        public string LeadRoleId { get; }

        /// <summary>The role a sub-agent copy runs.</summary>
        public string CopyRoleId { get; }

        public CapturingTransport Transport { get; }

        public WireLlmClient Client { get; }

        public AgentMemoryPolicy Policy { get; } = new();

        public InMemoryAgentMemoryStore Memory { get; }

        public AiOrchestrator Orchestrator { get; }

        /// <summary>A long, byte-stable system prompt (about 3,000 tokens), as a game's role prompt is.</summary>
        public static string SystemPromptOf(string roleId)
        {
            StringBuilder text = new();
            text.Append(value: "You are the ").Append(value: roleId).Append(value: " agent of a block-building game.\n\n");
            string[] areas = { "terrain", "lighting", "inventory", "crafting", "physics", "audio", "quests", "combat" };
            string[] verbs = { "inspect", "validate", "measure", "repair", "document", "compare", "schedule", "plan" };
            int rule = 1;
            foreach (string area in areas)
            foreach (string verb in verbs)
                text.Append(value: rule++).Append(value: ". When a request touches ").Append(value: area)
                    .Append(value: ", ").Append(value: verb)
                    .Append(value: " the current state through the matching tool before you change anything, keep ")
                    .Append(value: "the change minimal, and report what you did in one line.\n");
            return text.ToString();
        }

        /// <summary>The lead's and the worker's tools: one the script calls and decoys that give the set its size.</summary>
        public static ILlmTool[] Tools()
        {
            List<ILlmTool> tools = new()
            {
                new DelegateLlmTool(name: "get_stock", description: "Current stock of one item.",
                    action: new Func<string, string>(item => "{\"item\":\"" + item + "\",\"count\":12}"))
            };
            foreach (string area in new[] { "terrain", "lighting", "inventory", "crafting", "physics", "audio" })
                tools.Add(item: new DelegateLlmTool(name: "inspect_" + area,
                    description: "Read-only report of the " + area + " subsystem: its entries, owners, the last " +
                                 "change and any warning it raised. Use it before changing " + area + ".",
                    action: new Func<string, int, string>((filter, limit) => area + ": nothing for " + filter)));
            return tools.ToArray();
        }

        /// <summary>Runs one lead turn; a cancellation from the script surfaces as <c>false</c>.</summary>
        public async Task<bool> LeadTurnAsync(string hint, CancellationToken cancellationToken = default)
        {
            try
            {
                await Orchestrator.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = LeadRoleId, Hint = hint, SourceTag = "Chat"
                }, cancellationToken: cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>The prompt parts of every recorded request, in order.</summary>
        public List<List<PromptPrefixPart>> Requests()
        {
            return Transport.Bodies.Select(LlmChatMessageAssembly.PartsOfWireBody).ToList();
        }

        /// <summary>
        /// Bytes of a request that are meant to stay put: everything before the per-turn tail (the
        /// <c>System context update</c> messages in front of the turn's user message) and that user message, and
        /// before the assistant and tool messages of the current tool loop after it.
        /// </summary>
        public static int StablePrefixBytes(IReadOnlyList<PromptPrefixPart> parts)
        {
            return Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(parts: parts.Take(count: StablePartCount(parts: parts)).ToList()));
        }

        /// <summary>Parts of <see cref="StablePrefixBytes"/>.</summary>
        public static int StablePartCount(IReadOnlyList<PromptPrefixPart> parts)
        {
            int payload = parts.Count;
            for (int index = parts.Count - 1; index >= 0; index--)
            {
                string label = parts[index: index].Label;
                if (label.EndsWith(value: "(user)", comparisonType: StringComparison.Ordinal))
                {
                    payload = index;
                    break;
                }

                if (!label.EndsWith(value: "(assistant)", comparisonType: StringComparison.Ordinal) &&
                    !label.EndsWith(value: "(tool)", comparisonType: StringComparison.Ordinal))
                    break;
            }

            int start = payload;
            while (start > 0 && parts[index: start - 1].Text.Contains(value: "System context update:"))
                start--;
            return start;
        }

        private sealed class Authority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class Sink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class Telemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class SystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = SystemPromptOf(roleId: roleId);
                return true;
            }
        }

        private sealed class NoTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        /// <summary>World state that changes on every request, as a game's runtime context does.</summary>
        private sealed class TickingWorldState : IAgentRuntimeContextProvider
        {
            private int _tick;

            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return "tick=" + Interlocked.Increment(location: ref _tick) + "; players=1";
            }
        }
    }

    /// <summary>
    /// Records every serialized request body and answers from <see cref="Reply"/>: by default a turn's first request
    /// calls <c>get_stock</c> and the request after the tool result answers.
    /// </summary>
    internal sealed class CapturingTransport : IOpenAiHttpTransport
    {
        private int _calls;
        private int _turns;

        public bool Anthropic { get; set; }
        public List<string> Bodies { get; } = new();

        /// <summary>Called before the default answer with the request body; return a reply body to override it.</summary>
        public Func<JObject, string> Reply { get; set; }

        /// <summary>
        /// When set, answers in place of <see cref="Reply"/> and may hold the response (a test completes it later), so
        /// several requests can be in flight at once.
        /// </summary>
        public Func<JObject, CancellationToken, Task<string>> ReplyAsync { get; set; }

        /// <summary>When set, answers in place of every other reply with a whole HTTP result (status, headers).</summary>
        public Func<JObject, CancellationToken, Task<OpenAiHttpPostResult>> RespondAsync { get; set; }

        public string DebugLabel => "prefix capture";

        public bool SupportsSseStreaming => false;

        public async Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // WHY a lock: parallel sub-agent requests record their bodies from several flows at once.
            lock (Bodies)
            {
                Bodies.Add(item: request.JsonBody);
            }

            JObject body = JObject.Parse(json: request.JsonBody);
            if (RespondAsync != null) return await RespondAsync(arg1: body, arg2: cancellationToken);

            string reply = ReplyAsync != null
                ? await ReplyAsync(arg1: body, arg2: cancellationToken)
                : Reply?.Invoke(arg: body) ?? DefaultReply(body: body);
            return new OpenAiHttpPostResult { StatusCode = 200, BodyText = Anthropic ? ToAnthropic(reply: reply) : reply };
        }

        public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException(message: "The prefix fixture runs buffered turns.");
        }

        /// <summary>Header the conversation summarizing request's instruction starts with.</summary>
        public const string ConversationCompactionMarker = "COMPACTION REQUEST";

        /// <summary>Header the tool loop's summarizing request's instruction starts with.</summary>
        public const string LoopCompactionMarker = "TOOL LOOP COMPACTION";

        /// <summary>How many of the next conversation summarizing requests answer with nothing (a failed summary).</summary>
        public int FailNextCompactions { get; set; }

        /// <summary>Conversation summaries written so far.</summary>
        public int ConversationSummaries { get; private set; }

        /// <summary>Tool loop summaries written so far.</summary>
        public int LoopSummaries { get; private set; }

        /// <summary>True when <paramref name="body"/> is a summarizing request (its last message is the instruction).</summary>
        public static bool IsCompactionRequest(JObject body, string marker)
        {
            JArray messages = body[propertyName: "messages"] as JArray ?? new JArray();
            if (messages.Count == 0) return false;

            JToken last = messages[index: messages.Count - 1];
            return last[key: "role"]?.ToString() == "user" &&
                   TextOf(message: last).StartsWith(value: marker, comparisonType: StringComparison.Ordinal);
        }

        /// <summary>The text of a wire message: a string content, or the joined text blocks of an Anthropic one.</summary>
        public static string TextOf(JToken message)
        {
            JToken content = message?["content"];
            if (content is JArray blocks)
                return string.Concat(values: blocks.Where(block => block[key: "type"]?.ToString() == "text")
                    .Select(block => block[key: "text"]?.ToString() ?? ""));

            return content?.ToString() ?? "";
        }

        public string DefaultReply(JObject body)
        {
            if (IsCompactionRequest(body: body, marker: ConversationCompactionMarker))
            {
                if (FailNextCompactions > 0)
                {
                    FailNextCompactions--;
                    return Text(content: "");
                }

                ConversationSummaries++;
                return Text(content: "1. Task: the player checks the ore stock turn by turn.\n2. Decisions: none.\n" +
                                     "3. State: summary " + ConversationSummaries + " of the stock checks so far.\n" +
                                     "4. Open items: keep counting.");
            }

            if (IsCompactionRequest(body: body, marker: LoopCompactionMarker))
            {
                LoopSummaries++;
                return Text(content: "Loop summary " + LoopSummaries + ": get_stock was called for every ore so far; " +
                                     "each returned count 12. Left: the remaining ores.");
            }

            string lastRole = LastRole(body: body);
            // WHY a number per call: real turns differ, and repeated identical messages would make the rolling
            // summary's fold marker resolve to their oldest copy (a known re-fold case) instead of testing the window.
            int turn = Interlocked.Increment(location: ref _turns);
            return lastRole == "tool"
                ? Text(content: "There are " + (10 + turn) + " in stock.")
                : ToolCall(name: "get_stock", argumentsJson: "{\"item\":\"ore" + turn + "\"}");
        }

        internal static string LastRole(JObject body)
        {
            JToken last = body[propertyName: "messages"]?.Last;
            if (last?["content"] is JArray blocks && blocks.Any(block => block[key: "type"]?.ToString() == "tool_result"))
                return "tool";
            return last?["role"]?.ToString() ?? "";
        }

        private static string ToAnthropic(string reply)
        {
            JObject completion = JObject.Parse(json: reply);
            JToken message = completion[propertyName: "choices"].First["message"];
            JArray blocks = new();
            if (message[key: "content"]?.Type == JTokenType.String)
                blocks.Add(item: new JObject
                {
                    [propertyName: "type"] = "text", [propertyName: "text"] = message[key: "content"]
                });
            if (message[key: "tool_calls"] is JArray calls)
                foreach (JToken call in calls)
                    blocks.Add(item: new JObject
                    {
                        [propertyName: "type"] = "tool_use",
                        [propertyName: "id"] = call[key: "id"],
                        [propertyName: "name"] = call[key: "function"]?["name"],
                        [propertyName: "input"] = JObject.Parse(json: call[key: "function"]?["arguments"]?.ToString() ?? "{}")
                    });
            return new JObject
            {
                [propertyName: "type"] = "message", [propertyName: "role"] = "assistant",
                [propertyName: "id"] = "msg-prefix", [propertyName: "model"] = "claude-haiku-5-5",
                [propertyName: "content"] = blocks,
                [propertyName: "stop_reason"] = message[key: "tool_calls"] == null ? "end_turn" : "tool_use"
            }.ToString(formatting: Formatting.None);
        }

        public string ToolCall(string name, string argumentsJson)
        {
            int call = Interlocked.Increment(location: ref _calls);
            JObject message = new()
            {
                [propertyName: "role"] = "assistant",
                [propertyName: "content"] = null,
                [propertyName: "tool_calls"] = new JArray
                {
                    new JObject
                    {
                        [propertyName: "id"] = "call_" + call,
                        [propertyName: "type"] = "function",
                        [propertyName: "function"] = new JObject
                        {
                            [propertyName: "name"] = name, [propertyName: "arguments"] = argumentsJson
                        }
                    }
                }
            };
            return Completion(message: message, finish: "tool_calls");
        }

        public static string Text(string content)
        {
            return Completion(message: new JObject
                { [propertyName: "role"] = "assistant", [propertyName: "content"] = content }, finish: "stop");
        }

        private static string Completion(JObject message, string finish)
        {
            return new JObject
            {
                [propertyName: "id"] = "chatcmpl-prefix",
                [propertyName: "object"] = "chat.completion",
                [propertyName: "model"] = "prefix-model",
                [propertyName: "choices"] = new JArray
                {
                    new JObject
                    {
                        [propertyName: "index"] = 0, [propertyName: "message"] = message,
                        [propertyName: "finish_reason"] = finish
                    }
                },
                [propertyName: "usage"] = new JObject
                {
                    [propertyName: "prompt_tokens"] = 100, [propertyName: "completion_tokens"] = 10,
                    [propertyName: "total_tokens"] = 110
                }
            }.ToString(formatting: Formatting.None);
        }
    }

    /// <summary>
    /// The request shaping of the game's <c>MeaiLlmClient</c> in portable form: core message assembly, canonical
    /// tool order, the reasoning option, and the shared tool loop over the OpenAI client.
    /// </summary>
    internal sealed class WireLlmClient : ILlmClient
    {
        public const string Endpoint = "http://127.0.0.1:1234/v1";

        private readonly IOpenAiHttpTransport _transport;
        private readonly ICoreAISettings _settings;

        public WireLlmClient(IOpenAiHttpTransport transport, ICoreAISettings settings)
        {
            _transport = transport;
            _settings = settings;
        }

        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
        }

        /// <summary>Whether the client reports native tool calling (the system prompt then lists no definitions).</summary>
        public bool NativeTools { get; set; }
        public bool Anthropic { get; set; }

        /// <summary>The host delay source of the HTTP client (retry backoffs, the response wait); null uses real time.</summary>
        public ILlmAsyncMarshaler AsyncMarshaler { get; set; }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => NativeTools;

        public bool SupportsSubAgentTokenBudget => true;

        public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ILlmTool> tools = request.Tools ?? Array.Empty<ILlmTool>();
            List<MEAI.AIFunction> functions = new();
            foreach (ILlmTool tool in AiToolOrder.Of(tools: tools, requestToolNames: request.RequestToolNames))
                if (tool is IAIFunctionLlmTool functionTool)
                    functions.Add(item: functionTool.CreateAIFunction());

            MEAI.ChatOptions options = new() { AdditionalProperties = new MEAI.AdditionalPropertiesDictionary() };
            if (request.SubAgentTokenBudget != null)
            {
                options.MaxOutputTokens = request.MaxOutputTokens ?? _settings.MaxTokens;
                options.AdditionalProperties[key: CoreAI.Ai.SubAgents.SubAgentProviderBudget.MetadataKey] =
                    request.SubAgentTokenBudget;
            }
            bool toolsOff = request.ForcedToolMode == LlmToolChoiceMode.None;
            // WHY as the game's client does: a summarizing request keeps the conversation's tool list (the start of
            // its prompt) with tool_choice none, so it repeats the conversation's prefix.
            if (functions.Count > 0 && (!toolsOff || request.KeepToolDefinitions))
                options.Tools = functions.Cast<MEAI.AITool>().ToList();
            if (toolsOff)
            {
                options.ToolMode = MEAI.ChatToolMode.None;
                if (request.KeepToolDefinitions) SmartToolCallingChatClient.MarkKeepToolDefinitions(options: options);
            }

            if (request.Reasoning != null)
                options.AdditionalProperties[key: "coreai.reasoning"] = request.Reasoning;
            AgentRequestJournalScope.Attach(options: options, request: request);

            MeaiOpenAiChatClient backend = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = Endpoint, ApiKey = "", Model = Anthropic ? "claude-haiku-5-5" : "prefix-model",
                ApiSurface = Anthropic ? LlmApiSurface.AnthropicMessages : LlmApiSurface.ChatCompletions,
                OverrideTemperature = false, LogLlmInput = false, LogLlmOutput = false
            }, transport: _transport, log: NullLog.Instance, asyncMarshaler: AsyncMarshaler);
            using SmartToolCallingChatClient loop = new(innerClient: backend, logger: NullLog.Instance,
                settings: _settings, allowDuplicateToolCalls: true, tools: tools.ToList(),
                roleId: request.AgentRoleId ?? "", traceId: request.TraceId ?? "",
                maxRoundtripsOverride: request.MaxToolCallRoundtrips)
            {
                ToolCallGate = request.ToolCallGate,
                ToolCaller = request.AgentMember,
                ToolJobs = request.ToolJobs,
                ToolJobOwner = request.ToolJobOwner,
                Inbox = request.Inbox,
                ModVerification = request.ModVerification,
                ReviewModErrors = request.ReviewModErrors,
                LoopCompaction = ToolLoopCompactionOptions.From(request: request, settings: _settings)
            };
            try
            {
                MEAI.ChatResponse response = await loop.GetResponseAsync(
                    chatMessages: LlmChatMessageAssembly.Build(request: request), options: options,
                    cancellationToken: cancellationToken);
                MEAI.ChatMessage answer = response.Messages.LastOrDefault(message => message.Role == MEAI.ChatRole.Assistant);
                return new LlmCompletionResult
                {
                    Ok = true,
                    Content = answer?.Text ?? "",
                    ReasoningContent = SmartToolCallingChatClient.ReasoningOf(
                        contents: response.Messages.SelectMany(message => message.Contents)),
                    ExecutedToolCalls = loop.LastExecutedToolCalls
                };
            }
            catch (TimeoutException ex)
            {
                return new LlmCompletionResult
                {
                    Ok = false, ErrorCode = LlmErrorCode.Timeout, Error = ex.Message,
                    ExecutedToolCalls = loop.LastExecutedToolCalls
                };
            }
        }
    }
}
#endif
