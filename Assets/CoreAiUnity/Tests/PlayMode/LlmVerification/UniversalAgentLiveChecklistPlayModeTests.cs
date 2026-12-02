#if COREAI_LLM && !UNITY_WEBGL
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Composition;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The universal agent's live checklist against one OpenAI-compatible endpoint (COREAI_TEST_BASE_URL and
    /// COREAI_TEST_MODEL, no key needed for a LAN server; or a configured CoreAISettingsAsset): a plain question, a small
    /// Lua build, a skill read, a delegated task the lead answers at once, and a background job. Each case prints one
    /// row: pass or fail, the tool calls, the tokens and the time; the fixture fails when a case fails. It runs the
    /// production Agent (prompt, Lua runtime, Rbx world, skills) through <see cref="AgentLiveHarness"/>.
    /// </summary>
    [Explicit("Live LLM required: configure COREAI_TEST_BASE_URL / COREAI_TEST_MODEL (or CoreAISettingsAsset).")]
    [Category("LiveLlm")]
    [Timeout(TestTimeoutMs)]
    public sealed class UniversalAgentLiveChecklistPlayModeTests
    {
        private const int TestTimeoutMs = 1_800_000;
        private const float TurnSeconds = 300f;

        private LiveTestRequestScope _requests;
        private PlayModeProductionLikeLlmHandle _handle;
        private AgentLiveHarness.Setup _setup;

        private sealed class Row
        {
            public string Case;
            public bool Pass;
            public string Tools = "";
            public int Tokens;
            public double Seconds;
            public string Note = "";
        }

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _requests = new LiveTestRequestScope(TestTimeoutMs);
            yield break;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            _setup?.Dispose();
            _setup = null;
            _handle?.Dispose();
            _handle = null;
            LogAssert.ignoreFailingMessages = false;
        }

        [UnityTest]
        [Timeout(TestTimeoutMs)]
        public IEnumerator UniversalAgent_PassesTheLiveChecklist()
        {
            // WHY in the body: [UnitySetUp] runs in another LogAssert scope (a mod's expected error logs).
            LogAssert.ignoreFailingMessages = true;
            if (!PlayModeProductionLikeLlmFactory.TryCreate(null, 0.2f, 600,
                    out PlayModeProductionLikeLlmHandle handle, out string ignore))
                Assert.Ignore(ignore);

            _handle = handle;
            if (handle.ResolvedBackend == PlayModeProductionLikeLlmBackend.LlmUnity)
                yield return PlayModeProductionLikeLlmFactory.EnsureLlmUnityModelReady(handle);

            _setup = AgentLiveHarness.Build(handle);
            List<Row> rows = new();

            yield return Turn(rows: rows, label: "plain question", text: "What is 7 times 6? Answer with the number.",
                check: (result, tools) => (result.Content ?? "").Contains("42") && tools.Count == 0,
                expectation: "answers 42 with no tool call");

            yield return Turn(rows: rows, label: "small Lua build",
                text: "Build one red anchored Part named LiveBrick at position (0, 5, 0) in the workspace.",
                check: (_, tools) => tools.Any(t => t.Success && (t.Name == "execute_lua" || t.Name == "manage_mods")),
                expectation: "a successful execute_lua or manage_mods call");

            yield return Turn(rows: rows, label: "skill read",
                text: "Before you answer, read the docs: how does a mod run code every second? Reply in one sentence.",
                check: (_, tools) => tools.Any(t => t.Name == "read_skill"),
                expectation: "calls read_skill");

            yield return Delegated(rows: rows);
            yield return BackgroundJob(rows: rows);

            StringBuilder table = new();
            table.AppendLine("| Case | Result | Tool calls | Tokens | Seconds | Note |");
            table.AppendLine("|---|---|---|---|---|---|");
            foreach (Row row in rows)
                table.AppendLine(
                    $"| {row.Case} | {(row.Pass ? "pass" : "FAIL")} | {row.Tools} | {row.Tokens} | {row.Seconds:0.0} | {row.Note} |");
            TestContext.WriteLine($"Universal agent live checklist, backend {handle.ResolvedBackend}:\n{table}");
            Assert.IsTrue(rows.All(row => row.Pass), table.ToString());
        }

        private IEnumerator Turn(List<Row> rows, string label, string text,
            Func<LlmCompletionResult, IReadOnlyList<LlmToolCallTrace>, bool> check, string expectation)
        {
            Stopwatch watch = Stopwatch.StartNew();
            CancellationTokenSource cts = _requests.CreateCancellation();
            Task<LlmCompletionResult> task = _requests.Track(_setup.Orchestrator.RunTaskResultAsync(new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent, Hint = text, SourceTag = "Chat",
                ActorContext = _setup.ActorContext, CancellationScope = _setup.ActorContext.SessionId
            }, cts.Token));
            yield return PlayModeTestAwait.WaitTask(task, _requests.Cap(TurnSeconds), label, cts);

            LlmCompletionResult result = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            IReadOnlyList<LlmToolCallTrace> tools = result?.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>();
            rows.Add(new Row
            {
                Case = label,
                Pass = result != null && result.Ok && check(result, tools),
                Tools = Describe(tools),
                Tokens = (result?.PromptTokens ?? 0) + (result?.CompletionTokens ?? 0),
                Seconds = watch.Elapsed.TotalSeconds,
                Note = result == null ? "no result" : result.Ok ? expectation : result.Error
            });
        }

        private IEnumerator Delegated(List<Row> rows)
        {
            SubAgentRegistry registry = new();
            registry.Register(new SubAgentDefinition(id: CoreAiDefaultSubAgents.AgentId,
                roleId: BuiltInAgentRoleIds.Agent,
                description: CoreAiDefaultSubAgents.CreateAgentSpec().Description,
                allowedToolNames: new[] { "execute_lua", "manage_mods", "read_skill" },
                instructions: CoreAiDefaultSubAgents.WorkerInstructions));
            OrchestratorSession session = new(conversationId: "live-checklist",
                options: new OrchestratorModeOptions { Enabled = true }, registry: registry,
                subAgentRunner: _setup.Orchestrator);
            AiTaskRequest lead = session.CreateTeamLeadRequest(hostRequest: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent, SourceTag = "Chat", ActorContext = _setup.ActorContext,
                CancellationScope = _setup.ActorContext.SessionId,
                Hint = "Write a mod named Lighthouse whose Part blinks between yellow and black every second, " +
                       "and keep talking with me while it is being written."
            });

            Stopwatch watch = Stopwatch.StartNew();
            CancellationTokenSource cts = _requests.CreateCancellation();
            Task<LlmCompletionResult> task = _requests.Track(_setup.Orchestrator.RunTaskResultAsync(lead, cts.Token));
            yield return PlayModeTestAwait.WaitTask(task, _requests.Cap(TurnSeconds), "delegated lead turn", cts);
            double leadSeconds = watch.Elapsed.TotalSeconds;
            LlmCompletionResult result = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            IReadOnlyList<LlmToolCallTrace> tools = result?.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>();
            bool started = tools.Any(t => t.Name == SubAgentTeamToolNames.Start && t.Success);
            bool answeredWhileItWorks = started && session.Team.Snapshot().Any(member =>
                member.State == SubAgentMemberState.Working || member.State == SubAgentMemberState.Queued);

            while (started && watch.Elapsed.TotalSeconds < TurnSeconds &&
                   session.Team.Snapshot().Any(member =>
                       member.State == SubAgentMemberState.Working || member.State == SubAgentMemberState.Queued))
                yield return null;

            SubAgentMemberSnapshot copy = session.Team.Snapshot().FirstOrDefault();
            rows.Add(new Row
            {
                Case = "delegated task, lead answers at once",
                Pass = result != null && result.Ok && answeredWhileItWorks &&
                       copy != null && copy.State == SubAgentMemberState.Finished,
                Tools = Describe(tools) + (copy == null ? "" : $"; {copy.Name}: {copy.ToolCalls} calls"),
                Tokens = (result?.PromptTokens ?? 0) + (result?.CompletionTokens ?? 0),
                Seconds = watch.Elapsed.TotalSeconds,
                Note = $"lead answered in {leadSeconds:0.0}s; copy {copy?.State.ToString() ?? "never started"}"
            });
            session.Team.StopAll();
        }

        private IEnumerator BackgroundJob(List<Row> rows)
        {
            ToolJobRegistry jobs = new();
            _setup.Orchestrator.ToolJobs = jobs;
            List<ToolJobSnapshot> changes = new();
            jobs.Changed += snapshot => changes.Add(snapshot);
            _setup.Policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: new WaitLlmTool());
            _setup.Policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: new JobsLlmTool());

            Stopwatch watch = Stopwatch.StartNew();
            yield return Turn(rows: rows, label: "background job",
                text: "Set a background reminder that fires in 5 seconds, then tell me right away that it is set.",
                check: (_, tools) => tools.Any(t => t.Name == "wait" && t.Success),
                expectation: "starts a background wait and answers before it fires");

            while (watch.Elapsed.TotalSeconds < 30 && !changes.Any(c => c.State == ToolJobState.Succeeded))
                yield return null;
            Row row = rows[rows.Count - 1];
            bool finished = changes.Any(c => c.State == ToolJobState.Succeeded);
            row.Pass &= changes.Count > 0 && finished;
            row.Note += finished ? "; the job finished after the answer" : "; no finished job seen";
        }

        private static string Describe(IReadOnlyList<LlmToolCallTrace> tools)
        {
            return tools.Count == 0
                ? "none"
                : tools.Count + ": " + string.Join(", ", tools.Select(t => t.Name + (t.Success ? "" : "(failed)")));
        }
    }
}
#endif
