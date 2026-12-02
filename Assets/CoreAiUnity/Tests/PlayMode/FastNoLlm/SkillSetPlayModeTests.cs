using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Play Mode tests for <see cref="SkillSet"/> — self-service skill pattern.
    /// Exercises the full pipeline: AgentBuilder → ApplyToPolicy → AiOrchestrator.RunTaskAsync.
    /// Validates: catalog injection, read_skill tool registration, all skill tools available.
    /// </summary>
    public sealed class SkillSetPlayModeTests
    {
        // Captures the LlmCompletionRequest sent to the LLM
        private sealed class CaptureLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }
            public int CompleteCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                System.Threading.CancellationToken ct = default)
            {
                LastRequest = request;
                CompleteCount++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class Sink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand c)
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

        private sealed class PromptSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "";
                return true;
            }
        }

        private sealed class PromptUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string t)
            {
                t = "{hint}";
                return true;
            }
        }

        private sealed class StubMem : IAgentMemoryStore
        {
            public bool TryLoad(string roleId, out AgentMemoryState s)
            {
                s = null;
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

            public void AppendChatMessage(string roleId, string role, string content, bool persist = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int max = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 0;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 8192;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int MaxToolCallRetries => 1;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => false;
        }

        private static DelegateLlmTool MakeTool(string name)
        {
            return new DelegateLlmTool(name: name, description: $"Test tool: {name}", action: new Action(() => { }));
        }

        private AiOrchestrator BuildOrch(string roleId, CaptureLlmClient llm,
            AgentMemoryPolicy policy, StubSettings settings, StubMem mem)
        {
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: llm,
                commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new PromptSys(), userTemplates: new PromptUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: mem,
                memoryPolicy: policy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "skill-catalog-playmode-test"));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Self-Service: catalog + read_skill + all tools available
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Self-service: system prompt contains catalog (name + description) but NOT full instructions.
        /// read_skill tool is registered. All skill tools are available.
        /// </summary>
        [UnityTest]
        public IEnumerator SelfService_SystemPromptContainsCatalog_NotFullInstructions()
        {
            SkillSet quizSkill = new(name: "Quiz",
                description: "Generate quiz questions and verify answers",
                instructions: "Detailed: call spawn_quiz with topic and difficulty. Then check_answer.",
                MakeTool(name: "spawn_quiz"), MakeTool(name: "check_answer"));
            SkillSet lessonSkill = new(name: "Lesson",
                description: "Explain topics step by step",
                instructions: "Detailed: call advance_lesson when done. Use show_example for code.",
                MakeTool(name: "advance_lesson"), MakeTool(name: "show_example"));

            const string roleId = "pm_selfservice_catalog";
            AgentConfig config = new AgentBuilder(roleId: roleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSystemPrompt(prompt: "You are a teacher.")
                .WithSkill(skill: quizSkill)
                .WithSkill(skill: lessonSkill)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            StubSettings settings = new();
            CaptureLlmClient llm = new();
            StubMem mem = new();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);
            AiOrchestrator orch = BuildOrch(roleId: roleId, llm: llm, policy: policy, settings: settings, mem: mem);

            // Act: no AllowedToolNames — model sees everything + catalog
            Task t = orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = roleId,
                Hint = "quiz me on variables"
            });
            yield return PlayModeTestAwait.WaitTask(task: t, timeoutSeconds: 10f,
                operationName: "self-service catalog");

            // Assert: catalog in prompt
            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "Available Skills"),
                message: "Catalog header should be in system prompt.");
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "Quiz"),
                message: "Quiz should appear in catalog.");
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "Lesson"),
                message: "Lesson should appear in catalog.");
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "read_skill"),
                message: "Catalog should mention read_skill.");

            // Assert: full instructions NOT in prompt
            Assert.That(actual: llm.LastRequest.SystemPrompt,
                expression: Does.Not.Contain(expected: "Detailed: call spawn_quiz"),
                message: "Full quiz instructions should NOT be in system prompt.");
            Assert.That(actual: llm.LastRequest.SystemPrompt,
                expression: Does.Not.Contain(expected: "Detailed: call advance_lesson"),
                message: "Full lesson instructions should NOT be in system prompt.");

            // Assert: descriptions ARE in prompt
            Assert.That(actual: llm.LastRequest.SystemPrompt,
                expression: Does.Contain(expected: "Generate quiz questions"),
                message: "Quiz description should be in catalog.");
            Assert.That(actual: llm.LastRequest.SystemPrompt,
                expression: Does.Contain(expected: "Explain topics step by step"),
                message: "Lesson description should be in catalog.");
        }

        /// <summary>
        /// Self-service: only meta-tools (read_skill + call_skill_tool) are registered.
        /// Individual skill tools are NOT in the tool list — they go through call_skill_tool proxy.
        /// </summary>
        [UnityTest]
        public IEnumerator SelfService_OnlyMetaTools_NotSkillToolsDirectly()
        {
            SkillSet a = new(name: "SkillA", description: "Skill A desc", instructions: "A instructions.",
                MakeTool(name: "tool_a1"), MakeTool(name: "tool_a2"));
            SkillSet b = new(name: "SkillB", description: "Skill B desc", instructions: "B instructions.",
                MakeTool(name: "tool_b1"));

            const string roleId = "pm_selfservice_tools";
            AgentConfig config = new AgentBuilder(roleId: roleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSkills(a, b)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            StubSettings settings = new();
            CaptureLlmClient llm = new();
            StubMem mem = new();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);
            AiOrchestrator orch = BuildOrch(roleId: roleId, llm: llm, policy: policy, settings: settings, mem: mem);

            Task t = orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = roleId,
                Hint = "test"
            });
            yield return PlayModeTestAwait.WaitTask(task: t, timeoutSeconds: 10f,
                operationName: "self-service meta tools only");

            // Assert: ONLY meta-tools, not individual skill tools
            Assert.IsNotNull(anObject: llm.LastRequest?.Tools);
            HashSet<string> names = new();
            foreach (ILlmTool tool in llm.LastRequest.Tools) names.Add(item: tool.Name);

            Assert.IsTrue(condition: names.Contains(item: "read_skill"),
                message: "read_skill meta-tool should be registered.");
            Assert.IsTrue(condition: names.Contains(item: "call_skill_tool"),
                message: "call_skill_tool proxy should be registered.");
            Assert.AreEqual(expected: 2, actual: names.Count,
                message: "Only 2 meta-tools should be sent to the model.");

            // Skill tools should NOT be in the tool list
            Assert.IsFalse(condition: names.Contains(item: "tool_a1"),
                message: "Skill tool_a1 should NOT be sent directly.");
            Assert.IsFalse(condition: names.Contains(item: "tool_a2"),
                message: "Skill tool_a2 should NOT be sent directly.");
            Assert.IsFalse(condition: names.Contains(item: "tool_b1"),
                message: "Skill tool_b1 should NOT be sent directly.");
        }

        /// <summary>
        /// System prompt should reference call_skill_tool in the catalog.
        /// </summary>
        [UnityTest]
        public IEnumerator SelfService_CatalogMentionsCallSkillTool()
        {
            SkillSet quiz = new(name: "Quiz", description: "Quiz desc", instructions: "Quiz inst.",
                MakeTool(name: "spawn_quiz"));

            const string roleId = "pm_selfservice_callref";
            AgentConfig config = new AgentBuilder(roleId: roleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: quiz)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            StubSettings settings = new();
            CaptureLlmClient llm = new();
            StubMem mem = new();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);
            AiOrchestrator orch = BuildOrch(roleId: roleId, llm: llm, policy: policy, settings: settings, mem: mem);

            Task t = orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = roleId,
                Hint = "quiz me"
            });
            yield return PlayModeTestAwait.WaitTask(task: t, timeoutSeconds: 10f, operationName: "catalog references");

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "call_skill_tool"),
                message: "Catalog should mention call_skill_tool.");
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Contain(expected: "read_skill"),
                message: "Catalog should mention read_skill.");

            // Individual tool names NOT in system prompt
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Not.Contain(expected: "spawn_quiz"),
                message: "Individual tool names should NOT be in catalog.");
        }

        /// <summary>
        /// Progressive disclosure through the LIVE pipeline: a skill written across several documents
        /// must reach the model as its entry document plus an index, never as the whole blob.
        /// </summary>
        /// <remarks>
        /// WHY a Play Mode test on top of the EditMode ones: EditMode calls the tool directly, so it
        /// proves the tool's own logic. This proves the staged answer survives the real orchestrator
        /// path — policy, tool registration, invocation — which is where a wrapper could quietly
        /// re-assemble the document before the model sees it.
        /// </remarks>
        [UnityTest]
        public IEnumerator SelfService_MultiDocumentSkill_ReachesTheModelStaged()
        {
            SkillSet manual = SkillSet.FromTextParts(name: "Manual", description: "A skill written across documents",
                namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: "overview.md", value: "PM_ENTRY: read this first."),
                    new KeyValuePair<string, string>(key: "deep.md", value: "PM_DEEP: the long reference.")
                },
                MakeTool(name: "do_thing"));

            const string roleId = "pm_skill_sections";
            AgentConfig config = new AgentBuilder(roleId: roleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSystemPrompt(prompt: "You are a helper.")
                .WithSkill(skill: manual)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            StubSettings settings = new();
            CaptureLlmClient llm = new();
            StubMem mem = new();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);
            AiOrchestrator orch = BuildOrch(roleId: roleId, llm: llm, policy: policy, settings: settings, mem: mem);

            Task t = orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = roleId,
                Hint = "help me"
            });
            yield return PlayModeTestAwait.WaitTask(task: t, timeoutSeconds: 10f,
                operationName: "multi-document skill");

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Not.Contain(expected: "PM_ENTRY"),
                message: "no document body belongs in the always-resident catalog");
            Assert.That(actual: llm.LastRequest.SystemPrompt, expression: Does.Not.Contain(expected: "PM_DEEP"));

            ILlmTool readSkill = null;
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: roleId))
                if (tool != null && tool.Name == "read_skill")
                    readSkill = tool;

            Assert.IsNotNull(anObject: readSkill, message: "read_skill must be registered for a role that has skills");

            Task<object> entryCall = ((IAIFunctionLlmTool)readSkill).CreateAIFunction().InvokeAsync(
                arguments: new Microsoft.Extensions.AI.AIFunctionArguments(
                    arguments: new Dictionary<string, object> { [key: "skill_name"] = "Manual" }),
                cancellationToken: System.Threading.CancellationToken.None).AsTask();
            yield return PlayModeTestAwait.WaitTask(task: entryCall, timeoutSeconds: 10f,
                operationName: "read_skill entry");

            string entry = entryCall.Result?.ToString() ?? "";
            StringAssert.Contains(expected: "PM_ENTRY", actual: entry, message: "the entry document must arrive");
            Assert.That(actual: entry, expression: Does.Not.Contain(expected: "PM_DEEP"),
                message: "the reference document must NOT arrive with it — that is the saving");
            StringAssert.Contains(expected: "deep.md", actual: entry, message: "but its name must be in the index");

            Task<object> sectionCall = ((IAIFunctionLlmTool)readSkill).CreateAIFunction().InvokeAsync(
                arguments: new Microsoft.Extensions.AI.AIFunctionArguments(
                    arguments: new Dictionary<string, object>
                    {
                        [key: "skill_name"] = "Manual",
                        [key: "section"] = "deep.md"
                    }),
                cancellationToken: System.Threading.CancellationToken.None).AsTask();
            yield return PlayModeTestAwait.WaitTask(task: sectionCall, timeoutSeconds: 10f,
                operationName: "read_skill section");

            string section = sectionCall.Result?.ToString() ?? "";
            StringAssert.Contains(expected: "PM_DEEP", actual: section,
                message: "asking for the section must deliver it");
            Assert.That(actual: section, expression: Does.Not.Contain(expected: "PM_ENTRY"),
                message: "and must not re-send the entry document");
        }
    }
}
