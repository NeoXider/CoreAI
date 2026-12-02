using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.ChatOverlay;
using CoreAI.Tests.EditMode.ChatOverlay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;
#if COREAI_LLM
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
#endif

namespace CoreAI.Tests.EditMode
{
#if COREAI_LLM
    /// <summary>
    /// A line the player sends while a turn runs (<see cref="LlmTurnInbox"/>) in the three tool loops: the MEAI
    /// non-streaming loop, its threadless WebGL twin and the streaming loop of <see cref="MeaiLlmClient"/>. The line
    /// reaches the next model request right after the tool results; a line that arrives during the final answer makes
    /// exactly one more round.
    /// </summary>
    [TestFixture]
    public sealed class ChatMidTurnLinesToolLoopEditModeTests
    {
        private const string Line = "and paint it blue";

        private SynchronizationContext _previousContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task NonStreaming_ALineSentDuringAToolCall_ReachesTheNextRequestAfterTheToolResult(bool webGlLoop)
        {
            LlmTurnInbox inbox = new();
            ScriptedClient inner = new((iteration, _) => iteration == 1
                ? ToolCall(name: "paint", callId: "call_1")
                : Text(text: "Done, it is blue."));
            SmartToolCallingChatClient client = NewClient(inner: inner, inbox: inbox);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { PostingFunction(name: "paint", inbox: inbox) }
            };

            MEAI.ChatResponse response = await Run(client: client, options: options, webGlLoop: webGlLoop);

