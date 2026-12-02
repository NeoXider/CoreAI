#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The request journal filled where the real OpenAI client sends: one record per HTTP request with its surface,
    /// effort asked for and sent, provider usage (cache reads and writes), timing and cost, the prefix comparison that
    /// explains a cache miss, and the content switches (the endpoint's input logging and the journal's own).
    /// </summary>
    public sealed class AgentRequestJournalEditModeTests
    {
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

        private const string Role = "JournalLead";

        [Test]
        public async Task EachRequest_IsRecorded_WithSurfaceEffortUsageTimingAndCost()
        {
            FakeClock clock = new();
            AgentRequestJournal journal = new(monotonicSeconds: clock.Now, unixMilliseconds: () => 1700000000000)
            {
                PriceSource = new FixedPrices(input: 2d, output: 8d)
            };
            JournalTransport transport = new(clock: clock) { Cached = 64, CacheWrite = 16, Reasoning = 5 };
            MeaiOpenAiChatClient client = Client(transport: transport, logInput: true);

            await client.GetResponseAsync(chatMessages: Messages(system: "Rules.\nBe brief.", user: "hello"),
                options: Options(journal: journal, effort: LlmReasoningEffort.High));

            IReadOnlyList<AgentRequestRecord> records = journal.Records(memberKey: KeyOfLead());
            Assert.AreEqual(expected: 1, actual: records.Count);
            AgentRequestRecord record = records[index: 0];
            Assert.AreEqual(expected: AgentRequestJournal.StatusOk, actual: record.Status);
            Assert.AreEqual(expected: "chat_completions", actual: record.ApiSurface);
            Assert.IsFalse(condition: record.Streaming);
            Assert.AreEqual(expected: 1, actual: record.Attempts);
            Assert.AreEqual(expected: "high", actual: record.EffortRequested);
            Assert.AreEqual(expected: "high", actual: record.EffortResolved);
            StringAssert.Contains(expected: "reasoning_effort=high", actual: record.EffortSent);
            Assert.IsTrue(condition: record.UsageReported);
            Assert.AreEqual(expected: 120, actual: record.PromptTokens);
            Assert.AreEqual(expected: 64, actual: record.CachedTokens);
            Assert.AreEqual(expected: 16, actual: record.CacheWriteTokens);
            Assert.AreEqual(expected: 5, actual: record.ReasoningTokens);
            Assert.AreEqual(expected: 64d / 120d, actual: record.CacheHitRate.Value, delta: 1e-9);
            Assert.AreEqual(expected: 250d, actual: record.TimeToFirstEventMs.Value, delta: 0.01,
                message: "the transport answered 0.25 s after the start");
            Assert.AreEqual(expected: 250d, actual: record.TotalMs.Value, delta: 0.01);
            Assert.AreEqual(expected: (120 * 2d + 12 * 8d) / 1000000d, actual: record.CostUsd.Value, delta: 1e-12);
            Assert.AreEqual(expected: 1700000000000, actual: record.StartedUnixMs);
            Assert.Greater(arg1: record.BodyBytes, arg2: 0);
            Assert.IsNull(anObject: record.Prefix, message: "the agent's first request has nothing to compare with");
        }

        [Test]
        public async Task ASecondRequest_ExplainsWhereItStopsRepeatingTheFirst()
        {
            AgentRequestJournal journal = new();
            JournalTransport transport = new(clock: new FakeClock());
            MeaiOpenAiChatClient client = Client(transport: transport, logInput: true);

            await client.GetResponseAsync(
                chatMessages: Messages(system: "line one\nline two\nworld tick=1", user: "first"),
                options: Options(journal: journal));
            await client.GetResponseAsync(
                chatMessages: Messages(system: "line one\nline two\nworld tick=2", user: "first"),
                options: Options(journal: journal));

            AgentRequestRecord second = journal.Records(memberKey: KeyOfLead())[index: 1];
            AgentRequestPrefix prefix = second.Prefix;
            Assert.IsNotNull(anObject: prefix);
            Assert.IsFalse(condition: prefix.ExtendsPrevious);
            Assert.AreEqual(expected: 1, actual: prefix.ComparedToMemberSequence);
            Assert.AreEqual(expected: 2, actual: prefix.MemberSequence);
            Assert.AreEqual(expected: "message 0 (system)", actual: prefix.PartLabel);
            Assert.AreEqual(expected: 3, actual: prefix.Line, message: "escaped newlines of the prompt count as lines");
            Assert.AreEqual(expected: 12, actual: prefix.Column, message: "the tick digit is the 12th character");
            Assert.Greater(arg1: prefix.CommonBytes, arg2: 0);
            string explanation = prefix.Describe();
            StringAssert.StartsWith(expected: "request 2 vs request 1: differs at byte ", actual: explanation);
            StringAssert.Contains(expected: "message 0 (system), line 3, column 12", actual: explanation);
            StringAssert.Contains(expected: "tick=1", actual: prefix.PreviousExcerpt);
            StringAssert.Contains(expected: "tick=2", actual: prefix.NextExcerpt);

            await client.GetResponseAsync(
                chatMessages: Messages(system: "line one\nline two\nworld tick=2", user: "first",
                    more: "second"),
                options: Options(journal: journal));
            AgentRequestPrefix appended = journal.Records(memberKey: KeyOfLead())[index: 2].Prefix;
            Assert.IsTrue(condition: appended.ExtendsPrevious, message: "a request that only adds messages repeats all");
            StringAssert.StartsWith(expected: "request 3 vs request 2: repeats all ", actual: appended.Describe());
        }

        [Test]
        public async Task ALongToolResult_IsRecordedInFullAndRetainedInTheNextPrefix()
        {
            AgentRequestJournal journal = new();
            MeaiOpenAiChatClient client = Client(transport: new JournalTransport(clock: new FakeClock()), logInput: true);
            string block = "HEAD" + new string(c: 'x', count: 99_992) + "TAIL";
            List<MEAI.ChatMessage> messages = new()
            {
                new(role: MEAI.ChatRole.User, content: "Inspect."),
                new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                    { new MEAI.FunctionCallContent(callId: "read1", name: "read") }),
                new(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                    { new MEAI.FunctionResultContent(callId: "read1", result: block) })
            };

            await client.GetResponseAsync(chatMessages: messages, options: Options(journal: journal));
            AgentRequestWirePart original = journal.LastRequest(memberKey: KeyOfLead()).Parts
                .Single(part => part.Role == "tool");
            Assert.AreEqual(expected: block, actual: original.Text);

            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Continue."));
            await client.GetResponseAsync(chatMessages: messages, options: Options(journal: journal));
            AgentRequestWirePart repeated = journal.LastRequest(memberKey: KeyOfLead()).Parts
                .Single(part => part.Role == "tool");
            Assert.AreEqual(expected: block, actual: repeated.Text);
            Assert.AreEqual(expected: original.Bytes, actual: repeated.Bytes);
            Assert.IsTrue(condition: journal.Records(memberKey: KeyOfLead())[index: 1].Prefix.ExtendsPrevious);
        }

        [Test]
        public async Task EndpointInputLoggingOff_RecordsSizesOnly()
        {
            AgentRequestJournal journal = new();
            MeaiOpenAiChatClient client = Client(transport: new JournalTransport(clock: new FakeClock()),
                logInput: false);

            await client.GetResponseAsync(chatMessages: Messages(system: "secret rules a", user: "secret question"),
                options: Options(journal: journal));
            await client.GetResponseAsync(chatMessages: Messages(system: "secret rules b", user: "secret question"),
                options: Options(journal: journal));

            AgentRequestRecord second = journal.Records(memberKey: KeyOfLead())[index: 1];
            Assert.IsFalse(condition: second.ContentRecorded);
            Assert.AreEqual(expected: "", actual: second.Prefix.PreviousExcerpt);
            Assert.AreEqual(expected: "", actual: second.Prefix.NextExcerpt);
            StringAssert.DoesNotContain(expected: "secret", actual: second.Prefix.Describe());
            AgentRequestWireView view = journal.LastRequest(memberKey: KeyOfLead());
            Assert.IsNull(anObject: view.SystemPrompt);
            Assert.Greater(arg1: view.SystemPromptCharacters, arg2: 0, message: "sizes stay");
            foreach (AgentRequestWirePart part in view.Parts) Assert.IsNull(anObject: part.Text);
        }

        [Test]
        public async Task RecordContent_SwitchesAtRuntime_FromTheNextRequest()
        {
            AgentRequestJournal journal = new();
            MeaiOpenAiChatClient client = Client(transport: new JournalTransport(clock: new FakeClock()),
                logInput: true);
            journal.RecordContent = false;
            await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "one"),
                options: Options(journal: journal));
            journal.RecordContent = true;
            await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "two"),
                options: Options(journal: journal));
            journal.RecordContent = false;
            await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "three"),
                options: Options(journal: journal));

            IReadOnlyList<AgentRequestRecord> records = journal.Records(memberKey: KeyOfLead());
            Assert.IsFalse(condition: records[index: 0].ContentRecorded);
            Assert.IsTrue(condition: records[index: 1].ContentRecorded);
            Assert.IsFalse(condition: records[index: 2].ContentRecorded);
        }

        [Test]
        public async Task TheRing_IsBoundedPerAgent_WhileTotalsKeepCounting()
        {
            AgentRequestJournal journal = new() { CapacityPerMember = 2 };
            MeaiOpenAiChatClient client = Client(transport: new JournalTransport(clock: new FakeClock()),
                logInput: true);
            for (int i = 0; i < 3; i++)
                await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "turn " + i),
                    options: Options(journal: journal));

            IReadOnlyList<AgentRequestRecord> kept = journal.Records(memberKey: KeyOfLead());
            Assert.AreEqual(expected: 2, actual: kept.Count);
            Assert.AreEqual(expected: 2, actual: kept[index: 0].MemberSequence);
            AgentRequestJournalMember member = journal.Members()[index: 0];
            Assert.AreEqual(expected: 3, actual: member.Totals.Requests);
            Assert.AreEqual(expected: 360, actual: member.Totals.PromptTokens);
        }

        [Test]
        public async Task AStreamedRequest_RecordsFirstEventFirstTextAndUsage()
        {
            FakeClock clock = new();
            AgentRequestJournal journal = new(monotonicSeconds: clock.Now);
            JournalTransport transport = new(clock: clock) { Streaming = true, Cached = 40 };
            MeaiOpenAiChatClient client = Client(transport: transport, logInput: true);

            StringBuilder text = new();
            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: Messages(system: "s", user: "stream please"),
                               options: Options(journal: journal)))
                text.Append(value: update.Text);

            AgentRequestRecord record = journal.Records(memberKey: KeyOfLead())[index: 0];
            Assert.AreEqual(expected: "Hello there", actual: text.ToString());
            Assert.AreEqual(expected: AgentRequestJournal.StatusOk, actual: record.Status);
            Assert.IsTrue(condition: record.Streaming);
            Assert.IsNotNull(anObject: record.TimeToFirstEventMs);
            Assert.IsNotNull(anObject: record.TimeToFirstTextMs);
            Assert.LessOrEqual(arg1: record.TimeToFirstEventMs.Value, arg2: record.TimeToFirstTextMs.Value);
            Assert.AreEqual(expected: 120, actual: record.PromptTokens);
            Assert.AreEqual(expected: 40, actual: record.CachedTokens);
        }

        [Test]
        public async Task AFailedRequest_IsRecordedRedacted_AndDoesNotBecomeTheBaseline()
        {
            AgentRequestJournal journal = new();
            JournalTransport transport = new(clock: new FakeClock());
            MeaiOpenAiChatClient client = Client(transport: transport, logInput: true);
            await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "ok"),
                options: Options(journal: journal));
            transport.FailWith = 400;

            Assert.ThrowsAsync<LlmClientException>(code: async () =>
                await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "fails"),
                    options: Options(journal: journal)));

            IReadOnlyList<AgentRequestRecord> records = journal.Records(memberKey: KeyOfLead());
            Assert.AreEqual(expected: AgentRequestJournal.StatusFailed, actual: records[index: 1].Status);
            StringAssert.DoesNotContain(expected: JournalTransport.LeakedKey, actual: records[index: 1].Error);
            StringAssert.Contains(expected: "HTTP 400", actual: records[index: 1].Error);
            Assert.AreEqual(expected: records[index: 0].Sequence,
                actual: journal.LastRequest(memberKey: KeyOfLead()).Sequence,
                message: "the latest successful request stays the request as sent");
        }

        [Test]
        public async Task DeclaredToolReasoningReplay_ChangesOnTheNextRequest()
        {
            OpenAiHttpOptions settings = new()
            {
                ApiBaseUrl = "https://fixture.invalid/v1", Model = "test-model",
                ApiSurface = LlmApiSurface.ChatCompletions
            };
            JournalTransport transport = new(clock: new FakeClock());
            MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            MEAI.ChatMessage[] messages =
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Inspect once."),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextReasoningContent(text: "Current-turn reasoning."),
                    new MEAI.FunctionCallContent(callId: "inspect1", name: "inspect")
                }),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                    { new MEAI.FunctionResultContent(callId: "inspect1", result: "done") })
            };
            foreach (bool enabled in new[] { false, true, false })
            {
                settings.ReplayToolReasoning = enabled;
                await client.GetResponseAsync(chatMessages: messages);
                Assert.AreEqual(expected: enabled, actual: transport.LastRequest.Contains(value: "Current-turn reasoning."));
            }
        }

        [Test]
        public async Task RecordedReasoning_ScrubsConfiguredAndRecognizableCredentials()
        {
            AgentRequestJournal journal = new();
            JournalTransport transport = new(clock: new FakeClock())
            {
                ReasoningText = "Compare dummy-configured-credential with sk-obviousdummytoken123."
            };
            MeaiOpenAiChatClient client = Client(transport: transport, logInput: true,
                apiKey: "dummy-configured-credential");
            await client.GetResponseAsync(chatMessages: Messages(system: "s", user: "u"),
                options: Options(journal: journal));

            AgentRequestRecord record = journal.Records(memberKey: KeyOfLead())[index: 0];
            string exported = AgentSessionJson.Request(record: record, includeContent: true).ToString();
            StringAssert.DoesNotContain(expected: "dummy-configured-credential", actual: exported);
            StringAssert.DoesNotContain(expected: "sk-obviousdummytoken123", actual: exported);
            StringAssert.Contains(expected: "Compare", actual: record.ReasoningText);
        }

        [Test]
        public void AJournalSwitchedOff_RecordsNothing_AndCanBeSwitchedBackOn()
        {
            AgentRequestJournal journal = new() { Enabled = false };
            AgentRequestJournalScope scope = new(journal: journal, roleId: Role);
            Assert.IsNull(anObject: scope.Begin(streaming: false, effortResolved: "", contentAllowed: true,
                partsOfBody: null));
            journal.Enabled = true;
            AgentRequestRecorder recorder = scope.Begin(streaming: false, effortResolved: "", contentAllowed: true,
                partsOfBody: null);
            recorder.Sending(apiSurface: "chat_completions", bodyJson: "{}", effortSent: "", streaming: false);
            recorder.Complete();
            recorder.Fail(error: new InvalidOperationException(message: "late"));

            AgentRequestRecord record = journal.Records(memberKey: AgentRequestJournal.KeyOf(roleId: Role, member: null))[index: 0];
            Assert.AreEqual(expected: AgentRequestJournal.StatusOk, actual: record.Status, message: "the first end wins");
            Assert.AreEqual(expected: "none sent", actual: record.EffortSent);
        }

        [Test]
        public void SubAgentRequests_KnowTheirLeadRole_FromTheTrace()
        {
            AgentRequestJournal journal = new();
            AgentRequestRecorder lead = new AgentRequestJournalScope(journal: journal, roleId: Role,
                    member: new AgentSessionMember(sessionKey: "s"), traceId: "t9")
                .Begin(streaming: false, effortResolved: "", contentAllowed: true, partsOfBody: null);
            lead.Complete();
            AgentRequestRecorder sub = new AgentRequestJournalScope(journal: journal, roleId: "Worker",
                    member: new AgentSessionMember(sessionKey: "w", memberPath: new[] { "A" }),
                    traceId: "t9.sub.A.1")
                .Begin(streaming: false, effortResolved: "", contentAllowed: true, partsOfBody: null);
            sub.Complete();

            IReadOnlyList<AgentRequestRecord> withSubAgents = journal.Recent(max: 0, roleId: Role, withSubAgents: true);
            Assert.AreEqual(expected: 2, actual: withSubAgents.Count);
            Assert.AreEqual(expected: Role, actual: withSubAgents[index: 1].LeadRoleId);
            Assert.AreEqual(expected: "t9", actual: withSubAgents[index: 1].LeadTraceId);
            Assert.AreEqual(expected: 1, actual: journal.Recent(max: 0, roleId: Role).Count);
            Assert.AreEqual(expected: Role, actual: journal.LeadRoleOf(traceId: "t9.sub.A.1.sub.B.1"));
        }

        [Test]
        public void Redaction_MasksKeysBearerTokensAndKeyParameters()
        {
            string scrubbed = AgentSessionRedaction.Scrub(
                text: "Authorization: Bearer sk-abcdefghijklmnop1234 url=https://x.test/v1?key=AIzaSECRET&x=1 " +
                      "\"api_key\": \"plainsecret\"");

            StringAssert.DoesNotContain(expected: "abcdefghijklmnop1234", actual: scrubbed);
            StringAssert.DoesNotContain(expected: "AIzaSECRET", actual: scrubbed);
            StringAssert.DoesNotContain(expected: "plainsecret", actual: scrubbed);
            StringAssert.Contains(expected: "&x=1", actual: scrubbed);
        }

        [Test]
        public async Task TheOrchestrator_RecordsEveryRoundtripOfItsTurns_UnderItsSessionMember()
        {
            PromptPrefixHarness harness = new();
            AgentRequestJournal journal = new();
            harness.Orchestrator.RequestJournal = journal;

            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "how much ore?"));
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "and now?"));

            IReadOnlyList<AgentRequestJournalMember> members = journal.Members();
            Assert.AreEqual(expected: 1, actual: members.Count);
            AgentRequestJournalMember lead = members[index: 0];
            Assert.AreEqual(expected: PromptPrefixHarness.LeadRole, actual: lead.RoleId);
            Assert.IsTrue(condition: lead.IsLead);
            Assert.AreEqual(expected: 4, actual: lead.Totals.Requests, message: "two turns of tool call plus answer");
            IReadOnlyList<AgentRequestRecord> records = journal.Records(memberKey: lead.Key);
            Assert.IsTrue(condition: records[index: 1].Prefix.ExtendsPrevious,
                message: "a cache-stable tool roundtrip only appends to its turn's first request");
            Assert.IsNotNull(anObject: records[index: 2].Prefix);
            StringAssert.StartsWith(expected: "request 3 vs request 2", actual: records[index: 2].Prefix.Describe());

            harness.Orchestrator.RequestJournal = null;
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "off now"));
            Assert.AreEqual(expected: 4, actual: journal.Members()[index: 0].Totals.Requests,
                message: "a journal removed at runtime records nothing from the next turn");
        }

        private static string KeyOfLead()
        {
            return AgentRequestJournal.KeyOf(roleId: Role, member: new AgentSessionMember(sessionKey: "s1"));
        }

        private static MeaiOpenAiChatClient Client(JournalTransport transport, bool logInput, string apiKey = JournalTransport.LeakedKey)
        {
            return new MeaiOpenAiChatClient(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "http://127.0.0.1:1234/v1", ApiKey = apiKey,
                Model = "journal-model", ApiSurface = LlmApiSurface.ChatCompletions, OverrideTemperature = false,
                LogLlmInput = logInput, LogLlmOutput = false
            }, transport: transport, log: NullLog.Instance);
        }

        private static MEAI.ChatOptions Options(AgentRequestJournal journal,
            LlmReasoningEffort effort = LlmReasoningEffort.Default)
        {
            MEAI.ChatOptions options = new() { AdditionalProperties = new MEAI.AdditionalPropertiesDictionary() };
            options.AdditionalProperties[key: AgentRequestJournalScope.OptionsKey] = new AgentRequestJournalScope(
                journal: journal, roleId: Role, member: new AgentSessionMember(sessionKey: "s1"), traceId: "trace-1",
                endpointId: "local", model: "journal-model",
                effortRequested: effort == LlmReasoningEffort.Default ? "default" : effort.ToString().ToLowerInvariant());
            if (effort != LlmReasoningEffort.Default)
                options.AdditionalProperties[key: "coreai.reasoning"] = new LlmReasoningOptions(effort: effort);
            return options;
        }

        private static List<MEAI.ChatMessage> Messages(string system, string user, string more = null)
        {
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: system),
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: user)
            };
            if (more != null)
            {
                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "ok"));
                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: more));
            }

            return messages;
        }

        private sealed class FakeClock
        {
            public double Seconds;

            public double Now()
            {
                return Seconds;
            }
        }

        private sealed class FixedPrices : IAgentRequestPriceSource
        {
            private readonly double _input;
            private readonly double _output;

            public FixedPrices(double input, double output)
            {
                _input = input;
                _output = output;
            }

            public bool TryGetPrices(string endpointId, string model, out double? inputPerMillion,
                out double? outputPerMillion)
            {
                inputPerMillion = _input;
                outputPerMillion = _output;
                return endpointId == "local";
            }
        }

        /// <summary>Answers every request with one text completion (or an SSE stream) and the configured usage.</summary>
        private sealed class JournalTransport : IOpenAiHttpTransport
        {
            public const string LeakedKey = "sk-journaltestsecret000111";

            private readonly FakeClock _clock;

            public JournalTransport(FakeClock clock)
            {
                _clock = clock;
            }

            public bool Streaming { get; set; }

            public int Cached { get; set; }

            public int CacheWrite { get; set; }

            public int Reasoning { get; set; }

            public int FailWith { get; set; }

            public string LastRequest { get; private set; } = "";

            public string ReasoningText { get; set; } = "";

            public string DebugLabel => "journal fixture";

            public bool SupportsSseStreaming => Streaming;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request.JsonBody;
                _clock.Seconds += 0.25;
                if (FailWith > 0)
                    return Task.FromResult(result: new OpenAiHttpPostResult
                    {
                        StatusCode = FailWith,
                        BodyText = "{\"error\":{\"message\":\"Incorrect API key provided: " + LeakedKey + "\"}}"
                    });

                JObject completion = new()
                {
                    [propertyName: "id"] = "chatcmpl-journal",
                    [propertyName: "object"] = "chat.completion",
                    [propertyName: "model"] = "journal-model",
                    [propertyName: "choices"] = new JArray
                    {
                        new JObject
                        {
                            [propertyName: "index"] = 0,
                            [propertyName: "message"] = new JObject
                                {
                                    [propertyName: "role"] = "assistant",
                                    [propertyName: "content"] = "Answer.",
                                    [propertyName: "reasoning_content"] = ReasoningText
                                },
                            [propertyName: "finish_reason"] = "stop"
                        }
                    },
                    [propertyName: "usage"] = Usage()
                };
                return Task.FromResult(result: new OpenAiHttpPostResult
                    { StatusCode = 200, BodyText = completion.ToString(formatting: Newtonsoft.Json.Formatting.None) });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                _clock.Seconds += 0.1;
                JObject usageChunk = new()
                {
                    [propertyName: "choices"] = new JArray(),
                    [propertyName: "usage"] = Usage()
                };
                string payload =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"}}]}\n\n" +
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n" +
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\" there\"},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: " + usageChunk.ToString(formatting: Newtonsoft.Json.Formatting.None) + "\n\n" +
                    "data: [DONE]\n\n";
                MemoryStream stream = new(buffer: Encoding.UTF8.GetBytes(s: payload));
                return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }
                    .WithRawStream(stream: stream));
            }

            private JObject Usage()
            {
                JObject usage = new()
                {
                    [propertyName: "prompt_tokens"] = 120,
                    [propertyName: "completion_tokens"] = 12,
                    [propertyName: "total_tokens"] = 132,
                    [propertyName: "prompt_tokens_details"] = new JObject { [propertyName: "cached_tokens"] = Cached },
                    [propertyName: "completion_tokens_details"] =
                        new JObject { [propertyName: "reasoning_tokens"] = Reasoning }
                };
                if (CacheWrite > 0) usage[propertyName: "cache_creation_input_tokens"] = CacheWrite;
                return usage;
            }
        }
    }
}
#endif
