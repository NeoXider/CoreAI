#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// A background job in the MEAI tool loop and its threadless WebGL twin: <c>wait</c> with <c>background=true</c>
    /// answers its call at once with the job id, the turn goes on, and when the fake clock reaches the end the
    /// completion notice reaches the next model request of the same turn, once, as a user message after the turn's
    /// earlier messages. After the player's Stop, both stop policies leave the agent asleep until the player's next
    /// message, whose first request carries the job's record (cancelled) or completion (kept running) exactly once.
    /// The streaming loop's twin is <c>ToolJobStreamingEditModeTests</c>.
    /// </summary>
    [TestFixture]
    public sealed class ToolJobToolLoopEditModeTests
    {
        private static readonly AgentSessionMember Owner = new(sessionKey: "loop-session");
        private SynchronizationContext _previousContext;
        private double _now;
        private ToolJobRegistry _registry;

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _now = 0d;
            _registry = new ToolJobRegistry(clock: () => _now);
        }

        [TearDown]
        public void TearDown()
        {
            _registry.Dispose();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task BackgroundWait_AnswersAtOnce_AndItsCompletionReachesTheNextRequestOfTheTurn(bool webGlLoop)
        {
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Owner, inbox: inbox, traceId: "loop");
            WaitLlmTool wait = new();
            ScriptedClient inner = new((iteration, _) =>
            {
                if (iteration == 1) return WaitCall();

                if (iteration == 2)
                {
                    // WHY here: ten seconds of frames pass while the model writes its interim answer.
                    _now += 10d;
                    _registry.Pump();
                    return Text(text: "I started a 10 s wait in the background.");
                }

                return Text(text: "The wait is over; checking the tower now.");
            });
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<ILlmTool> { wait }, roleId: "Agent", maxConsecutiveErrors: 3)
            {
                Inbox = inbox, ToolJobs = _registry, ToolJobOwner = Owner
            };
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { wait.CreateAIFunction() } };

            MEAI.ChatResponse response = await Run(client: client, options: options, webGlLoop: webGlLoop);

            Assert.AreEqual(expected: 3, actual: inner.Requests.Count,
                message: "the notice that arrived during the answer made exactly one more round");
            MEAI.ChatMessage toolResult = inner.Requests[index: 1].Last(message => message.Role == MEAI.ChatRole.Tool);
            string answered = string.Concat(values: toolResult.Contents.OfType<MEAI.FunctionResultContent>()
                .Select(content => content.Result?.ToString()));
            StringAssert.Contains(expected: "running", actual: answered, message: "the call was answered at once");
            StringAssert.Contains(expected: "j1", actual: answered);
            List<MEAI.ChatMessage> third = inner.Requests[index: 2];
            MEAI.ChatMessage notice = third[index: third.Count - 1];
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: notice.Role);
            StringAssert.StartsWith(expected: "[background job j1 finished: ok] wait 'check the tower'",
                actual: notice.Text);
            Assert.AreEqual(expected: 1, actual: inbox.Delivered.Count(line =>
                line.StartsWith(value: ToolJobRegistry.NoticePrefix, comparisonType: StringComparison.Ordinal)));
            StringAssert.EndsWith(expected: "checking the tower now.", actual: response.Messages
                .Last(message => message.Role == MEAI.ChatRole.Assistant).Text);
        }

        [TestCase(false, ToolJobStopPolicy.CancelJobsOnStop)]
        [TestCase(true, ToolJobStopPolicy.CancelJobsOnStop)]
        [TestCase(false, ToolJobStopPolicy.KeepJobsOnStop)]
        [TestCase(true, ToolJobStopPolicy.KeepJobsOnStop)]
        public async Task StopThenANewPlayerMessage_TheNextRequestCarriesTheJobsRecordOnce_AndNothingWokeBetween(
            bool webGlLoop, ToolJobStopPolicy policy)
        {
            _registry.Settings.StopPolicy = policy;
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            WaitLlmTool wait = new();
            JobsLlmTool jobs = new();
            MEAI.ChatOptions options = new()
                { Tools = new List<MEAI.AITool> { wait.CreateAIFunction(), jobs.CreateAIFunction() } };

            LlmTurnInbox stoppedInbox = new();
            using (CancellationTokenSource stop = new())
            using (_registry.BeginTurn(owner: Owner, inbox: stoppedInbox, traceId: "t1", turnToken: stop.Token))
            {
                ScriptedClient first = new((iteration, _) =>
                {
                    if (iteration == 1) return WaitCall();

                    // WHY here: the player presses Stop while the model writes its interim answer.
                    _registry.StopSession(sessionKey: Owner.SessionKey);
                    stop.Cancel();
                    return Text(text: "I started a 10 s wait in the background.");
                });
                await Run(client: Client(inner: first, inbox: stoppedInbox, tools: new ILlmTool[] { wait, jobs }),
                    options: options, webGlLoop: webGlLoop, userText: "check the tower in 10 s");
            }

            _now += 10d;
            _registry.Pump();
            CollectionAssert.IsEmpty(collection: wakes, message: "nothing woke the agent between Stop and the player");
            Assert.AreEqual(expected: 0, actual: stoppedInbox.PendingCount);
            ToolJobState expectedState = policy == ToolJobStopPolicy.CancelJobsOnStop
                ? ToolJobState.Cancelled
                : ToolJobState.Succeeded;
            Assert.IsTrue(condition: _registry.TryGet(caller: Owner, id: "j1", job: out ToolJobSnapshot job,
                refusal: out _));
            Assert.AreEqual(expected: expectedState, actual: job.State);

            LlmTurnInbox nextInbox = new();
            ScriptedClient next = new((iteration, _) => Text(text: "Here is where things stand."));
            using (_registry.BeginTurn(owner: Owner, inbox: nextInbox, traceId: "t2"))
            using (ToolJobScope.Enter(registry: _registry, owner: Owner, traceId: "t2"))
            {
                StringAssert.Contains(
                    expected: policy == ToolJobStopPolicy.CancelJobsOnStop
                        ? "j1 wait 'check the tower' cancelled"
                        : "j1 wait 'check the tower' ok",
                    actual: await jobs.ExecuteAsync(), message: "the list shows the true state");
                await Run(client: Client(inner: next, inbox: nextInbox, tools: new ILlmTool[] { wait, jobs }),
                    options: options, webGlLoop: webGlLoop, userText: "what is going on?");
            }

            Assert.AreEqual(expected: 1, actual: next.Requests.Count);
            List<MEAI.ChatMessage> request = next.Requests[index: 0];
            List<MEAI.ChatMessage> records = request.Where(message =>
                    (message.Text ?? "").StartsWith(value: ToolJobRegistry.NoticePrefix,
                        comparisonType: StringComparison.Ordinal))
                .ToList();
            Assert.AreEqual(expected: 1, actual: records.Count, message: "exactly once");
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: records[index: 0].Role);
            StringAssert.StartsWith(
                expected: policy == ToolJobStopPolicy.CancelJobsOnStop
                    ? "[background job j1 cancelled: the player pressed Stop] wait 'check the tower'"
                    : "[background job j1 finished: ok] wait 'check the tower'",
                actual: records[index: 0].Text);
            Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: Owner));
        }

        private SmartToolCallingChatClient Client(ScriptedClient inner, LlmTurnInbox inbox, params ILlmTool[] tools)
        {
            return new SmartToolCallingChatClient(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<ILlmTool>(collection: tools), roleId: "Agent", maxConsecutiveErrors: 3)
            {
                Inbox = inbox, ToolJobs = _registry, ToolJobOwner = Owner
            };
        }

        private static MEAI.ChatResponse WaitCall()
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "call_wait", name: "wait",
                        arguments: new Dictionary<string, object>
                        {
                            ["seconds"] = 10d, ["reason"] = "check the tower", ["background"] = true
                        })
                }));
        }

        private static MEAI.ChatResponse Text(string text)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text));
        }

        private static async Task<MEAI.ChatResponse> Run(SmartToolCallingChatClient client, MEAI.ChatOptions options,
            bool webGlLoop, string userText = "check the tower in 10 s")
        {
            List<MEAI.ChatMessage> messages = new()
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: userText) };
            if (!webGlLoop) return await client.GetResponseAsync(chatMessages: messages, options: options);

            MethodInfo loop = typeof(SmartToolCallingChatClient).GetMethod(name: "GetWebGlResponseAsync",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: loop);
            return await (Task<MEAI.ChatResponse>)loop.Invoke(obj: client,
                parameters: new object[] { messages, options, CancellationToken.None });
        }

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
                if (Requests.Count > 4)
                    throw new InvalidOperationException(message: "The loop asked the model more often than expected.");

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
    }
}
#endif
