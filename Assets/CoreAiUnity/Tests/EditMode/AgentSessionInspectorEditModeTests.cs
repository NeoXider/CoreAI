using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Diagnostics;
using CoreAI.Editor.Diagnostics;
using CoreAI.Infrastructure.Prompts;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class AgentSessionInspectorEditModeTests
    {
        [Test]
        public void InspectSerializedInputs_BuildsEditModeSnapshot_ReadOnly()
        {
            CoreAISettingsOptions settings = new()
            {
                ContextWindowTokens = 8192,
                UniversalSystemPromptPrefix = "Universal prefix.",
                ToolContractAdditionalInstructions = "Use tools carefully.",
                EnableConversationHistorySummarization = true
            };

            AgentPromptsDefinition prompts = new();
            prompts.CustomAgents.Add(item: new AgentPromptEntryDefinition
            {
                RoleId = "Teacher",
                SystemPrompt = "Base teacher prompt.",
                UserPromptTemplate = "Teach {hint}.",
                OverrideUniversalPrefix = false
            });

            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 4096, persist: true,
                maxChatHistoryMessages: 12);
            policy.SetMaxOutputTokens(roleId: "Teacher", maxOutputTokens: 512);
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: "Additional teacher prompt.");

            ReadOnlyMemoryStore memoryStore = new(memory: "Remember the student likes examples.");

            AgentSessionSnapshot snapshot = AgentSessionInspector.InspectSerializedInputs(
                roleId: "Teacher",
                settings: settings,
                promptsDefinition: prompts,
                memoryPolicy: policy,
                memoryStore: memoryStore);

            Assert.AreEqual(expected: "edit-mode (serialized scene)", actual: snapshot.SnapshotSource);
            Assert.AreEqual(expected: "Teacher", actual: snapshot.RoleId);
            Assert.IsTrue(condition: snapshot.RoleIsExplicitlyConfigured);
            Assert.AreEqual(expected: "Universal prefix.", actual: snapshot.UniversalSystemPromptPrefix);
            Assert.AreEqual(expected: "Base teacher prompt.", actual: snapshot.BaseSystemPrompt);
            Assert.AreEqual(expected: "Additional teacher prompt.", actual: snapshot.AdditionalSystemPrompt);
            StringAssert.Contains(expected: "Universal prefix.", actual: snapshot.ResolvedSystemPrompt);
            StringAssert.Contains(expected: "Base teacher prompt.", actual: snapshot.ResolvedSystemPrompt);
            StringAssert.Contains(expected: "Additional teacher prompt.", actual: snapshot.ResolvedSystemPrompt);
            StringAssert.Contains(expected: "Remember the student likes examples.", actual: snapshot.MemoryText);

            Assert.IsTrue(condition: snapshot.RoleConfig.WithChatHistory);
            Assert.IsTrue(condition: snapshot.RoleConfig.PersistChatHistory);
            Assert.AreEqual(expected: 4096, actual: snapshot.RoleConfig.ContextTokens);
            Assert.AreEqual(expected: 12, actual: snapshot.RoleConfig.MaxChatHistoryMessages);
            Assert.AreEqual(expected: 512, actual: snapshot.RoleConfig.MaxOutputTokens);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full,
                actual: snapshot.RoleConfig.ToolResultMemory);
            Assert.AreEqual(expected: 4096, actual: snapshot.Budget.ContextWindowTokens);
            Assert.AreEqual(expected: 512, actual: snapshot.Budget.ReservedForCompletionTokens);
            Assert.Greater(arg1: snapshot.Budget.EstimatedSystemTokens, arg2: 0);
            Assert.Greater(arg1: snapshot.Budget.HistoryTokenBudget, arg2: 0);

            Assert.AreEqual(expected: AgentSessionSnapshot.UnavailableInEditMode,
                actual: snapshot.ResolvedSystemPromptWithRuntimeContext);
            Assert.AreEqual(expected: AgentSessionSnapshot.UnavailableInEditMode,
                actual: snapshot.UserPayloadEstimate);
            Assert.AreEqual(expected: 1, actual: snapshot.EstimatedRequestChatHistory.Count);
            Assert.AreEqual(expected: AgentSessionSnapshot.UnavailableInEditMode,
                actual: snapshot.EstimatedRequestChatHistory[index: 0].Content);

            StringAssert.Contains(expected: "Source: edit-mode (serialized scene)", actual: snapshot.ToStatsText());
            StringAssert.Contains(expected: AgentSessionSnapshot.UnavailableInEditMode,
                actual: snapshot.ToSessionText());
        }

        [Test]
        public void SerializeSnapshotToJson_ExportsValidIndentedJsonWithKnownField()
        {
            AgentSessionSnapshot snapshot = new()
            {
                SnapshotSource = "test",
                RoleId = "Teacher",
                RoleIsExplicitlyConfigured = true,
                UniversalSystemPromptPrefix = "Universal prefix.",
                BaseSystemPrompt = "Base teacher prompt.",
                AdditionalSystemPrompt = "Additional teacher prompt.",
                ResolvedSystemPrompt = "Resolved teacher prompt.",
                MemoryText = "Remember the student likes examples.",
                ConversationSummary = "Prior lesson summary.",
                RoleConfig = new AgentSessionRoleConfigSnapshot
                {
                    UseMemoryTool = true,
                    DefaultAction = MemoryToolAction.Append,
                    AllowDuplicateToolCalls = null,
                    WithChatHistory = true,
                    PersistChatHistory = true,
                    ContextTokens = 4096,
                    MaxChatHistoryMessages = 12,
                    MaxOutputTokens = 512,
                    ToolResultMemory = ToolResultMemoryPolicy.CompactSummary,
                    Temperature = 0.1f,
                    UseLlmContextCompaction = true
                },
                Budget = new AgentSessionBudgetSnapshot
                {
                    ContextWindowTokens = 4096,
                    ReservedForCompletionTokens = 512,
                    EstimatedSystemTokens = 128,
                    EstimatedUserTokens = 16
                }
            };
            snapshot.Tools.Add(item: new AgentSessionToolSnapshot
            {
                Name = "memory",
                Description = "Memory tool",
                ParametersSchema = "{}",
                AllowDuplicates = false
            });
            snapshot.ChatHistory.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "user",
                Content = "Can you explain loops?",
                Timestamp = 123
            });

            string json = AgentSessionInspectorWindow.SerializeSnapshotToJson(snapshot: snapshot);
            JObject parsed = JObject.Parse(json: json);

            Assert.IsNotEmpty(aString: json);
            StringAssert.Contains(expected: "\n  \"RoleId\"", actual: json);
            Assert.AreEqual(expected: "Teacher", actual: parsed.Value<string>(key: "RoleId"));
            Assert.AreEqual(expected: "Append",
                actual: parsed[propertyName: "RoleConfig"]?.Value<string>(key: "DefaultAction"));
        }

        [Test]
        public void SnapshotTextViews_SplitSystemAndHistory()
        {
            AgentSessionSnapshot snapshot = new()
            {
                SnapshotSource = "test",
                RoleId = "Teacher",
                RoleIsExplicitlyConfigured = true,
                ResolvedSystemPrompt = "Resolved teacher prompt.",
                ResolvedSystemPromptFinalEstimate = "Resolved teacher prompt with tool contract.",
                RoleConfig = new AgentSessionRoleConfigSnapshot(),
                Budget = new AgentSessionBudgetSnapshot()
            };
            snapshot.ChatHistory.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "user",
                Content = "Can you explain loops?",
                Timestamp = 123
            });
            snapshot.EstimatedRequestChatHistory.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "system",
                Content = "## Memory\nStudent likes examples.",
                Timestamp = 0
            });
            snapshot.EstimatedRequestChatHistory.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "assistant",
                Content = "Loops repeat a block.",
                Timestamp = 124
            });

            string systemText = snapshot.ToSystemPromptText();
            string historyText = snapshot.ToHistoryText();

            StringAssert.Contains(expected: "Resolved teacher prompt.", actual: systemText);
            StringAssert.DoesNotContain(expected: "Can you explain loops?", actual: systemText);

            StringAssert.Contains(expected: "Can you explain loops?", actual: historyText);
            StringAssert.Contains(expected: "Loops repeat a block.", actual: historyText);
            StringAssert.DoesNotContain(expected: "Resolved teacher prompt.", actual: historyText);
            StringAssert.DoesNotContain(expected: "Student likes examples.", actual: historyText);
        }

        [Test]
        public void LiveKnownRoleIds_IncludeManifestPromptRoles()
        {
            CoreAISettingsOptions settings = new()
            {
                UniversalSystemPromptPrefix = "Universal prefix."
            };
            AgentPromptsDefinition prompts = new();
            prompts.CustomAgents.Add(item: new AgentPromptEntryDefinition
            {
                RoleId = "Teacher",
                SystemPrompt = "Teacher prompt."
            });

            IAgentSystemPromptProvider systemProvider = new ChainedAgentSystemPromptProvider(
                chain: new IAgentSystemPromptProvider[]
                {
                    new ManifestAgentSystemPromptProvider(definition: prompts),
                    new BuiltInDefaultAgentSystemPromptProvider()
                });
            AgentMemoryPolicy policy = new();
            AgentSessionInspector inspector = new(
                promptComposer: new AiPromptComposer(
                    systemPrompts: systemProvider,
                    userTemplates: new NoAgentUserPromptTemplateProvider(),
                    luaScriptVersions: new NullLuaScriptVersionStore(),
                    dataOverlayVersions: null,
                    memoryPolicy: policy,
                    settings: settings),
                systemPrompts: systemProvider,
                memoryStore: null,
                summaryStore: null,
                memoryPolicy: policy,
                settings: settings);

            CollectionAssert.Contains(collection: inspector.GetKnownRoleIds(), actual: "Teacher");
        }

        [Test]
        public void InspectorCandidateScore_PrefersRicherProjectScope()
        {
            AgentSessionInspector coreInspector = CreateInspectorWithPromptRole(roleId: null);
            AgentSessionInspector gameInspector = CreateInspectorWithPromptRole(roleId: "Teacher");

            int coreScore = InvokeCandidateScore(inspector: coreInspector, scopeDepth: 2);
            int gameScore = InvokeCandidateScore(inspector: gameInspector, scopeDepth: 3);
            int deeperCoreScore = InvokeCandidateScore(inspector: coreInspector, scopeDepth: 3);

            Assert.Greater(arg1: gameScore, arg2: coreScore);
            Assert.Greater(arg1: deeperCoreScore, arg2: coreScore);
        }

        [Test]
        public void Inspect_PassesRequestScopedFieldsToRuntimeContextProvider()
        {
            CapturingRuntimeContextProvider provider = new();
            AgentMemoryPolicy policy = new();
            policy.SetRuntimeContextProvider(roleId: "Teacher", provider: provider);

            AiPromptComposer composer;
            AgentSessionInspector inspector = CreateInspector(policy: policy, composer: out composer);

            ActorContext actor = CreateActorContext(actorId: "teacher-actor", sessionId: "teacher-session");
            AiTaskRequest request = new()
            {
                RoleId = "Teacher",
                RoutingProfileId = "school-local",
                SystemPrompt = "Request-scoped teacher prompt.",
                RequestSystemInstructions = "Teacher runtime context captured.",
                Hint = "Explain loops.",
                ActorContext = actor,
                MaxToolCallRoundtrips = 3,
                AllowTextShapedToolCallsOnNativeEndpoint = true
            };

            AgentSessionSnapshot snapshot = inspector.Inspect(roleId: "Teacher", request: request);

            Assert.IsTrue(condition: provider.WasCalled,
                message: "The role runtime-context provider must run during inspection.");
            Assert.AreEqual(expected: "teacher-session", actual: provider.SessionId);
            Assert.AreEqual(expected: "school-local", actual: provider.RoutingProfileId);
            Assert.AreEqual(expected: "Request-scoped teacher prompt.", actual: provider.SystemPrompt);
            Assert.AreEqual(expected: "Teacher runtime context captured.", actual: provider.RequestSystemInstructions);
            Assert.AreEqual(expected: 3, actual: provider.MaxToolCallRoundtrips);
            Assert.AreEqual(expected: true, actual: provider.AllowTextShapedToolCallsOnNativeEndpoint);
            Assert.AreEqual(expected: "Teacher", actual: snapshot.RoleId);
        }

        [Test]
        public void Inspect_ResolvedSystemPrompt_MatchesRequestScopedSystemPromptOverride()
        {
            AgentMemoryPolicy policy = new();
            AiPromptComposer composer;
            AgentSessionInspector inspector = CreateInspector(policy: policy, composer: out composer);

            AiTaskRequest request = new()
            {
                RoleId = "Teacher",
                SystemPrompt = "Request-scoped teacher prompt."
            };

            AgentSessionSnapshot snapshot = inspector.Inspect(roleId: "Teacher", request: request);

            Assert.AreEqual(
                expected: composer.GetSystemPrompt(roleId: "Teacher", overrideBasePrompt: request.SystemPrompt),
                actual: snapshot.ResolvedSystemPrompt);
            StringAssert.Contains(expected: "Request-scoped teacher prompt.", actual: snapshot.ResolvedSystemPrompt);
            StringAssert.DoesNotContain(expected: "Base teacher prompt.", actual: snapshot.ResolvedSystemPrompt);
        }

        [Test]
        public void AiTaskRequestClone_CopiesEveryPublicSettableProperty()
        {
            using CancellationTokenSource cts = new();

            PropertyInfo[] writable = Array.FindAll(
                array: typeof(AiTaskRequest).GetProperties(bindingAttr: BindingFlags.Public | BindingFlags.Instance),
                static property => property.CanWrite && property.GetIndexParameters().Length == 0);

            Assert.IsNotEmpty(collection: writable,
                message: "AiTaskRequest must expose writable request-scoped properties.");

            List<string> uncopied = new();
            for (int i = 0; i < writable.Length; i++)
            {
                PropertyInfo property = writable[i];
                object probe = CreateProbeValue(property: property, index: i, cts: cts);
                AiTaskRequest source = new();
                property.SetValue(obj: source, value: probe);

                AiTaskRequest clone = source.Clone();
                object copied = property.GetValue(obj: clone);

                if (!ProbeMatches(property: property, probe: probe, copied: copied)) uncopied.Add(item: property.Name);
            }

            CollectionAssert.IsEmpty(
                collection: uncopied,
                message: "AiTaskRequest.Clone() must copy every public settable property; add the new field to it, " +
                         "or inspection and retries will silently lose it: " +
                         string.Join(separator: ", ", values: uncopied));
        }

        private static AgentSessionInspector CreateInspector(AgentMemoryPolicy policy, out AiPromptComposer composer)
        {
            CoreAISettingsOptions settings = new()
            {
                UniversalSystemPromptPrefix = "Universal prefix.",
                ContextWindowTokens = 8192
            };

            AgentPromptsDefinition prompts = new();
            prompts.CustomAgents.Add(item: new AgentPromptEntryDefinition
            {
                RoleId = "Teacher",
                SystemPrompt = "Base teacher prompt."
            });

            IAgentSystemPromptProvider systemProvider = new ChainedAgentSystemPromptProvider(
                chain: new IAgentSystemPromptProvider[]
                {
                    new ManifestAgentSystemPromptProvider(definition: prompts),
                    new BuiltInDefaultAgentSystemPromptProvider()
                });

            composer = new AiPromptComposer(
                systemPrompts: systemProvider,
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(),
                dataOverlayVersions: null,
                memoryPolicy: policy,
                settings: settings);

            return new AgentSessionInspector(
                promptComposer: composer,
                systemPrompts: systemProvider,
                memoryStore: null,
                summaryStore: null,
                memoryPolicy: policy,
                settings: settings);
        }

        private static ActorContext CreateActorContext(string actorId, string sessionId)
        {
            return new LocalActorIdentityProvider(
                    actorId: actorId,
                    sessionId: sessionId,
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: AgentMemoryScope.Empty)
                .GetActorContext(roleId: "Teacher");
        }

        private static object CreateProbeValue(PropertyInfo property, int index, CancellationTokenSource cts)
        {
            Type type = Nullable.GetUnderlyingType(nullableType: property.PropertyType) ?? property.PropertyType;
            if (type == typeof(string)) return "probe-" + property.Name;

            if (type == typeof(int)) return 4242 + index;

            if (type == typeof(ulong)) return 123456789012345UL + (ulong)index;

            if (type == typeof(float)) return 0.375f;

            if (type == typeof(LlmReasoningOptions))
                return new LlmReasoningOptions(effort: LlmReasoningEffort.High, budgetTokens: 2048 + index);

            if (type == typeof(LlmSamplingOptions))
                return new LlmSamplingOptions
                {
                    TopP = 0.75f, Seed = 42, Stop = new[] { "probe-stop" },
                    FrequencyPenalty = 0.25f, PresencePenalty = 0.5f
                };

            if (type == typeof(bool)) return true;

            if (type.IsEnum)
            {
                object defaultValue = Activator.CreateInstance(type: type);
                foreach (object candidate in Enum.GetValues(enumType: type))
                    if (!Equals(objA: candidate, objB: defaultValue))
                        return candidate;
            }

            if (type == typeof(CancellationToken)) return cts.Token;

            if (type == typeof(string[])) return new[] { "probe-" + property.Name };

            if (type == typeof(ActorContext))
                return CreateActorContext(actorId: "probe-actor", sessionId: "probe-session");

            if (type == typeof(IReadOnlyList<AiAttachment>)) return new List<AiAttachment>();

            if (type == typeof(IReadOnlyList<ILlmTool>)) return new List<ILlmTool>();

            if (type == typeof(LlmRequestProgress)) return new LlmRequestProgress();

            if (type == typeof(LlmTurnInbox)) return new LlmTurnInbox();

            if (type == typeof(IReadOnlyList<string>)) return new List<string> { "probe-" + property.Name };

            if (type == typeof(ILlmToolCallGate)) return new ProbeToolCallGate();

            if (type == typeof(SubAgentTokenBudget))
                return new OrchestrationBudgetLedger(budget: new OrchestrationBudget(
                    maxSubAgentCalls: 1, maxTotalTokens: 4096, maxParallelSubAgents: 1)).BeginStep();

            if (type == typeof(IReadOnlyList<ChatMessage>)) return new[] { new ChatMessage("user", "snapshot probe") };

            if (type == typeof(IAiTurnCommitGuard)) return new ActiveCommitGuard();

            if (type == typeof(Action<LlmToolSchemaSnapshot>))
                return (Action<LlmToolSchemaSnapshot>)(_ => { });

            if (type == typeof(LlmToolSchemaSnapshot))
                return new LlmToolSchemaSnapshot(
                    declarations: Array.Empty<Microsoft.Extensions.AI.AIFunctionDeclaration>(),
                    toolMode: LlmToolChoiceMode.Auto);

            Assert.Fail(message: "AiTaskRequest." + property.Name + " has type " + type.FullName +
                                 ", which the clone guard does not know how to probe. Extend CreateProbeValue.");
            return null;
        }

        private sealed class ActiveCommitGuard : IAiTurnCommitGuard
        {
            public bool TryCommit(Action commit)
            {
                commit();
                return true;
            }
        }

        private static bool ProbeMatches(PropertyInfo property, object probe, object copied)
        {
            Type type = Nullable.GetUnderlyingType(nullableType: property.PropertyType) ?? property.PropertyType;
            if (type == typeof(string) || type.IsValueType) return Equals(objA: probe, objB: copied);

            return ReferenceEquals(objA: probe, objB: copied);
        }

        /// <summary>A call gate the clone guard can tell apart by reference; it lets every call run.</summary>
        private sealed class ProbeToolCallGate : ILlmToolCallGate
        {
            public LlmToolCallRefusal Check(string toolName)
            {
                return null;
            }
        }

        /// <summary>
        /// Mirrors a production runtime-context provider that validates request-scoped instructions
        /// (a captured session snapshot) and rejects a request that does not carry them.
        /// </summary>
        private sealed class CapturingRuntimeContextProvider : IAgentRuntimeContextProvider
        {
            public bool WasCalled { get; private set; }

            public string SessionId { get; private set; } = "";

            public string RoutingProfileId { get; private set; } = "";

            public string SystemPrompt { get; private set; } = "";

            public string RequestSystemInstructions { get; private set; } = "";

            public int? MaxToolCallRoundtrips { get; private set; }

            public bool? AllowTextShapedToolCallsOnNativeEndpoint { get; private set; }

            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                if (request == null || string.IsNullOrWhiteSpace(value: request.RequestSystemInstructions))
                    throw new InvalidOperationException(
                        message: "Teacher runtime context must be captured before orchestration starts");

                WasCalled = true;
                SessionId = request.ActorContext?.SessionId ?? "";
                RoutingProfileId = request.RoutingProfileId ?? "";
                SystemPrompt = request.SystemPrompt ?? "";
                RequestSystemInstructions = request.RequestSystemInstructions;
                MaxToolCallRoundtrips = request.MaxToolCallRoundtrips;
                AllowTextShapedToolCallsOnNativeEndpoint = request.AllowTextShapedToolCallsOnNativeEndpoint;
                return "## Teacher Runtime Context\nCaptured for " + roleId + ".";
            }
        }

        private static AgentSessionInspector CreateInspectorWithPromptRole(string roleId)
        {
            CoreAISettingsOptions settings = new()
            {
                UniversalSystemPromptPrefix = "Universal prefix."
            };
            AgentPromptsDefinition prompts = new();
            if (!string.IsNullOrWhiteSpace(value: roleId))
                prompts.CustomAgents.Add(item: new AgentPromptEntryDefinition
                {
                    RoleId = roleId,
                    SystemPrompt = roleId + " prompt."
                });

            IAgentSystemPromptProvider systemProvider = new ChainedAgentSystemPromptProvider(
                chain: new IAgentSystemPromptProvider[]
                {
                    new ManifestAgentSystemPromptProvider(definition: prompts),
                    new BuiltInDefaultAgentSystemPromptProvider()
                });
            AgentMemoryPolicy policy = new();
            return new AgentSessionInspector(
                promptComposer: new AiPromptComposer(
                    systemPrompts: systemProvider,
                    userTemplates: new NoAgentUserPromptTemplateProvider(),
                    luaScriptVersions: new NullLuaScriptVersionStore(),
                    dataOverlayVersions: null,
                    memoryPolicy: policy,
                    settings: settings),
                systemPrompts: systemProvider,
                memoryStore: null,
                summaryStore: null,
                memoryPolicy: policy,
                settings: settings);
        }

        private static int InvokeCandidateScore(AgentSessionInspector inspector, int scopeDepth)
        {
            MethodInfo method = typeof(AgentSessionInspectorWindow).GetMethod(
                name: "ComputeInspectorCandidateScore",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method);
            return (int)method.Invoke(obj: null, parameters: new object[] { inspector, scopeDepth });
        }

        private sealed class ReadOnlyMemoryStore : IAgentMemoryStore
        {
            private readonly string _memory;

            public ReadOnlyMemoryStore(string memory)
            {
                _memory = memory;
            }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = new AgentMemoryState
                {
                    LastSystemPrompt = "",
                    Memory = _memory
                };
                return true;
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return new[]
                {
                    new ChatMessage(role: "user", content: "Can you explain loops?")
                };
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                throw new AssertionException(message: "Inspector must not save memory.");
            }

            public void Clear(string roleId)
            {
                throw new AssertionException(message: "Inspector must not clear memory.");
            }

            public void ClearChatHistory(string roleId)
            {
                throw new AssertionException(message: "Inspector must not clear chat history.");
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                throw new AssertionException(message: "Inspector must not append chat history.");
            }
        }
    }
}
