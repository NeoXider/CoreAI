#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The streaming twin of <see cref="ToolJobToolLoopEditModeTests"/>: in <see cref="MeaiLlmClient"/>'s streaming loop a
    /// background <c>wait</c> answers its call at once, and its completion, which arrives while the model streams its
    /// interim answer, makes exactly one more round whose request ends with the notice. After the player's Stop, the next
    /// turn's first streamed request carries the job's record (or its completion when jobs are kept) exactly once.
    /// </summary>
    [TestFixture]
    public sealed class ToolJobStreamingEditModeTests
    {
        private static readonly AgentSessionMember Owner = new(sessionKey: "stream-session");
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

        [Test]
        public async Task BackgroundWait_InTheStreamingLoop_ItsCompletionMakesOneMoreRoundEndingWithTheNotice()
        {
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Owner, inbox: inbox, traceId: "stream");
            StreamingClient inner = new(
                new[] { WaitCallUpdate() },
                new[] { TextUpdate(text: "I started a 10 s wait "), TextUpdate(text: "in the background.") },
                new[] { TextUpdate(text: "The wait is over.") })
            {
                OnRequest = iteration =>
                {
                    if (iteration != 2) return;

                    _now += 10d;
                    _registry.Pump();
                }
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Agent",
                UserPayload = "check the tower in 10 s",
                Tools = new List<ILlmTool> { new WaitLlmTool() },
                Inbox = inbox,
                ToolJobs = _registry,
                ToolJobOwner = Owner
            };

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request)) chunks.Add(item: chunk);

            Assert.AreEqual(expected: 3, actual: inner.Requests.Count);
            List<MEAI.ChatMessage> third = inner.Requests[index: 2];
            StringAssert.StartsWith(expected: "[background job j1 finished: ok] wait 'check the tower'",
                actual: third[index: third.Count - 1].Text);
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: third[index: third.Count - 1].Role);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunks.Last().Error), message: chunks.Last().Error);
        }

        [TestCase(ToolJobStopPolicy.CancelJobsOnStop)]
        [TestCase(ToolJobStopPolicy.KeepJobsOnStop)]
        public async Task StopThenANewPlayerMessage_TheStreamingLoopsNextRequestCarriesTheJobsRecordOnce(
            ToolJobStopPolicy policy)
        {
            _registry.Settings.StopPolicy = policy;
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            LlmTurnInbox stoppedInbox = new();
            using (CancellationTokenSource stop = new())
            using (_registry.BeginTurn(owner: Owner, inbox: stoppedInbox, traceId: "s1", turnToken: stop.Token))
            {
                StreamingClient first = new(new[] { WaitCallUpdate() },
                    new[] { TextUpdate(text: "I started a 10 s wait "), TextUpdate(text: "in the background.") })
                {
                    OnRequest = iteration =>
                    {
                        if (iteration != 2) return;

                        _registry.StopSession(sessionKey: Owner.SessionKey);
                        stop.Cancel();
                    }
                };
                await Drain(inner: first, inbox: stoppedInbox, userText: "check the tower in 10 s");
            }

            _now += 10d;
            _registry.Pump();
            CollectionAssert.IsEmpty(collection: wakes, message: "nothing woke the agent between Stop and the player");

            LlmTurnInbox nextInbox = new();
            StreamingClient next = new(new[] { TextUpdate(text: "Here is where things stand.") });
            using (_registry.BeginTurn(owner: Owner, inbox: nextInbox, traceId: "s2"))
            {
                await Drain(inner: next, inbox: nextInbox, userText: "what is going on?");
            }

            List<MEAI.ChatMessage> records = next.Requests[index: 0].Where(message =>
                (message.Text ?? "").StartsWith(value: ToolJobRegistry.NoticePrefix,
                    comparisonType: StringComparison.Ordinal)).ToList();
            Assert.AreEqual(expected: 1, actual: records.Count, message: "exactly once");
            StringAssert.StartsWith(
                expected: policy == ToolJobStopPolicy.CancelJobsOnStop
                    ? "[background job j1 cancelled: the player pressed Stop] wait 'check the tower'"
                    : "[background job j1 finished: ok] wait 'check the tower'",
                actual: records[index: 0].Text);
        }

        private async Task Drain(StreamingClient inner, LlmTurnInbox inbox, string userText)
        {
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Agent",
                UserPayload = userText,
                Tools = new List<ILlmTool> { new WaitLlmTool() },
                Inbox = inbox,
                ToolJobs = _registry,
                ToolJobOwner = Owner
            };
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
        }

        private static MEAI.ChatResponseUpdate TextUpdate(string text)
        {
            return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: text);
        }

        private static MEAI.ChatResponseUpdate WaitCallUpdate()
        {
            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: string.Empty);
            update.Contents.Add(item: new MEAI.FunctionCallContent(callId: "call_wait", name: "wait",
                arguments: new Dictionary<string, object>
                {
                    ["seconds"] = 10d, ["reason"] = "check the tower", ["background"] = true
                }));
            return update;
        }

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
                    throw new InvalidOperationException(message: "The loop asked the model more often than expected.");

                MEAI.ChatResponseUpdate[] script = _scripts.Dequeue();
                for (int i = 0; i < script.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return script[i];
                    if (i == 0) OnRequest?.Invoke(obj: Requests.Count);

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
}
#endif
