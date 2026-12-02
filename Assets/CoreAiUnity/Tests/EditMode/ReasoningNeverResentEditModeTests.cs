using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Diagnostics;
using CoreAI.Messaging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Reasoning never goes back to the model in a later turn: the orchestrator splits it off where a turn's final
    /// content is decided, so the stored answer, the published command, the returned text and the next request carry
    /// the clean answer, while the reasoning goes to <see cref="LlmCompletionResult.ReasoningContent"/> and the turn
    /// trace (clipped by <see cref="ICoreAISettings.TraceReasoningMaxChars"/>).
    /// </summary>
    [TestFixture]
    public sealed class ReasoningNeverResentEditModeTests
    {
        private const string Role = "reasoning_role";

        [TestCase("<think>R1</think>Answer one", "Answer one", "R1")]
        [TestCase("R1</think>Answer one", "Answer one", "R1")]
        [TestCase("Plain answer", "Plain answer", "")]
        public void Split_SeparatesTheAnswerFromItsReasoning(string content, string answer, string reasoning)
        {
            Assert.AreEqual(expected: answer, actual: LlmReasoningText.Split(content: content,
                reasoning: out string split));
            Assert.AreEqual(expected: reasoning, actual: split);
        }

        [Test]
        public void Split_UnterminatedReasoning_LeavesNoAnswer()
        {
            Assert.AreEqual(expected: "", actual: LlmReasoningText.Split(content: "<think>still thinking",
                reasoning: out string reasoning));
            Assert.AreEqual(expected: "still thinking", actual: reasoning);
        }

        [Test]
        public async Task NonStreaming_InlineReasoning_IsSplitAtCommit_AndNeverSentAgain()
        {
            Fixture fixture = new(streaming: false, answers: new[]
            {
                new Answer(text: "<think>secret plan one</think>Answer one"),
                new Answer(text: "R2 orphan</think>Answer two"),
                new Answer(text: "Answer three")
            });

            string first = await fixture.AskAsync(hint: "first");
            string second = await fixture.AskAsync(hint: "second");
            await fixture.AskAsync(hint: "third");

            Assert.AreEqual(expected: "Answer one", actual: first);
            Assert.AreEqual(expected: "Answer two", actual: second);
            CollectionAssert.AreEqual(expected: new[] { "Answer one", "Answer two", "Answer three" },
                actual: fixture.StoredAssistantAnswers());
            CollectionAssert.AreEqual(expected: new[] { "Answer one", "Answer two", "Answer three" },
                actual: fixture.Commands.Select(c => c.JsonPayload).ToArray(),
                message: "the published command carries the clean answer");
            fixture.AssertNoReasoningInAnyRequest(reasoning: new[] { "secret plan one", "R2 orphan" });
            fixture.AssertEachRequestExtendsThePrevious();

            AgentTurnTrace trace = fixture.Traces[index: 0];
            Assert.AreEqual(expected: "Answer one", actual: trace.AssistantResponse);
            Assert.AreEqual(expected: "secret plan one", actual: trace.ReasoningText);
            Assert.AreEqual(expected: "secret plan one".Length, actual: trace.ReasoningChars);
        }

        [Test]
        public async Task Streaming_ProviderReasoningChunks_ReachTheResultAndTrace_NotTheHistory()
        {
            Fixture fixture = new(streaming: true, answers: new[]
            {
                new Answer(text: "Answer one", providerReasoning: "provider thoughts one"),
                new Answer(text: "<think>inline two</think>Answer two", providerReasoning: "provider two"),
                new Answer(text: "Answer three")
            });

            await fixture.StreamAsync(hint: "first");
            await fixture.StreamAsync(hint: "second");
            await fixture.StreamAsync(hint: "third");

            CollectionAssert.AreEqual(expected: new[] { "Answer one", "Answer two", "Answer three" },
                actual: fixture.StoredAssistantAnswers());
            fixture.AssertNoReasoningInAnyRequest(reasoning: new[] { "provider thoughts one", "inline two", "provider two" });
            fixture.AssertEachRequestExtendsThePrevious();
            Assert.AreEqual(expected: "provider thoughts one", actual: fixture.Traces[index: 0].ReasoningText);
            Assert.AreEqual(expected: "provider two\n\ninline two", actual: fixture.Traces[index: 1].ReasoningText,
                message: "the provider's channel and the inline think text read as one record");
        }

        [Test]
        public async Task LegacyStoreWithThinkText_IsSentStrippedAndByteIdentical_InEveryRequest()
        {
            Fixture fixture = new(streaming: false, answers: new[]
            {
                new Answer(text: "Answer one"), new Answer(text: "Answer two"), new Answer(text: "Answer three")
            });
            fixture.Memory.AppendChatMessage(roleId: Role, role: "user", content: "old question");
            fixture.Memory.AppendChatMessage(roleId: Role, role: "assistant",
                content: "<think>stored by an earlier version</think>Old answer");

            await fixture.AskAsync(hint: "first");
            await fixture.AskAsync(hint: "second");
            await fixture.AskAsync(hint: "third");

            fixture.AssertNoReasoningInAnyRequest(reasoning: new[] { "stored by an earlier version" });
            fixture.AssertEachRequestExtendsThePrevious();
            Assert.IsTrue(condition: fixture.Llm.Requests.All(request =>
                    request.ChatHistory.Any(message => message.Text == "Old answer")),
                message: "the legacy answer is stripped the same way wherever it stands");
        }

        [Test]
        public async Task ReasoningOnlyAnswer_IsAnEmptyResponse_NotAnAnswer()
        {
            Fixture fixture = new(streaming: false, answers: new[] { new Answer(text: "<think>only thinking</think>") });

            LlmCompletionResult result = await fixture.Orchestrator.RunTaskResultAsync(task: fixture.Task(hint: "q"));

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
            CollectionAssert.IsEmpty(collection: fixture.StoredAssistantAnswers());
        }

        [Test]
        public async Task TraceReasoningMaxChars_OffOnOff()
        {
            string reasoning = new string(c: 'r', count: 50) + "END";
            Fixture fixture = new(streaming: false, answers: new[]
            {
                new Answer(text: "<think>" + reasoning + "</think>A1"),
                new Answer(text: "<think>" + reasoning + "</think>A2"),
                new Answer(text: "<think>" + reasoning + "</think>A3")
            });

            fixture.Settings.TraceReasoningMaxChars = 0;
            await fixture.AskAsync(hint: "one");
            fixture.Settings.TraceReasoningMaxChars = 10;
            await fixture.AskAsync(hint: "two");
            fixture.Settings.TraceReasoningMaxChars = 0;
            await fixture.AskAsync(hint: "three");

            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 0].ReasoningText);
            Assert.AreEqual(expected: reasoning.Length, actual: fixture.Traces[index: 0].ReasoningChars,
                message: "the length is kept even when the text is not");
            StringAssert.EndsWith(expected: "rrrrrrrEND", actual: fixture.Traces[index: 1].ReasoningText,
                message: "the end of the reasoning is kept, where the model decides");
            StringAssert.StartsWith(expected: "[43 chars of reasoning dropped]", actual: fixture.Traces[index: 1].ReasoningText);
            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 2].ReasoningText);
        }

        [Test]
        public async Task TraceContent_UsesRuntimeOptInAndScrubsReasoning()
        {
            Fixture fixture = new(streaming: false, answers: new[]
            {
                new Answer(text: "Visible.", providerReasoning: "secret sk-obviousdummytoken123"),
                new Answer(text: "Visible.", providerReasoning: "secret sk-obviousdummytoken123"),
                new Answer(text: "Visible.", providerReasoning: "secret sk-obviousdummytoken123")
            });
            bool enabled = false;
            fixture.Orchestrator.TraceContentAllowed = () => enabled;
            await fixture.AskAsync(hint: "private one");
            enabled = true;
            await fixture.AskAsync(hint: "private two");
            enabled = false;
            await fixture.AskAsync(hint: "private three");

            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 0].UserPayload);
            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 0].ReasoningText);
            StringAssert.Contains(expected: "private two", actual: fixture.Traces[index: 1].UserPayload);
            StringAssert.Contains(expected: "secret", actual: fixture.Traces[index: 1].ReasoningText);
            StringAssert.DoesNotContain(expected: "sk-obviousdummytoken123", actual: fixture.Traces[index: 1].ReasoningText);
            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 2].UserPayload);
            Assert.AreEqual(expected: "", actual: fixture.Traces[index: 2].ReasoningText);
        }

        [Test]
        public void TraceReasoningMaxChars_StaticSetting_OffOnOff()
        {
            ICoreAISettings original = CoreAISettings.Instance;
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;
            try
            {
                Assert.AreEqual(expected: ICoreAISettings.DefaultTraceReasoningMaxChars,
                    actual: CoreAISettings.TraceReasoningMaxChars);
                CoreAISettings.TraceReasoningMaxChars = 0;
                Assert.AreEqual(expected: 0, actual: CoreAISettings.TraceReasoningMaxChars);
                CoreAISettings.TraceReasoningMaxChars = 120;
                Assert.AreEqual(expected: 120, actual: CoreAISettings.TraceReasoningMaxChars);
                CoreAISettings.TraceReasoningMaxChars = -5;
                Assert.AreEqual(expected: 0, actual: CoreAISettings.TraceReasoningMaxChars);
                CoreAISettings.ResetOverrides();
                Assert.AreEqual(expected: ICoreAISettings.DefaultTraceReasoningMaxChars,
                    actual: CoreAISettings.TraceReasoningMaxChars);

                CoreAISettingsOptions options = new() { TraceReasoningMaxChars = 7 };
                Assert.AreEqual(expected: 7, actual: CoreAISettingsOptions.From(source: options).TraceReasoningMaxChars);
            }
            finally
            {
                CoreAISettings.Instance = original;
                CoreAISettings.ResetOverrides();
            }
        }

        [Test]
        public void RequestJournal_RecordsTheProviderReasoning_ClippedByTheSetting()
        {
            int limit = 8;
            AgentRequestJournal journal = new() { ReasoningMaxChars = () => limit };
            AgentRequestJournalScope scope = new(journal: journal, roleId: Role, traceId: "t1");
            AgentRequestRecorder recorder = journal.Begin(scope: scope, streaming: true, effortResolved: "high",
                contentAllowed: true, partsOfBody: null);
            recorder.Observe(update: new MEAI.ChatResponseUpdate
            {
                Contents = new List<MEAI.AIContent> { new MEAI.TextReasoningContent(text: "first half, ") }
            });
            recorder.Observe(update: new MEAI.ChatResponseUpdate
            {
                Contents = new List<MEAI.AIContent> { new MEAI.TextReasoningContent(text: "decision") }
            });
            recorder.Complete();

            AgentRequestRecord record = journal.Recent(max: 1)[index: 0];
            Assert.AreEqual(expected: "first half, decision".Length, actual: record.ReasoningChars);
            StringAssert.EndsWith(expected: "decision", actual: record.ReasoningText);
            Assert.AreEqual(expected: record.ReasoningChars,
                actual: (int)AgentSessionJson.Request(record: record)[propertyName: "reasoning_chars"]);
            Assert.IsNull(anObject: AgentSessionJson.Request(record: record, includeContent: false)[propertyName: "reasoning_text"],
                message: "the text is content; without content only the length is shown");
        }

        [Test]
        public async Task InGameChat_StoresTheAnswerWithoutReasoning()
        {
            Fixture.ScriptedLlm llm = new(answers: new[]
            {
                new Answer(text: "<think>hidden</think>Hello there"),
                new Answer(text: "Second answer")
            });
            InGameLlmChatService chat = new(llm: llm, systemPrompts: new AiOrchestratorHistoryEditModeTests.NullSys());

            LlmCompletionResult first = await chat.SendPlayerMessageAsync(message: "hi");
            await chat.SendPlayerMessageAsync(message: "and?");

            Assert.AreEqual(expected: "Hello there", actual: first.Content);
            Assert.AreEqual(expected: "hidden", actual: first.ReasoningContent);
            Assert.IsFalse(condition: llm.Requests[index: 1].ChatHistory.Any(m => (m.Text ?? "").Contains(value: "hidden")),
                message: "the next request carries the answer only");
        }

        /// <summary>One scripted answer: its text (may carry think tags) and its provider-channel reasoning.</summary>
        internal readonly struct Answer
        {
            public Answer(string text, string providerReasoning = "")
            {
                Text = text;
                ProviderReasoning = providerReasoning;
            }

            public string Text { get; }

            public string ProviderReasoning { get; }
        }

        private sealed class Fixture
        {
            public Fixture(bool streaming, Answer[] answers)
            {
                Settings = new CoreAISettingsOptions { EnableStreaming = streaming, ContextWindowTokens = 100000 };
                Llm = new ScriptedLlm(answers: answers);
                Memory = new LiveStore();
                AgentMemoryPolicy policy = new();
                policy.ConfigureChatHistory(roleId: Role, enabled: true, tokens: 8192, persist: false,
                    maxChatHistoryMessages: 0);
                policy.DisableMemoryTool(roleId: Role);
                Orchestrator = new AiOrchestrator(
                    authority: new AiOrchestratorHistoryEditModeTests.TestAuthority(), llm: Llm, commandSink: Sink,
                    telemetry: new AiOrchestratorHistoryEditModeTests.TestTelemetry(),
                    promptComposer: new AiPromptComposer(systemPrompts: new AiOrchestratorHistoryEditModeTests.NullSys(),
                        userTemplates: new AiOrchestratorHistoryEditModeTests.NullUsr(), luaScriptVersions: null,
                        dataOverlayVersions: null, memoryPolicy: policy, settings: Settings),
                    memoryStore: Memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: Settings,
                    actorIdentityProvider: AiOrchestratorHistoryEditModeTests.TestActorIdentityProvider,
                    traceSink: TraceSink) { TraceContentAllowed = () => true };
            }

            public CoreAISettingsOptions Settings { get; }

            public ScriptedLlm Llm { get; }

            public LiveStore Memory { get; }

            public AiOrchestrator Orchestrator { get; }

            public RecordingSink Sink { get; } = new();

            public InMemoryAgentTurnTraceSink TraceSink { get; } = new();

            public List<ApplyAiGameCommand> Commands => Sink.Commands;

            public List<AgentTurnTrace> Traces => TraceSink.Snapshot().ToList();

            public AiTaskRequest Task(string hint)
            {
                return new AiTaskRequest { RoleId = Role, Hint = hint, SourceTag = "Chat" };
            }

            public Task<string> AskAsync(string hint)
            {
                return Orchestrator.RunTaskAsync(task: Task(hint: hint));
            }

            public async Task StreamAsync(string hint)
            {
                await foreach (LlmStreamChunk _ in Orchestrator.RunStreamingAsync(task: Task(hint: hint)))
                {
                }
            }

            public string[] StoredAssistantAnswers()
            {
                return Memory.History.Where(m => m.Role == "assistant").Select(m => m.Content).ToArray();
            }

            public void AssertNoReasoningInAnyRequest(string[] reasoning)
            {
                Assert.AreEqual(expected: 3, actual: Llm.Requests.Count);
                foreach (LlmCompletionRequest request in Llm.Requests)
                foreach (string text in reasoning)
                {
                    Assert.IsFalse(condition: (request.ChatHistory ?? new List<MEAI.ChatMessage>()).Any(m =>
                            (m.Text ?? "").Contains(value: text) ||
                            m.Contents.OfType<MEAI.TextReasoningContent>().Any()),
                        message: "reasoning '" + text + "' went back to the model");
                    StringAssert.DoesNotContain(expected: text, actual: request.UserPayload ?? "");
                }
            }

            /// <summary>Every request's history starts with the whole history of the request before it.</summary>
            public void AssertEachRequestExtendsThePrevious()
            {
                for (int i = 1; i < Llm.Requests.Count; i++)
                {
                    IList<MEAI.ChatMessage> previous = Llm.Requests[index: i - 1].ChatHistory ?? new List<MEAI.ChatMessage>();
                    IList<MEAI.ChatMessage> current = Llm.Requests[index: i].ChatHistory ?? new List<MEAI.ChatMessage>();
                    Assert.GreaterOrEqual(arg1: current.Count, arg2: previous.Count);
                    for (int m = 0; m < previous.Count; m++)
                        Assert.AreEqual(expected: previous[index: m].Role + "|" + previous[index: m].Text,
                            actual: current[index: m].Role + "|" + current[index: m].Text,
                            message: "request " + i + " rewrote message " + m);
                }
            }

            internal sealed class ScriptedLlm : ILlmClient
            {
                private readonly Answer[] _answers;
                private int _next;

                public ScriptedLlm(Answer[] answers)
                {
                    _answers = answers;
                }

                public List<LlmCompletionRequest> Requests { get; } = new();

                public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                    CancellationToken cancellationToken = default)
                {
                    Answer answer = Take(request: request);
                    return System.Threading.Tasks.Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = true,
                        Content = answer.Text,
                        ReasoningContent = answer.ProviderReasoning
                    });
                }

                public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                    [EnumeratorCancellation] CancellationToken cancellationToken = default)
                {
                    Answer answer = Take(request: request);
                    await System.Threading.Tasks.Task.Yield();
                    if (!string.IsNullOrEmpty(value: answer.ProviderReasoning))
                        yield return new LlmStreamChunk { ReasoningText = answer.ProviderReasoning };

                    yield return new LlmStreamChunk { Text = answer.Text };
                    yield return new LlmStreamChunk { IsDone = true };
                }

                public void SetTools(IReadOnlyList<ILlmTool> tools)
                {
                }

                private Answer Take(LlmCompletionRequest request)
                {
                    Requests.Add(item: request);
                    Answer answer = _answers[System.Math.Min(val1: _next, val2: _answers.Length - 1)];
                    _next++;
                    return answer;
                }
            }

            /// <summary>A store whose appends the next read sees.</summary>
            internal sealed class LiveStore : IAgentMemoryStore
            {
                public List<ChatMessage> History { get; } = new();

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
                    History.Clear();
                }

                public void ClearChatHistory(string roleId)
                {
                    History.Clear();
                }

                public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
                {
                    History.Add(item: new ChatMessage { Role = role, Content = content });
                }

                public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
                {
                    return History.ToArray();
                }
            }

            internal sealed class RecordingSink : IAiGameCommandSink
            {
                public List<ApplyAiGameCommand> Commands { get; } = new();

                public void Publish(ApplyAiGameCommand command)
                {
                    Commands.Add(item: command);
                }
            }
        }
    }
}
