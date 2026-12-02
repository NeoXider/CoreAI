#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Core.Tests.EditMode.SubAgents;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System.Threading;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="AgentSessionSnapshot.ToJson"/> and <see cref="AgentSessionDiagnostics"/> (the core of the MCP
    /// <c>agent_session</c> tool): the stable field names of <c>coreai.agent_session/1</c>, sizes, redaction, the
    /// content switch, history paging, sections, sub-agents, jobs, the stats table and the output bound.
    /// </summary>
    public sealed class AgentSessionJsonEditModeTests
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

        [Test]
        public void SnapshotJson_KeepsItsFieldNames()
        {
            SessionFixture fixture = new();
            fixture.Send(trace: "t1", system: fixture.SystemPrompt, user: "build a wall", prompt: 900, cached: 0);
            fixture.Send(trace: "t2", system: fixture.SystemPrompt, user: "and a door", prompt: 950, cached: 800);

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson());

            CollectionAssert.AreEqual(expected: new[]
            {
                "schema", "role_id", "mode", "source", "explicit_role", "content", "role_config", "system_prompt",
                "tools", "skills", "history", "budget", "context_report", "last_request", "requests", "totals",
                "members", "jobs", "notes"
            }, actual: Names(token: json));
            Assert.AreEqual(expected: AgentSessionJson.Schema, actual: (string)json[propertyName: "schema"]);
            Assert.AreEqual(expected: "coreai.agent_session/1", actual: AgentSessionJson.Schema);
            CollectionAssert.AreEqual(expected: new[] { "snapshot", "orchestration" },
                actual: Names(token: json[propertyName: "mode"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "source", "chars", "tokens", "text", "request_seq", "composed", "parts"
            }, actual: Names(token: json[propertyName: "system_prompt"]));
            CollectionAssert.AreEqual(expected: new[] { "sent", "stored", "request_estimate" },
                actual: Names(token: json[propertyName: "history"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "count", "offset", "returned", "next_offset", "request_seq", "tokens", "messages"
            }, actual: Names(token: json[propertyName: "history"][key: "sent"]));

            JObject request = (JObject)json[propertyName: "requests"][key: "items"][key: 1];
            CollectionAssert.AreEqual(expected: new[]
            {
                "seq", "member_seq", "role_id", "member", "member_key", "session", "trace_id", "endpoint", "model",
                "api", "streaming", "attempts", "status", "started_unix_ms", "ttfe_ms", "ttft_ms", "total_ms",
                "effort", "usage", "cost_usd", "body_bytes", "body_tokens", "parts", "prefix"
            }, actual: Names(token: request));
            CollectionAssert.AreEqual(expected: new[] { "requested", "resolved", "sent" },
                actual: Names(token: request[propertyName: "effort"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "reported", "prompt", "output", "reasoning", "cached", "cache_write", "cache_hit_rate"
            }, actual: Names(token: request[propertyName: "usage"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "compared_to_seq", "compared_to", "common_bytes", "common_tokens", "previous_bytes", "next_bytes",
                "extends_previous", "part_index", "part", "line", "column", "explanation", "before", "after"
            }, actual: Names(token: request[propertyName: "prefix"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "requests", "ok", "failed", "with_usage", "prompt_tokens", "output_tokens", "reasoning_tokens",
                "cached_tokens", "cache_write_tokens", "cache_hit_rate", "cost_usd", "unpriced", "avg_ttfe_ms",
                "last_ttfe_ms"
            }, actual: Names(token: json[propertyName: "totals"]));
            CollectionAssert.AreEqual(expected: new[]
            {
                "name", "description_chars", "schema_chars", "schema_tokens", "tokens", "allow_duplicates",
                "description"
            }, actual: Names(token: json[propertyName: "tools"][key: "items"][key: 0]));
        }

        [Test]
        public void SnapshotJson_CarriesTheRequestAsSent_SizesAndUsage()
        {
            SessionFixture fixture = new();
            fixture.Send(trace: "t1", system: fixture.SystemPrompt, user: "build a wall", prompt: 900, cached: 0);
            fixture.Send(trace: "t2", system: fixture.SystemPrompt + "\ntick=2", user: "and a door", prompt: 950,
                cached: 800);

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson());

            JToken system = json[propertyName: "system_prompt"];
            Assert.AreEqual(expected: "last_request", actual: (string)system[key: "source"]);
            Assert.AreEqual(expected: fixture.SystemPrompt + "\ntick=2", actual: (string)system[key: "text"]);
            Assert.AreEqual(expected: (fixture.SystemPrompt + "\ntick=2").Length, actual: (int)system[key: "chars"]);
            JToken tool = json[propertyName: "tools"][key: "items"][key: 0];
            Assert.AreEqual(expected: "inspect_wall", actual: (string)tool[key: "name"]);
            Assert.AreEqual(expected: SessionFixture.Schema.Length, actual: (int)tool[key: "schema_chars"]);
            Assert.Greater(arg1: (int)tool[key: "schema_tokens"], arg2: 0);
            Assert.AreEqual(expected: 1, actual: (int)json[propertyName: "skills"][key: "count"]);
            Assert.AreEqual(expected: "Walls", actual: (string)json[propertyName: "skills"][key: "items"][key: 0][key: "name"]);
            JArray sent = (JArray)json[propertyName: "history"][key: "sent"][key: "messages"];
            Assert.AreEqual(expected: "system", actual: (string)sent[index: 0][key: "role"]);
            Assert.AreEqual(expected: "and a door", actual: (string)sent[index: 1][key: "content"]);
            JToken second = json[propertyName: "requests"][key: "items"][key: 1];
            Assert.AreEqual(expected: 800, actual: (int)second[key: "usage"][key: "cached"]);
            Assert.AreEqual(expected: 0.842, actual: (double)second[key: "usage"][key: "cache_hit_rate"], delta: 1e-9);
            StringAssert.StartsWith(expected: "request 2 vs request 1: differs at byte ",
                actual: (string)second[key: "prefix"][key: "explanation"]);
            Assert.AreEqual(expected: "message 0 (system)", actual: (string)second[key: "prefix"][key: "part"]);
            Assert.AreEqual(expected: 2, actual: (int)json[propertyName: "totals"][key: "requests"]);
            Assert.AreEqual(expected: 800, actual: (long)json[propertyName: "totals"][key: "cached_tokens"]);
            JArray parts = (JArray)json[propertyName: "last_request"][key: "parts"];
            Assert.AreEqual(expected: "message 0 (system)", actual: (string)parts[index: 0][key: "label"]);
            Assert.Greater(arg1: (int)parts[index: 0][key: "bytes"], arg2: 0);
        }

        [Test]
        public void SnapshotJson_MasksCredentials()
        {
            SessionFixture fixture = new();
            fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: "user",
                content: "my key is sk-abcdefghijklmnopqrstuv and Authorization: Bearer tok_1234567890abcdef");
            fixture.Send(trace: "t1", system: "Use api_key=topsecretvalue1 to call it.", user: "hi", prompt: 10,
                cached: 0);

            string json = fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson(
                options: new AgentSessionJsonOptions { Full = true });

            StringAssert.DoesNotContain(expected: "abcdefghijklmnopqrstuv", actual: json);
            StringAssert.DoesNotContain(expected: "tok_1234567890abcdef", actual: json);
            StringAssert.DoesNotContain(expected: "topsecretvalue1", actual: json);
            StringAssert.Contains(expected: AgentSessionRedaction.Mask, actual: json);
            StringAssert.DoesNotContain(expected: SessionFixture.ApiKey, actual: json);
        }

        [Test]
        public void SizesOnly_WritesNoText_AndKeepsSizes()
        {
            SessionFixture fixture = new();
            fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: "user", content: "PRIVATE-LINE");
            fixture.Send(trace: "t1", system: "PRIVATE-SYSTEM", user: "PRIVATE-USER", prompt: 10, cached: 0);
            fixture.Send(trace: "t2", system: "PRIVATE-SYSTEM 2", user: "PRIVATE-USER", prompt: 10, cached: 0);

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role)
                .ToJson(options: new AgentSessionJsonOptions { IncludeContent = false }));

            string text = json.ToString(formatting: Formatting.None);
            StringAssert.DoesNotContain(expected: "PRIVATE", actual: text);
            Assert.AreEqual(expected: "sizes_only", actual: (string)json[propertyName: "content"]);
            Assert.IsNull(anObject: json[propertyName: "system_prompt"][key: "text"]);
            Assert.AreEqual(expected: "PRIVATE-SYSTEM 2".Length, actual: (int)json[propertyName: "system_prompt"][key: "chars"]);
            JToken stored = json[propertyName: "history"][key: "stored"][key: "messages"][key: 0];
            Assert.AreEqual(expected: "PRIVATE-LINE".Length, actual: (int)stored[key: "chars"]);
            Assert.IsNull(anObject: stored[key: "content"]);
            Assert.IsNull(anObject: json[propertyName: "requests"][key: "items"][key: 1][key: "prefix"][key: "before"]);
        }

        [Test]
        public void History_IsPaged()
        {
            SessionFixture fixture = new();
            for (int i = 0; i < 5; i++)
                fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: i % 2 == 0 ? "user" : "assistant",
                    content: "message " + i);

            JObject page = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role)
                .ToJson(options: new AgentSessionJsonOptions { HistoryOffset = 2, HistoryLimit = 2 }));
            JToken stored = page[propertyName: "history"][key: "stored"];
            Assert.AreEqual(expected: 5, actual: (int)stored[key: "count"]);
            Assert.AreEqual(expected: 2, actual: (int)stored[key: "returned"]);
            Assert.AreEqual(expected: 4, actual: (int)stored[key: "next_offset"]);
            Assert.AreEqual(expected: "message 2", actual: (string)stored[key: "messages"][key: 0][key: "content"]);

            JObject last = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role)
                .ToJson(options: new AgentSessionJsonOptions { HistoryOffset = 4, HistoryLimit = 2 }));
            Assert.AreEqual(expected: 1, actual: (int)last[propertyName: "history"][key: "stored"][key: "returned"]);
            Assert.AreEqual(expected: -1, actual: (int)last[propertyName: "history"][key: "stored"][key: "next_offset"]);
        }

        [Test]
        public void FullHistory_CarriesACompleteLargeToolBlock()
        {
            SessionFixture fixture = new();
            string block = "HEAD" + new string(c: 'x', count: 99_992) + "TAIL";
            fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: "tool", content: block);

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson(
                options: new AgentSessionJsonOptions { Sections = new[] { "history" }, Full = true }));

            JToken message = json[propertyName: "history"][key: "stored"][key: "messages"][key: 0];
            Assert.AreEqual(expected: block, actual: (string)message[key: "content"]);
            Assert.AreEqual(expected: 100_000, actual: (int)message[key: "chars"]);
        }

        [Test]
        public void Sections_SelectWhatIsWritten_AndLongTextIsClipped()
        {
            SessionFixture fixture = new();
            fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: "user",
                content: new string(c: 'x', count: 1000));

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson(
                options: new AgentSessionJsonOptions { Sections = new[] { "history" }, ClipChars = 100 }));

            CollectionAssert.AreEqual(expected: new[]
                { "schema", "role_id", "mode", "source", "explicit_role", "content", "history" }, actual: Names(token: json));
            JToken message = json[propertyName: "history"][key: "stored"][key: "messages"][key: 0];
            Assert.IsTrue(condition: (bool)message[key: "content_clipped"]);
            Assert.Less(arg1: ((string)message[key: "content"]).Length, arg2: 200);
            Assert.AreEqual(expected: 1000, actual: (int)message[key: "chars"]);
        }

        [TestCase("NOT DONE: Add the roof")]
        [TestCase("**NOT DONE:** Add the roof. **DONE:** Walls are up.")]
        public async Task Diagnostics_ReportsAnUnfinishedMemberAsPaused(string content)
        {
            SessionFixture fixture = new();
            fixture.Inspector.RequestJournal = null;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.ModelReply(
                    content: content))
            };
            using OrchestratorSessionRegistry sessions = new(
                options: new OrchestratorModeOptions { Enabled = true, MaxSubAgentAutoContinues = 0 },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner);
            fixture.Inspector.OrchestratorSessions = sessions;
            SubAgentTeam team = sessions.GetOrCreate(conversationKey: "actor/lead").Team;
            team.Start(subAgentId: "builder", task: "Build the tower");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot()[index: 0].IsIdle));
            AgentSessionDiagnostics diagnostics = new(inspector: fixture.Inspector) { ContentAllowed = () => true };

            JObject result = diagnostics.Get(roleId: SessionFixture.Role, member: "builder-1",
                options: new AgentSessionJsonOptions { IncludeContent = true });

            JToken member = result[propertyName: "members"][key: 0];
            Assert.AreEqual(expected: "paused", actual: (string)member[key: "state"]);
            StringAssert.StartsWith(expected: "stopped without finishing: Add the roof",
                actual: (string)member[key: "last_error"]);
            StringAssert.DoesNotContain(expected: "DONE:", actual: (string)member[key: "last_error"]);
        }

        [Test]
        public void SubAgentsAndJobs_AreListed_WithTheSameDataPerMember()
        {
            SessionFixture fixture = new();
            fixture.Send(trace: "lead-1", system: fixture.SystemPrompt, user: "split the work", prompt: 500,
                cached: 0);
            fixture.Send(trace: "lead-1.sub.A.1", system: "You are worker A.", user: "build the north wall",
                prompt: 200, cached: 0, roleId: "Worker",
                member: new AgentSessionMember(sessionKey: "actor/Worker", memberPath: new[] { "A" }));
            fixture.Jobs.Start(owner: new AgentSessionMember(sessionKey: "actor/Worker", memberPath: new[] { "A" }),
                kind: "wait", label: "cool down", work: ToolJobWorks.Timer(seconds: 30, note: "done"));
            fixture.Jobs.Start(owner: new AgentSessionMember(sessionKey: "someone/else"), kind: "wait",
                label: "not ours", work: ToolJobWorks.Timer(seconds: 30, note: "done"));

            JObject json = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson());

            JArray members = (JArray)json[propertyName: "members"];
            Assert.AreEqual(expected: 1, actual: members.Count);
            JToken worker = members[index: 0];
            Assert.AreEqual(expected: "A", actual: (string)worker[key: "name"]);
            Assert.AreEqual(expected: "Worker", actual: (string)worker[key: "role_id"]);
            Assert.AreEqual(expected: "journal", actual: (string)worker[key: "source"]);
            Assert.AreEqual(expected: 1, actual: (int)worker[key: "totals"][key: "requests"]);
            Assert.AreEqual(expected: "You are worker A.", actual: (string)worker[key: "system_prompt"][key: "text"]);
            Assert.AreEqual(expected: "build the north wall",
                actual: (string)worker[key: "history_sent"][key: "messages"][key: 1][key: "content"]);
            JArray jobs = (JArray)json[propertyName: "jobs"];
            Assert.AreEqual(expected: 1, actual: jobs.Count, message: "only the jobs of the role's agents");
            Assert.AreEqual(expected: "cool down", actual: (string)jobs[index: 0][key: "label"]);
            Assert.AreEqual(expected: "A", actual: (string)jobs[index: 0][key: "owner"][key: "name"]);
            Assert.AreEqual(expected: "running", actual: (string)jobs[index: 0][key: "state"]);
        }

        [Test]
        public void ContextReport_IsWritten_WhenASourceSuppliesIt()
        {
            SessionFixture fixture = new();
            fixture.Inspector.ContextReports = new FixedReports(report: AgentSessionContextReportSnapshot.From(
                parts: new[] { ("system prompt", 400, 100), ("tool inspect_wall", 120, 30) }, source: "test"));

            JToken report = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson())
                [propertyName: "context_report"];

            Assert.AreEqual(expected: 130, actual: (int)report[key: "total_tokens"]);
            Assert.AreEqual(expected: 30, actual: (int)report[key: "tool_tokens"]);
            Assert.AreEqual(expected: 100, actual: (int)report[key: "text_tokens"]);
            Assert.IsTrue(condition: (bool)report[key: "parts"][key: 1][key: "tool"]);
        }

        [Test]
        public void ContextReport_FromTheOrchestratorsRecorder_ShowsTheTurnsStartCostPerPart()
        {
            SessionFixture fixture = new();
            AgentContextReportRecorder recorder = new();
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(
                llm: new AgentRoleTestHarness.CapturingLlmClient(), policy: fixture.Policy);
            orchestrator.ContextReports = recorder;
            fixture.Inspector.ContextReports = recorder;

            orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = SessionFixture.Role, Hint = "Build a wall." })
                .GetAwaiter().GetResult();

            JToken report = JObject.Parse(json: fixture.Inspector.Inspect(roleId: SessionFixture.Role).ToJson())
                [propertyName: "context_report"];
            Assert.IsNotNull(anObject: report, message: "the recorder fills the snapshot's slot");
            List<string> names = report[key: "parts"].Select(part => (string)part[key: "name"]).ToList();
            CollectionAssert.Contains(collection: names, actual: "system prompt");
            CollectionAssert.Contains(collection: names, actual: "user message");
            CollectionAssert.Contains(collection: names, actual: "tool inspect_wall");
            Assert.Greater(arg1: (int)report[key: "tool_tokens"], arg2: 0);
            Assert.AreEqual(expected: (int)report[key: "total_tokens"],
                actual: (int)report[key: "tool_tokens"] + (int)report[key: "text_tokens"]);
            Assert.IsFalse(condition: recorder.TryGetReport(roleId: "NoSuchRole", report: out _));
        }

        [Test]
        public void Diagnostics_ListGetAndStats_AnswerFromTheRunningSession()
        {
            SessionFixture fixture = new();
            fixture.Send(trace: "t1", system: fixture.SystemPrompt, user: "one", prompt: 900, cached: 0);
            fixture.Send(trace: "t2", system: fixture.SystemPrompt + "\nchanged", user: "two", prompt: 950,
                cached: 640);
            AgentSessionDiagnostics diagnostics = new(inspector: fixture.Inspector);

            JObject list = diagnostics.Invoke(arguments: new JObject { [propertyName: "action"] = "list" });
            Assert.IsTrue(condition: (bool)list[propertyName: "success"]);
            JToken role = list[propertyName: "roles"].First(token => (string)token[key: "role_id"] == SessionFixture.Role);
            Assert.AreEqual(expected: 2, actual: (int)role[key: "requests"]);
            Assert.AreEqual(expected: 1, actual: ((JArray)list[propertyName: "agents"]).Count);

            JObject get = diagnostics.Invoke(arguments: new JObject
            {
                [propertyName: "action"] = "get", [propertyName: "parts"] = new JArray(content: new object[] { "requests", "totals" })
            });
            Assert.AreEqual(expected: SessionFixture.Role, actual: (string)get[propertyName: "role_id"],
                message: "get defaults to the most recently active lead role");
            Assert.IsNull(anObject: get[propertyName: "tools"]);
            Assert.AreEqual(expected: 2, actual: (int)get[propertyName: "requests"][key: "returned"]);

            JObject stats = diagnostics.Invoke(arguments: new JObject { [propertyName: "action"] = "stats" });
            JArray columns = (JArray)stats[propertyName: "columns"];
            JArray rows = (JArray)stats[propertyName: "rows"];
            Assert.AreEqual(expected: 2, actual: rows.Count);
            Assert.AreEqual(expected: columns.Count, actual: ((JArray)rows[index: 1]).Count);
            int cached = columns.ToList().FindIndex(match: token => (string)token == "cached");
            int hit = columns.ToList().FindIndex(match: token => (string)token == "hit");
            Assert.AreEqual(expected: "640", actual: (string)rows[index: 1][key: cached]);
            Assert.AreEqual(expected: "67%", actual: (string)rows[index: 1][key: hit]);
            StringAssert.Contains(expected: "request 2 vs request 1: differs at byte",
                actual: (string)stats[propertyName: "misses"][key: 0]);
            Assert.AreEqual(expected: 1, actual: ((JArray)stats[propertyName: "totals"]).Count);

            JObject text = diagnostics.Invoke(arguments: new JObject
                { [propertyName: "action"] = "stats", [propertyName: "format"] = "text" });
            StringAssert.StartsWith(expected: "seq  role", actual: (string)text[propertyName: "table"]);

            JObject unknown = diagnostics.Invoke(arguments: new JObject { [propertyName: "action"] = "delete" });
            Assert.IsFalse(condition: (bool)unknown[propertyName: "success"]);
        }

        [Test]
        public void Diagnostics_FollowThePrivacySwitch_OffOnOff()
        {
            SessionFixture fixture = new();
            fixture.Send(trace: "t1", system: "VISIBLE-SYSTEM", user: "VISIBLE-USER", prompt: 10, cached: 0);
            bool allowed = false;
            AgentSessionDiagnostics diagnostics = new(inspector: fixture.Inspector) { ContentAllowed = () => allowed };
            JObject get = new() { [propertyName: "action"] = "get" };

            JObject hidden = diagnostics.Invoke(arguments: get);
            StringAssert.DoesNotContain(expected: "VISIBLE", actual: hidden.ToString(formatting: Formatting.None));
            Assert.AreEqual(expected: "sizes_only", actual: (string)hidden[propertyName: "content"]);
            Assert.IsNotNull(anObject: hidden[propertyName: "content_note"]);

            allowed = true;
            StringAssert.Contains(expected: "VISIBLE-SYSTEM",
                actual: diagnostics.Invoke(arguments: get).ToString(formatting: Formatting.None));

            allowed = false;
            StringAssert.DoesNotContain(expected: "VISIBLE",
                actual: diagnostics.Invoke(arguments: get).ToString(formatting: Formatting.None));

            diagnostics.IncludeContent = true;
            StringAssert.Contains(expected: "VISIBLE-USER",
                actual: diagnostics.Invoke(arguments: get).ToString(formatting: Formatting.None),
                message: "an explicit override wins over the followed setting");
            StringAssert.DoesNotContain(expected: "VISIBLE",
                actual: diagnostics.Invoke(arguments: new JObject
                        { [propertyName: "action"] = "get", [propertyName: "content"] = false })
                    .ToString(formatting: Formatting.None), message: "a caller may always ask for sizes only");
        }

        [Test]
        public void Diagnostics_BoundTheirOutput()
        {
            SessionFixture fixture = new();
            for (int i = 0; i < 40; i++)
                fixture.Memory.AppendChatMessage(roleId: SessionFixture.Role, role: "user",
                    content: "long message " + i + " " + new string(c: 'y', count: 2000));
            AgentSessionDiagnostics diagnostics = new(inspector: fixture.Inspector) { MaxOutputChars = 12000 };

            JObject get = diagnostics.Invoke(arguments: new JObject
            {
                [propertyName: "action"] = "get", [propertyName: "role"] = SessionFixture.Role,
                [propertyName: "full"] = true, [propertyName: "history_limit"] = 200
            });

            Assert.LessOrEqual(arg1: get.ToString(formatting: Formatting.None).Length, arg2: 12000,
                message: get.ToString(formatting: Formatting.None));
            Assert.IsTrue(condition: get.Value<bool?>(key: "truncated") == true,
                message: get.ToString(formatting: Formatting.None));
            Assert.IsTrue(condition: (bool)get[propertyName: "success"]);
        }

        private static List<string> Names(JToken token)
        {
            return ((JObject)token).Properties().Select(property => property.Name).ToList();
        }

        private sealed class FixedReports : IAgentContextReportSource
        {
            private readonly AgentSessionContextReportSnapshot _report;

            public FixedReports(AgentSessionContextReportSnapshot report)
            {
                _report = report;
            }

            public bool TryGetReport(string roleId, out AgentSessionContextReportSnapshot report)
            {
                report = _report;
                return true;
            }
        }

        /// <summary>An inspector over a small composed role and a journal filled the way the HTTP client fills it.</summary>
        private sealed class SessionFixture
        {
            public const string Role = "SessionLead";
            public const string ApiKey = "sk-fixturekeyneverrecorded01";

            public const string Schema =
                "{\"type\":\"object\",\"properties\":{\"side\":{\"type\":\"string\",\"description\":\"north or south\"}}}";

            public SessionFixture()
            {
                Policy.ConfigureChatHistory(roleId: Role, enabled: true, tokens: 0, persist: false);
                Policy.DisableMemoryTool(roleId: Role);
                Policy.SetToolsForRole(roleId: Role, tools: new ILlmTool[]
                {
                    new SchemaTool()
                });
                Policy.AddSkillForRole(roleId: Role, skill: new SkillSet(name: "Walls",
                    description: "How walls are built.", instructions: "Lay stone in rows."));
                AiPromptComposer composer = new(systemPrompts: new Prompts(), userTemplates: new NoTemplates(),
                    luaScriptVersions: null, memoryPolicy: Policy, settings: Settings);
                Inspector = new AgentSessionInspector(promptComposer: composer, systemPrompts: new Prompts(),
                    memoryStore: Memory, summaryStore: null, memoryPolicy: Policy, settings: Settings)
                {
                    RequestJournal = Journal,
                    ToolJobs = Jobs
                };
            }

            public string SystemPrompt => "You lead the build.\nRule one.\nRule two.";

            public AgentMemoryPolicy Policy { get; } = new();

            public InMemoryAgentMemoryStore Memory { get; } = new();

            public CoreAISettingsOptions Settings { get; } = new();

            public AgentRequestJournal Journal { get; } = new();

            public ToolJobRegistry Jobs { get; } = new();

            public AgentSessionInspector Inspector { get; }

            /// <summary>Records one request as <c>MeaiOpenAiChatClient</c> does: begin, send a body, usage, end.</summary>
            public void Send(string trace, string system, string user, int prompt, int cached, string roleId = Role,
                AgentSessionMember member = null)
            {
                AgentRequestJournalScope scope = new(journal: Journal, roleId: roleId,
                    member: member ?? new AgentSessionMember(sessionKey: "actor/" + Role), traceId: trace,
                    endpointId: "local", model: "fixture-model", effortRequested: "low");
                AgentRequestRecorder recorder = scope.Begin(streaming: false, effortResolved: "low",
                    contentAllowed: true, partsOfBody: body => LlmChatMessageAssembly.PartsOfWireBody(bodyJson: body));
                JObject body = new()
                {
                    [propertyName: "model"] = "fixture-model",
                    [propertyName: "messages"] = new JArray
                    {
                        new JObject { [propertyName: "role"] = "system", [propertyName: "content"] = system },
                        new JObject { [propertyName: "role"] = "user", [propertyName: "content"] = user }
                    },
                    [propertyName: "reasoning_effort"] = "low"
                };
                recorder.Sending(apiSurface: "chat_completions", bodyJson: body.ToString(formatting: Formatting.None),
                    effortSent: "reasoning_effort=low", streaming: false);
                recorder.MarkFirstEvent();
                recorder.RecordUsage(usage: new MEAI.UsageDetails
                {
                    InputTokenCount = prompt,
                    OutputTokenCount = 20,
                    AdditionalCounts = new MEAI.AdditionalPropertiesDictionary<long>
                    {
                        [key: "prompt_tokens_details.cached_tokens"] = cached
                    }
                });
                recorder.Complete();
            }

            private sealed class Prompts : IAgentSystemPromptProvider
            {
                public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
                {
                    systemPrompt = "You lead the build.";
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

            private sealed class SchemaTool : ILlmTool
            {
                public string Name => "inspect_wall";

                public string Description => "Reads one wall.";

                public string ParametersSchema => Schema;

                public bool AllowDuplicates => false;
            }
        }
    }
}
#endif
