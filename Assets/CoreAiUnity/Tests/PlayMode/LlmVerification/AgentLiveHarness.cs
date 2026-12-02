using System;
using System.Collections.Generic;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Ai.LuaCs;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Mods.Rbx.Binding;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Production-like Agent pipeline for live scenario tests: the real Lua-CSharp mod stack with
    /// the Rbx API bound to the active scene, the production <c>execute_lua</c> / <c>manage_mods</c>
    /// tools, both built-in skills, and the orchestrator over the default agent-memory policy.
    /// </summary>
    internal static class AgentLiveHarness
    {
        /// <summary>
        /// Everything one live Agent scenario needs; dispose it in <c>[UnityTearDown]</c> after the request
        /// drain, because a framework timeout abort never runs the test body's <c>finally</c>.
        /// </summary>
        internal sealed class Setup
        {
            public LuaCsModStack Stack;
            public AiOrchestrator Orchestrator;
            public LiveCapturingLlmClient Capturing;
            public CoreAISettingsAsset Settings;
            public ActorContext ActorContext;

            /// <summary>The policy the Agent runs under (a live checklist adds tools to it).</summary>
            public AgentMemoryPolicy Policy;

            /// <summary>The live Rbx world the Lua bindings write into.</summary>
            public RbxWorldHost WorldHost;

            /// <summary>Scene object owning <see cref="WorldHost"/>; everything built hangs under it.</summary>
            public GameObject WorldHostObject;

            public void Dispose()
            {
                if (WorldHostObject != null)
                {
                    UnityEngine.Object.DestroyImmediate(obj: WorldHostObject);
                    WorldHostObject = null;
                    WorldHost = null;
                }

                if (Settings != null)
                {
                    UnityEngine.Object.DestroyImmediate(obj: Settings);
                    Settings = null;
                }
            }
        }

        private static readonly Lazy<IObjectResolver> ProductionCoreContainer = new(() =>
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            return builder.Build();
        });

        // WHY: baseline, not a tool-name filter: an earlier live fixture in the same session can
        // leave behind identically-named execute_lua/manage_mods events, which a name filter would
        // still accept. A positional baseline rejects ANY pre-existing event regardless of name.
        private static int s_toolCallBaselineCount;

        internal static Setup Build(PlayModeProductionLikeLlmHandle handle, int orchestratorTimeoutSeconds = 600)
        {
            Setup setup = new()
            {
                Settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>()
            };
            setup.Settings.SetOrchestratorTimeoutSeconds(seconds: orchestratorTimeoutSeconds);
            IActorIdentityProvider actorIdentityProvider =
                ProductionCoreContainer.Value.Resolve<IActorIdentityProvider>();
            setup.ActorContext = actorIdentityProvider.GetActorContext(roleId: BuiltInAgentRoleIds.Agent);

            // WHY: mirrors CoreAiModsInstaller with enableFullLuaAccess=false — mods get All, one-off
            // execute_lua gets All minus Full, the exact production capability split.
            LuaCapabilities scriptCapabilities = LuaCapabilities.All;
            LuaCapabilities oneOffCapabilities = scriptCapabilities & ~LuaCapabilities.Full;

            // WHY: LuaCsRbxApiBindings with no registry runs the Rbx API headless - workspace fills up
            // with Instances that never become GameObjects, so a live run measured 86 parts while the
            // screenshot showed an empty scene. Production always has a world host; so does this harness.
            setup.WorldHostObject = new GameObject(name: "AgentLiveRbxWorld");
            setup.WorldHost = setup.WorldHostObject.AddComponent<RbxWorldHost>();
            setup.WorldHost.Initialize();

            setup.Stack = LuaCsModRuntimeFactory.Create(options: new LuaCsModStackOptions
            {
                Logger = GameLoggerUnscopedFallback.Instance,
                CommandSink = new NullSink(),
                ModStore = new InMemoryModStore(),
                Log = Log.Instance,
                Capabilities = scriptCapabilities,
                OneOffCapabilities = oneOffCapabilities,
                RbxApi = new LuaCsRbxApiBindings(
                    registry: setup.WorldHost.Registry,
                    game: setup.WorldHost.Game,
                    partSink: setup.WorldHost.Binder,
                    cameraRig: setup.WorldHost.CameraRig,
                    pickSource: setup.WorldHost.PickSource)
            });

            AgentMemoryPolicy policy = new();
            setup.Policy = policy;
            policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent,
                tool: new LuaLlmTool(executor: setup.Stack.ToolExecutor, settings: setup.Settings, logger: Log.Instance,
                    rateLimiter: new LuaGenerationRateLimiter()));
            policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent,
                tool: new LuaModsLlmTool(
                    runtime: setup.Stack.Runtime,
                    settings: setup.Settings,
                    logger: Log.Instance,
                    grantedCapabilities: scriptCapabilities,
                    allowModManagement: true,
                    actorIdentityProvider: actorIdentityProvider,
                    roleId: BuiltInAgentRoleIds.Agent));
            policy.AddSkillForRole(roleId: BuiltInAgentRoleIds.Agent, skill: SkillSet.FromTextContent(
                name: BuiltInLuaModdingSkillText.SkillName,
                description: BuiltInLuaModdingSkillText.SkillDescription,
                instructionsContent: BuiltInLuaModdingSkillText.Instructions));
            policy.AddSkillForRole(roleId: BuiltInAgentRoleIds.Agent, skill: SkillSet.FromTextContent(
                name: BuiltInRbxApiSkillText.SkillName,
                description: BuiltInRbxApiSkillText.SkillDescription,
                instructionsContent: BuiltInRbxApiSkillText.Instructions));
            // WHY: the Agent prompt and the execute_lua description both tell the model to call
            // read_skill('Full Lua') before reaching for reflection, and CoreAiModsInstaller registers it
            // in production. Leaving it out here made that first call fail in every live run and count
            // toward the consecutive-error budget.
            policy.AddSkillForRole(roleId: BuiltInAgentRoleIds.Agent, skill: SkillSet.FromTextContent(
                name: BuiltInFullLuaSkillText.SkillName,
                description: BuiltInFullLuaSkillText.SkillDescription,
                instructionsContent: BuiltInFullLuaSkillText.Instructions));

            InMemoryStore memoryStore = new();
            setup.Capturing = new LiveCapturingLlmClient(inner: handle.WrapWithMemoryStore(memoryStore: memoryStore));

            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            setup.Orchestrator = new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: setup.Capturing,
                commandSink: new NullSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: memoryStore,
                memoryPolicy: policy,
                structuredPolicy: new CompositeRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: setup.Settings,
                actorIdentityProvider: actorIdentityProvider);

            // WHY: the global tool-call history outlives a single fixture, so earlier tests' events
            // are still present when this run starts. Counting them here means the assertion below
            // only ever sees what THIS invocation caused.
            s_toolCallBaselineCount = CoreAi.GetToolCallHistorySnapshot()?.Count ?? 0;

            return setup;
        }

        /// <summary>
        /// Fails with the REASON when the model never actually called a tool, instead of letting the
        /// scenario's own assertion report an empty world.
        /// </summary>
        /// <remarks>
        /// WHY: a live scenario that ends with "expected 40 parts, was 0" says nothing about why. The
        /// two causes look identical from the outside and need opposite responses — the tools never
        /// reached the request (a CoreAI defect), or the model answered in prose like
        /// <c>execute_lua('...')</c> instead of emitting a tool call (a model too weak for the
        /// scenario). Observed on 2026-09-05 with a 3B local model: it wrote the call as prose, nothing
        /// was extracted, and an hour went into reading the wrong half of the log. CoreAI deliberately
        /// does NOT parse prose into calls — a misparse would EXECUTE something the model never asked
        /// for, which is worse than a lost turn — so this states the situation plainly instead.
        /// </remarks>
        internal static void AssertModelActuallyCalledTools(string label)
        {
            List<LlmToolCallRecord> own = GetOwnWindowRecords();
            if (own.Count > 0) return;

            IReadOnlyList<LlmToolCallRecord> history = CoreAi.GetToolCallHistorySnapshot();
            int ignored = Math.Max(val1: 0, val2: (history?.Count ?? 0) - own.Count);
            Assert.Fail(
                message: $"[{label}] The model produced no tool calls in this run (own-window tool calls: none; " +
                         $"{ignored} earlier history event(s) ignored), so nothing could have been built. " +
                         "This is a MODEL capability result, not a CoreAI defect: the scenario needs a backend " +
                         "that emits real function calls. Check the log for an assistant message that writes the " +
                         "call as prose (for example execute_lua('...')) — CoreAI does not parse prose into " +
                         "calls on purpose. If instead the log shows '0 AIFunction(s) were bound', that IS a " +
                         "CoreAI wiring defect and a different investigation.");
        }

        /// <summary>History records added after <see cref="Build"/> captured its baseline.</summary>
        private static List<LlmToolCallRecord> GetOwnWindowRecords()
        {
            IReadOnlyList<LlmToolCallRecord> history = CoreAi.GetToolCallHistorySnapshot();
            List<LlmToolCallRecord> own = new();
            if (history == null) return own;

            // WHY: the bounded history can evict, or another fixture can clear, after the baseline
            // was taken; a baseline past the end then means the window is unknowable, so fall back
            // to the whole snapshot instead of skipping this run's own events.
            int skip = s_toolCallBaselineCount;
            if (skip < 0 || skip > history.Count) skip = 0;

            for (int i = skip; i < history.Count; i++)
                if (history[index: i] != null)
                    own.Add(item: history[index: i]);

            return own;
        }

        internal static void LogToolCallTranscript(string label)
        {
            IReadOnlyList<LlmToolCallRecord> history = CoreAi.GetToolCallHistorySnapshot();
            List<LlmToolCallRecord> own = GetOwnWindowRecords();
            int ignored = Math.Max(val1: 0, val2: (history?.Count ?? 0) - own.Count);
            TestContext.WriteLine(
                value: $"[{label}] Tool calls this run: {own.Count} ({ignored} earlier event(s) ignored)");

            foreach (LlmToolCallRecord record in own)
            {
                string args = record.Info.ArgumentsJson ?? "";
                TestContext.WriteLine(
                    value: $"[{label}]   {record.Info.ToolName} [{record.Status}] " +
                           $"args={args.Substring(startIndex: 0, length: Math.Min(val1: 240, val2: args.Length))}");
            }
        }

        /// <summary>Thread-safe in-memory <see cref="ILuaModStore"/>: store_set/store_get exist without FileLuaModStore.</summary>
        private sealed class InMemoryModStore : ILuaModStore
        {
            private readonly object _lock = new();

            private readonly Dictionary<string, Dictionary<string, string>> _data =
                new(comparer: StringComparer.Ordinal);

            public string Get(string modId, string key)
            {
                lock (_lock)
                {
                    return _data.TryGetValue(key: modId ?? "", value: out Dictionary<string, string> mod) &&
                           mod.TryGetValue(key: key ?? "", value: out string value)
                        ? value
                        : "";
                }
            }

            public void Set(string modId, string key, string value)
            {
                lock (_lock)
                {
                    if (!_data.TryGetValue(key: modId ?? "", value: out Dictionary<string, string> mod))
                    {
                        mod = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
                        _data[key: modId ?? ""] = mod;
                    }

                    if (value == null)
                        mod.Remove(key: key ?? "");
                    else
                        mod[key: key ?? ""] = value;
                }
            }

            public void Clear(string modId)
            {
                lock (_lock)
                {
                    _data.Remove(key: modId ?? "");
                }
            }
        }

        private sealed class NullSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