            Assert.AreEqual(expected: 2, actual: inner.Requests.Count,
                message: "the line rode the existing next step; no extra round");
            List<MEAI.ChatMessage> next = inner.Requests[index: 1];
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: next[index: next.Count - 1].Role);
            Assert.AreEqual(expected: Line, actual: next[index: next.Count - 1].Text,
                message: "the line is the newest message the model reads");
            Assert.AreEqual(expected: MEAI.ChatRole.Tool, actual: next[index: next.Count - 2].Role,
                message: "right after what the tool returned");
            Assert.IsFalse(condition: inner.Requests[index: 0].Any(message => message.Text == Line),
                message: "the request already running never changed");
            CollectionAssert.AreEqual(expected: new[] { Line }, actual: inbox.Delivered);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount);
            StringAssert.Contains(expected: "Done, it is blue.", actual: response.Text);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task NonStreaming_ALineSentDuringTheFinalAnswer_RunsExactlyOneMoreRound(bool webGlLoop)
        {
            LlmTurnInbox inbox = new();
            ScriptedClient inner = new((iteration, _) =>
            {
                if (iteration == 1)
                {
                    inbox.TryPost(text: Line);
                    return Text(text: "The house is built.");
                }

                return Text(text: "Painted it blue too.");
            });
            SmartToolCallingChatClient client = NewClient(inner: inner, inbox: inbox);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { PostingFunction(name: "paint", inbox: null) }
            };

            MEAI.ChatResponse response = await Run(client: client, options: options, webGlLoop: webGlLoop);

            Assert.AreEqual(expected: 2, actual: inner.Requests.Count,
                message: "exactly one more round answers the line");
            List<MEAI.ChatMessage> second = inner.Requests[index: 1];
            Assert.AreEqual(expected: Line, actual: second[index: second.Count - 1].Text);
            Assert.AreEqual(expected: MEAI.ChatRole.Assistant, actual: second[index: second.Count - 2].Role);
            Assert.AreEqual(expected: "The house is built.", actual: second[index: second.Count - 2].Text,
                message: "the first answer stays in the history before the line");
            string text = LastAssistantText(response: response);
            StringAssert.StartsWith(expected: "The house is built.", actual: text,
                message: "the turn's text keeps the first answer");
            StringAssert.EndsWith(expected: "Painted it blue too.", actual: text);
        }

        [Test]
        public async Task Streaming_ALineSentDuringAToolCall_ReachesTheNextRequestAfterTheToolResult()
        {
            LlmTurnInbox inbox = new();
            StreamingClient inner = new(
                new[] { TextUpdate(text: "Building."), CallUpdate(name: "paint", callId: "call_1") },
                new[] { TextUpdate(text: "Done, it is blue.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(),
                supportsNativeToolCalling: true);

            List<LlmStreamChunk> chunks =
                await Collect(client: client,
                    request: StreamingRequest(inbox: inbox, tool: new PostingTool(name: "paint", inbox: inbox)));

            Assert.AreEqual(expected: 2, actual: inner.Requests.Count);
            List<MEAI.ChatMessage> next = inner.Requests[index: 1];
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: next[index: next.Count - 1].Role);
            Assert.AreEqual(expected: Line, actual: next[index: next.Count - 1].Text);
            Assert.AreEqual(expected: MEAI.ChatRole.Tool, actual: next[index: next.Count - 2].Role,
                message: "right after what the tool returned");
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunks.Last().Error), message: chunks.Last().Error);
            string text = string.Concat(values: chunks.Select(chunk => chunk.Text));
            StringAssert.Contains(expected: "Building.", actual: text,
                message: "the stream that was running when the line came was not cut");
            StringAssert.Contains(expected: "Done, it is blue.", actual: text);
        }

        [Test]
        public async Task StreamingFinishTask_WaitsForTheWholeBatchAndRejectsASiblingCall()
        {
            FinishTaskTool finish = new();
            StreamingClient inner = new(
                new[] { CallUpdate(name: "finish_task", callId: "premature",
                    arguments: new Dictionary<string, object> { ["done"] = true, ["report"] = "Premature claim." }),
                    CallUpdate(name: "paint", callId: "paint") },
                new[] { CallUpdate(name: "finish_task", callId: "malformed",
                    arguments: new Dictionary<string, object> { ["done"] = 1, ["report"] = 42 }) },
                new[] { TextUpdate(text: "The paint has dried."), CallUpdate(name: "finish_task", callId: "confirmed",
                    arguments: new Dictionary<string, object> { ["done"] = true, ["report"] = "Painting verified." }),
                    TextUpdate(text: "NOT DONE: The paint check is pending.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Agent",
                UserPayload = "Paint and verify.",
                Tools = new ILlmTool[] { finish, new PostingTool(name: "paint", inbox: null) }
            };

            List<LlmStreamChunk> chunks = await Collect(client: client, request: request);

            Assert.AreEqual(expected: 3, actual: inner.Requests.Count);
            MEAI.FunctionResultContent[] firstBatch = inner.Requests[index: 1]
                .SelectMany(selector: message => message.Contents).OfType<MEAI.FunctionResultContent>()
                .ToArray();
            CollectionAssert.AreEqual(expected: new[] { "premature", "paint" },
                actual: firstBatch.Select(selector: result => result.CallId));
            StringAssert.Contains(expected: "Call finish_task on its own", actual: firstBatch[0].Result.ToString());
            StringAssert.Contains(expected: "'done' must be a JSON boolean", actual: inner.Requests[index: 2]
                .SelectMany(selector: message => message.Contents).OfType<MEAI.FunctionResultContent>()
                .Single(predicate: result => result.CallId == "malformed").Result.ToString());
            Assert.IsTrue(condition: chunks.Last().IsDone);
            Assert.AreEqual(expected: string.Empty, actual: chunks.Last().FinalAssistantContent);
            SubAgentOutcome outcome = finish.ReadOutcome(content: string.Concat(values: chunks.Select(chunk => chunk.Text)));
            Assert.IsTrue(condition: outcome.Done);
            Assert.AreEqual(expected: "Painting verified.", actual: outcome.Report);
        }

        [Test]
        public async Task StreamingLead_DelegatesTheIndependentLineAtTheNextToolBoundary()
        {
            LlmTurnInbox inbox = new();
            inbox.ConfigureLead(delegateTool: "agent_start", remindAfter: 3);
            StreamingClient inner = new(
                new[] { CallUpdate(name: "paint", callId: "first") },
                new[] { CallUpdate(name: "agent_start", callId: "delegate",
                    arguments: new Dictionary<string, object> { ["task"] = "Build an airplane [queued-player-1]" }) },
                new[] { TextUpdate(text: "The airplane task started.") })
            {
                OnRequest = iteration =>
                {
                    if (iteration == 1) inbox.TryPost(text: "and an airplane");
                }
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = StreamingRequest(inbox: inbox,
                tool: new PostingTool(name: "paint", inbox: null));
            request.Tools = new ILlmTool[]
            {
                new PostingTool(name: "paint", inbox: null),
                new FunctionTool(name: "agent_start", handler: (Func<string, string>)StartTask)
            };

            List<LlmStreamChunk> chunks = await Collect(client: client, request: request);

            Assert.AreEqual(expected: 3, actual: inner.Requests.Count);
            List<MEAI.ChatMessage> next = inner.Requests[index: 1];
            Assert.AreEqual(expected: MEAI.ChatRole.Tool, actual: next[index: next.Count - 2].Role);
            StringAssert.Contains(expected: "delegate it now with agent_start", actual: next.Last().Text);
            StringAssert.EndsWith(expected: "and an airplane", actual: next.Last().Text);
            Assert.IsTrue(condition: chunks.Last().ExecutedToolCalls.Any(call => call.Name == "agent_start" && call.Success));
        }

        private static string StartTask(string task)
        {
            StringAssert.Contains(expected: "[queued-player-1]", actual: task);
            return "{\"success\":true}";
        }

        [TestCase("write")]
        [TestCase("edit")]
        [TestCase("file")]
        public async Task StreamingLead_RechecksTheLogCursorAfterEachCandidateReply(string editKind)
        {
            int count = 0;
            int reads = 0;
            string ChangeMod(string action, string mod_id, string code = "", string folder = "")
            {
                Assert.AreEqual(expected: editKind == "file" ? "write" : editKind, actual: action);
                Assert.AreEqual(expected: "fireworks", actual: mod_id);
                return "{\"success\":true}";
            }

            string ReadLogs(string mod_id, string level, int max_entries, bool since_reload)
            {
                Assert.AreEqual(expected: "fireworks", actual: mod_id);
                Assert.AreEqual(expected: "RuntimeError", actual: level);
                Assert.IsTrue(condition: since_reload);
                reads++;
                return $"{{\"success\":true,\"count\":{count},\"next_sequence\":{7 + count}," +
                       "\"logs\":\"[8] RUNTIME_ERROR fireworks - CanTouch unavailable\"}";
            }

            MEAI.ChatResponseUpdate edit = editKind == "file"
                ? CallUpdate(name: "file", callId: "change",
                    arguments: new Dictionary<string, object>
                    {
                        ["action"] = "write", ["file_path"] = "mods/events/fireworks.lua", ["content"] = "return true"
                    })
                : CallUpdate(name: "manage_mods", callId: "change",
                    arguments: new Dictionary<string, object> { ["action"] = editKind, ["mod_id"] = "fireworks" });
            StreamingClient inner = new(
                new[] { edit },
                new[] { TextUpdate(text: "The effect works.") },
                new[] { TextUpdate(text: "The effect reported one runtime error.") },
                new[] { TextUpdate(text: "The effect failed in the live runtime.") })
            {
                OnRequest = iteration =>
                {
                    if (iteration is 2 or 3) count++;
                }
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Agent",
                UserPayload = "Create fireworks.",
                Tools = new ILlmTool[]
                {
                    new FunctionTool(name: "manage_mods", handler: (Func<string, string, string, string, string>)ChangeMod),
                    FileLlmTool.Create(),
                    new FunctionTool(name: "get_mod_logs", handler: (Func<string, string, int, bool, string>)ReadLogs)
                },
                ModVerification = new LeadModVerification(),
                ReviewModErrors = true
            };

            List<LlmStreamChunk> chunks = await Collect(client: client, request: request);

            Assert.AreEqual(expected: 4, actual: inner.Requests.Count);
            Assert.AreEqual(expected: 3, actual: reads);
            StringAssert.Contains(expected: "fireworks logged 1 runtime error(s) since load", actual: inner.Requests[index: 2].Last().Text);
            MEAI.ChatMessage note = inner.Requests[index: 3].Last();
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: note.Role);
            StringAssert.Contains(expected: "fireworks logged 2 runtime error(s) since load", actual: note.Text);
            StringAssert.Contains(expected: "CanTouch unavailable", actual: note.Text);
            string shown = string.Concat(values: chunks.Select(selector: chunk => chunk.Text));
            StringAssert.DoesNotContain(expected: "The effect works.", actual: shown);
            StringAssert.DoesNotContain(expected: "The effect reported one runtime error.", actual: shown);
            StringAssert.Contains(expected: "The effect failed in the live runtime.", actual: shown);
        }

        [Test]
        public async Task StreamingWorker_RefusesAnUnfundedToolRoundtripAndSettlesFirstUsage()
        {
            OrchestratorModeOptions options = new() { MaxTokensPerPlan = 10000 };
            OrchestrationBudgetLedger ledger = new(options: options);
            StreamingClient inner = new(new[]
            {
                CallUpdate(name: "paint", callId: "paint"),
                new MEAI.ChatResponseUpdate
                {
                    Contents = new List<MEAI.AIContent>
                    {
                        new MEAI.UsageContent(details: new MEAI.UsageDetails
                            { InputTokenCount = 14, OutputTokenCount = 2 })
                    }
                }
            })
            {
                OnRequest = _ => options.MaxTokensPerPlan = 16
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Agent",
                UserPayload = "Paint and verify.",
                Tools = new ILlmTool[] { new PostingTool(name: "paint", inbox: null) },
                MaxOutputTokens = 32,
                SubAgentTokenBudget = ledger.BeginStep()
            };

            List<LlmStreamChunk> chunks = await Collect(client: client, request: request);

            Assert.AreEqual(expected: 1, actual: inner.Requests.Count);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: chunks.Last().ErrorCode);
            Assert.AreEqual(expected: 16, actual: ledger.Snapshot().TokensUsed);
            Assert.IsFalse(condition: request.SubAgentTokenBudget.MissingUsage);
        }

        [Test]
        public async Task Streaming_ALineSentDuringTheFinalAnswer_RunsExactlyOneMoreRound()
        {
            LlmTurnInbox inbox = new();
            StreamingClient inner = new(
                new[] { TextUpdate(text: "The house "), TextUpdate(text: "is built.") },
                new[] { TextUpdate(text: "Painted it blue too.") })
            {
                OnRequest = iteration =>
                {
                    if (iteration == 1) inbox.TryPost(text: Line);
                }
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(),
                supportsNativeToolCalling: true);

            List<LlmStreamChunk> chunks =
                await Collect(client: client,
                    request: StreamingRequest(inbox: inbox, tool: new PostingTool(name: "paint", inbox: null)));

            Assert.AreEqual(expected: 2, actual: inner.Requests.Count,
                message: "exactly one more round answers the line");
            List<MEAI.ChatMessage> second = inner.Requests[index: 1];
            Assert.AreEqual(expected: Line, actual: second[index: second.Count - 1].Text);
            Assert.AreEqual(expected: "The house is built.", actual: second[index: second.Count - 2].Text);
            Assert.IsTrue(condition: chunks.Last().IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunks.Last().Error), message: chunks.Last().Error);
            Assert.IsTrue(
                condition: chunks.Any(chunk => chunk.StartsNewMessage && chunk.Text == "Painted it blue too."),
                message: "the second answer streams as a new message of the same turn");
        }

        private static SmartToolCallingChatClient NewClient(MEAI.IChatClient inner, LlmTurnInbox inbox)
        {
            return new SmartToolCallingChatClient(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<ILlmTool>(), roleId: "Agent", maxConsecutiveErrors: 3) { Inbox = inbox };
        }

        private static async Task<MEAI.ChatResponse> Run(SmartToolCallingChatClient client, MEAI.ChatOptions options,
            bool webGlLoop)
        {
            List<MEAI.ChatMessage> messages = new()
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "build a house") };
            if (!webGlLoop) return await client.GetResponseAsync(chatMessages: messages, options: options);

            MethodInfo loop = typeof(SmartToolCallingChatClient).GetMethod(name: "GetWebGlResponseAsync",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: loop, message: "the threadless WebGL loop is compiled in the editor too");
            return await (Task<MEAI.ChatResponse>)loop.Invoke(obj: client,
                parameters: new object[] { messages, options, CancellationToken.None });
        }

        private static string LastAssistantText(MEAI.ChatResponse response)
        {
            return response.Messages.Last(message => message.Role == MEAI.ChatRole.Assistant).Text;
        }

        private static async Task<List<LlmStreamChunk>> Collect(MeaiLlmClient client, LlmCompletionRequest request)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);

            return chunks;
        }

        private static LlmCompletionRequest StreamingRequest(LlmTurnInbox inbox, ILlmTool tool)
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = "Agent",
                UserPayload = "build a house",
                Tools = new List<ILlmTool> { tool },
                Inbox = inbox
            };
        }

        private static MEAI.ChatResponse ToolCall(string name, string callId)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: callId, name: name,
                        arguments: new Dictionary<string, object>())
                }));
        }

        private static MEAI.ChatResponse Text(string text)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text));
        }

        private static MEAI.ChatResponseUpdate TextUpdate(string text)
        {
            return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: text);
        }

        private static MEAI.ChatResponseUpdate CallUpdate(string name, string callId,
            Dictionary<string, object> arguments = null)
        {
            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: string.Empty);
            update.Contents.Add(item: new MEAI.FunctionCallContent(callId: callId, name: name,
                arguments: arguments ?? new Dictionary<string, object>()));
            return update;
        }

        /// <summary>A tool that, while it runs, has the player send <see cref="Line"/> (when given an inbox).</summary>
        private static MEAI.AIFunction PostingFunction(string name, LlmTurnInbox inbox)
        {
            return MEAI.AIFunctionFactory.Create(method: (Func<string>)(() =>
            {
                inbox?.TryPost(text: Line);
                return "{\"Success\":true}";
            }), options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = "test tool" });
        }

        private sealed class PostingTool : ILlmTool, IAIFunctionLlmTool
        {
            private readonly LlmTurnInbox _inbox;

            public PostingTool(string name, LlmTurnInbox inbox)
            {
                Name = name;
                _inbox = inbox;
            }

            public string Name { get; }
            public string Description => "test tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                return PostingFunction(name: Name, inbox: _inbox);
            }
        }

        private sealed class FunctionTool : IAIFunctionLlmTool
        {
            private readonly Delegate _handler;

            public FunctionTool(string name, Delegate handler)
            {
                Name = name;
                _handler = handler;
            }

            public string Name { get; }
            public string Description => "test tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MEAI.AIFunctionFactory.Create(method: _handler,
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
            }
        }

        /// <summary>Answers each non-streaming request from a script and records what every request carried.</summary>
        private sealed class ScriptedClient : MEAI.IChatClient
        {
            private readonly Func<int, List<MEAI.ChatMessage>, MEAI.ChatResponse> _script;

            public ScriptedClient(Func<int, List<MEAI.ChatMessage>, MEAI.ChatResponse> script)
            {
                _script = script;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                List<MEAI.ChatMessage> snapshot = chatMessages.ToList();
                Requests.Add(item: snapshot);
                if (Requests.Count > 3)
                    throw new InvalidOperationException(
                        message: "The loop asked the model more often than the test expects.");

                return Task.FromResult(result: _script(arg1: Requests.Count, arg2: snapshot));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Streams one scripted update list per request; running out of scripts fails the turn.</summary>
        private sealed class StreamingClient : MEAI.IChatClient
        {
            private readonly Queue<MEAI.ChatResponseUpdate[]> _scripts;

            public StreamingClient(params MEAI.ChatResponseUpdate[][] scripts)
            {
                _scripts = new Queue<MEAI.ChatResponseUpdate[]>(collection: scripts);
            }

            public Action<int> OnRequest { get; set; }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: chatMessages.ToList());
                if (_scripts.Count == 0)
                    throw new InvalidOperationException(
                        message: "The loop asked the model more often than the test expects.");

                MEAI.ChatResponseUpdate[] script = _scripts.Dequeue();
                for (int i = 0; i < script.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return script[i];
                    if (i == 0)
                        // WHY after the first update: the player writes while this answer is streaming.
                        OnRequest?.Invoke(obj: Requests.Count);

                    await Task.Yield();
                }
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }
#endif

    /// <summary>
    /// The orchestrator's side of <see cref="LlmTurnInbox"/>: delivered lines enter the role's history right after the
    /// turn's own message, in order; a stopped turn keeps the lines it never delivered in the history and starts no
    /// new turn.
    /// </summary>
    [TestFixture]
    public sealed class ChatMidTurnLinesHistoryEditModeTests
    {
        [Test]
        public async Task DeliveredLines_AreRecordedAfterTheTurnsMessage_InTheOrderTheModelSawThem()
        {
            LlmTurnInbox inbox = new();
            inbox.TryPost(text: "first line");
            inbox.TryPost(text: "second line");
            InboxLlmClient llm = new(request =>
            {
                request.Inbox.TakeForDelivery();
                request.Inbox.TryPost(text: "too late for this turn");
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "Both done." });
            });
            RecordingStore memory = new();

            await Orchestrator(llm: llm, memory: memory).RunTaskAsync(task: ChatTask(inbox: inbox));

            CollectionAssert.AreEqual(
                expected: new[]
                {
                    "user:build a house", "user:first line", "user:second line", "assistant:Both done."
                },
                actual: History(memory: memory));
            Assert.IsTrue(condition: inbox.IsClosed, message: "the turn is over for its inbox");
            CollectionAssert.AreEqual(expected: new[] { "too late for this turn" }, actual: inbox.TakeUndelivered(),
                message:
                "after an answer a line the model never saw is left for the chat to send as a turn of its own");
        }

        [Test]
        public async Task ALineLeftAtCancel_IsInTheHistoryAfterTheTurnEnds_AndNoNewTurnStarts()
        {
            LlmTurnInbox inbox = new();
            using CancellationTokenSource stop = new();
            InboxLlmClient llm = new(request =>
            {
                inbox.TryPost(text: "and a tower");
                stop.Cancel();
                throw new OperationCanceledException(token: stop.Token);
            });
            RecordingStore memory = new();

            try
            {
                await Orchestrator(llm: llm, memory: memory)
                    .RunTaskAsync(task: ChatTask(inbox: inbox), cancellationToken: stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 1, actual: llm.Calls,
                message: "the stop does not start another turn for the waiting line");
            CollectionAssert.AreEqual(expected: new[] { "user:build a house", "user:and a tower" },
                actual: History(memory: memory),
                message: "the player's line is kept for the next turn the player starts");
            Assert.IsTrue(condition: inbox.IsClosed);
            Assert.IsFalse(condition: inbox.TryPost(text: "after the stop"),
                message: "a later line is a turn of its own");
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount);
        }

        private static AiTaskRequest ChatTask(LlmTurnInbox inbox)
        {
            return new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.SmartChat,
                Hint = "build a house",
                SourceTag = "Chat",
                Inbox = inbox
            };
        }

        private static string[] History(RecordingStore memory)
        {
            return memory.Appended
                .Where(message => message.Role == "user" || message.Role == "assistant")
                .Select(message => message.Role + ":" + message.Content).ToArray();
        }

        private static AiOrchestrator Orchestrator(ILlmClient llm, IAgentMemoryStore memory)
        {
            AgentMemoryPolicy policy = new();
            AiOrchestratorHistoryEditModeTests.TestSettings settings = new() { EnableStreaming = false };
            return new AiOrchestrator(
                authority: new AiOrchestratorHistoryEditModeTests.TestAuthority(), llm: llm,
                commandSink: new AiOrchestratorHistoryEditModeTests.TestSink(),
                telemetry: new AiOrchestratorHistoryEditModeTests.TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new AiOrchestratorHistoryEditModeTests.NullSys(),
                    userTemplates: new AiOrchestratorHistoryEditModeTests.NullUsr(), luaScriptVersions: null,
                    dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "mid-turn-lines-test"));
        }

        private sealed class RecordingStore : IAgentMemoryStore
        {
            public List<(string Role, string Content)> Appended { get; } = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: (role, content));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class InboxLlmClient : ILlmClient
        {
            private readonly Func<LlmCompletionRequest, Task<LlmCompletionResult>> _answer;

            public InboxLlmClient(Func<LlmCompletionRequest, Task<LlmCompletionResult>> answer)
            {
                _answer = answer;
            }

            public int Calls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                return _answer(arg: request);
            }
        }
    }

    /// <summary>
    /// Both chats accept a line while a turn runs: the overlay (T) shows it at once and posts it to the turn, the Hub
    /// chat (F2) keeps Send enabled next to a Stop button of its own.
    /// </summary>
    [TestFixture]
    public sealed class ChatMidTurnLinesChatsEditModeTests
    {
        [Test]
        public void Overlay_AcceptsASendWhileBusy_AndShowsItAtOnce()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a house");
            harness.Sender.Stream(text: "Building");

            harness.Controller.Submit(text: "and paint it blue");

            List<ChatFeedLine> player = harness.Controller.Feed.Lines
                .Where(line => line.Kind == ChatFeedLineKind.Player).ToList();
            Assert.AreEqual(expected: 2, actual: player.Count,
                message: "the line is in the feed at once, as the player's");
            Assert.AreEqual(expected: "and paint it blue", actual: player[index: 1].Text);
            Assert.IsFalse(condition: harness.Controller.Feed.Lines.Any(line => line.Kind == ChatFeedLineKind.Error),
                message: "no busy refusal");
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the running turn is neither cancelled nor restarted");
            Assert.AreEqual(expected: 0, actual: harness.Sender.LastTurn.CancelCalls);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests[index: 0].Inbox.PendingCount,
                message: "the turn takes it at its next step");
        }

        [Test]
        public void Overlay_ALineTheTurnNeverDelivered_StartsOneTurnAfterTheAnswer()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a house");
            harness.Controller.Submit(text: "and paint it blue");

            harness.Sender.Stream(text: "Built.");
            harness.Sender.Complete();
            harness.Controller.Tick();

            Assert.AreEqual(expected: 2, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "and paint it blue", actual: harness.Sender.Requests[index: 1].Text);
            Assert.AreEqual(expected: 2,
                actual: harness.Controller.Feed.Lines.Count(line => line.Kind == ChatFeedLineKind.Player),
                message: "the line is not shown a second time");
        }

        [Test]
        public void Overlay_StopWithALineWaiting_StartsNoTurn()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a house");
            harness.Controller.Submit(text: "and paint it blue");
            LlmTurnInbox inbox = harness.Sender.Requests[index: 0].Inbox;

            Assert.IsTrue(condition: harness.Controller.StopActiveTurn());
            harness.Controller.Tick();

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the dialog does not go on by itself");
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            Assert.IsTrue(condition: inbox.IsClosed);
            Assert.AreEqual(expected: 1, actual: inbox.PendingCount,
                message: "the line stays for the orchestrator to keep in the history");
        }

        [Test]
        public void Panel_WhileBusy_KeepsSendEnabled_AndShowsStop()
        {
            using PanelHost host = new();
            Button stop = host.Stop;
            Assert.IsNotNull(anObject: stop,
                message: "a custom tree without a stop button gets one beside the send button");
            Assert.AreEqual(expected: host.Send.parent, actual: stop.parent);
            Assert.AreEqual(expected: DisplayStyle.None, actual: stop.style.display.value,
                message: "idle: nothing to stop");

            host.SetField(name: "_isSending", value: true);
            host.Invoke(method: "UpdateSendButtonVisualState");

            Assert.IsTrue(condition: host.Send.enabledSelf, message: "Send stays a send control while the turn runs");
            Assert.AreEqual(expected: ">", actual: host.Send.text);
            Assert.IsFalse(condition: host.Send.ClassListContains(cls: "coreai-chat-send-button-stop"));
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: stop.style.display.value,
                message: "Stop is available");
            Assert.IsTrue(condition: stop.enabledSelf);
            Assert.AreEqual(expected: "X", actual: stop.text);

            host.SetField(name: "_isStopping", value: true);
            host.Invoke(method: "UpdateSendButtonVisualState");
            Assert.IsFalse(condition: stop.enabledSelf, message: "a stop already under way takes no second click");
            Assert.IsFalse(condition: host.Send.enabledSelf);

            host.SetField(name: "_isStopping", value: false);
            host.SetField(name: "_isSending", value: false);
            host.Invoke(method: "UpdateSendButtonVisualState");
            Assert.AreEqual(expected: DisplayStyle.None, actual: stop.style.display.value);
        }

        [Test]
        public async Task Panel_ASendWhileBusy_GoesToTheRunningTurn_AndALineItNeverSawGetsItsOwnTurn()
        {
            using PanelHost host = new();
            GatedOrchestrator orchestrator = new();
            host.Panel.ChatService = new CoreAiChatService(orchestrator: orchestrator,
                settings: new CoreAISettingsOptions { EnableStreaming = true });
            Task<string> turn = host.Panel.SubmitMessageFromExternalAsync(messageText: "build a house",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;
            Assert.IsTrue(condition: host.Panel.IsRequestInProgress, message: "precondition: the turn runs");

            host.Input.value = "and paint it blue";
            host.Invoke(method: "TrySendInput", true);

            Assert.AreEqual(expected: 1, actual: orchestrator.Requests.Count,
                message: "the running turn is not interrupted");
            Assert.AreEqual(expected: "", actual: host.Input.value, message: "the line left the input");
            Assert.AreEqual(expected: 1, actual: orchestrator.Requests[index: 0].Inbox.PendingCount,
                message: "the line waits in the turn's inbox");
            Assert.IsTrue(condition: host.Panel.IsRequestInProgress);

            orchestrator.Release();
            await turn;
            for (int i = 0; i < 2000 && (orchestrator.Requests.Count < 2 || host.Panel.IsBusy); i++) await Task.Yield();

            Assert.AreEqual(expected: 2, actual: orchestrator.Requests.Count,
                message: "the fake never delivered the line, so it runs as a turn of its own after the answer");
            Assert.AreEqual(expected: "and paint it blue", actual: orchestrator.Requests[index: 1].Hint);
            Assert.IsFalse(condition: host.Panel.IsBusy);
        }

        /// <summary>A panel bound to a hand-made tree on a live UI panel: input, send button, message scroll.</summary>
        private sealed class PanelHost : IDisposable
        {
            private readonly GameObject _go;
            private readonly GameObject _documentHost;
            private readonly PanelSettings _settings;

            public PanelHost()
            {
                _settings = ScriptableObject.CreateInstance<PanelSettings>();
                _documentHost = new GameObject(name: "ChatMidTurnLines_PanelHost");
                _documentHost.SetActive(value: false);
                UIDocument document = _documentHost.AddComponent<UIDocument>();
                document.panelSettings = _settings;
                _documentHost.SetActive(value: true);

                VisualElement row = new();
                document.rootVisualElement.Add(child: row);
                ScrollView scroll = new();
                document.rootVisualElement.Add(child: scroll);
                Input = new TextField();
                Send = new Button { name = "coreai-chat-send" };
                row.Add(child: Input);
                row.Add(child: Send);

                _go = new GameObject(name: "ChatMidTurnLines_Panel");
                Panel = _go.AddComponent<CoreAiChatPanel>();
                Panel.SetActorIdentityProvider(
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "mid-turn-panel-test"));
                SetField(name: "_lifecycleActive", value: true);
                SetField(name: "MessageScroll", value: scroll);
                SetField(name: "InputField", value: Input);
                SetField(name: "SendButton", value: Send);
                SetField(name: "StopButton", value: Invoke(method: "ResolveOrCreateStopButton"));
            }

            public CoreAiChatPanel Panel { get; }
            public TextField Input { get; }
            public Button Send { get; }

            public Button Stop => (Button)typeof(CoreAiChatPanel)
                .GetField(name: "StopButton", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: Panel);

            public void SetField(string name, object value)
            {
                typeof(CoreAiChatPanel).GetField(name: name,
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(obj: Panel, value: value);
            }

            public object Invoke(string method, params object[] args)
            {
                return typeof(CoreAiChatPanel).GetMethod(name: method,
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(obj: Panel, parameters: args);
            }

            public void Dispose()
            {
                UnityEngine.Object.DestroyImmediate(obj: _go);
                UnityEngine.Object.DestroyImmediate(obj: _documentHost);
                UnityEngine.Object.DestroyImmediate(obj: _settings);
            }
        }

        /// <summary>Holds the first streamed turn open until released; later turns answer at once.</summary>
        private sealed class GatedOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _release =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public List<AiTaskRequest> Requests { get; } = new();

            public Task Started => _started.Task;

            public void Release()
            {
                _release.TrySetResult(result: true);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: "ok");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                Requests.Add(item: request);
                yield return new LlmStreamChunk { Text = "Building" };
                if (Requests.Count == 1)
                {
                    _started.TrySetResult(result: true);
                    await _release.Task;
                }

                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
