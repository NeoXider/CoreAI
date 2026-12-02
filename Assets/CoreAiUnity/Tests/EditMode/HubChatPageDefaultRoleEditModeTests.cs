using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Hub chat follows the composition default until the host or player selects a role.
    /// </summary>
    [TestFixture]
    public sealed class HubChatPageDefaultRoleEditModeTests
    {
        [Test]
        public void NoChatConfig_FollowsTheCompositionDefaultAndShowsToolCalls()
        {
            AgentMemoryPolicy previous = CoreAIAgent.Policy;
            IActorIdentityProvider identity = CoreAIAgent.ActorIdentityProvider;
            AgentMemoryPolicy policy = new();
            CoreAIAgent.Initialize(orchestrator: CoreAIAgent.Orchestrator, policy: policy,
                memoryStore: CoreAIAgent.MemoryStore, actorIdentityProvider: identity);
            try
            {
                HubChatPage page = new();
                Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: page.DefaultRoleId);
                policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, toolName: "test-lua", factory: _ => null);
                CoreAiChatOptions options =
                    HubChatPage.BuildRuntimeOptions(chatConfig: null, defaultRoleId: page.DefaultRoleId);
                Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: options.RoleId);
                Assert.AreEqual(expected: "Hub chat", actual: options.HeaderTitle);
                Assert.IsTrue(condition: options.ShowToolCallsInChat);
                policy.RemoveToolFromProfile(profileId: BuiltInToolProfileIds.LuaBuilder, toolName: "test-lua");
                Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: page.DefaultRoleId);
            }
            finally
            {
                if (identity == null) CoreAIAgent.Reset();
                else CoreAIAgent.Initialize(orchestrator: CoreAIAgent.Orchestrator, policy: previous,
                    memoryStore: CoreAIAgent.MemoryStore, actorIdentityProvider: identity);
            }
        }

        [Test]
        public void WiredChatConfig_KeepsItsOwnRole()
        {
            CoreAiChatConfig config = ScriptableObject.CreateInstance<CoreAiChatConfig>();
            try
            {
                CoreAiChatOptions options = HubChatPage.BuildRuntimeOptions(chatConfig: config,
                    defaultRoleId: BuiltInAgentRoleIds.Agent);

                Assert.AreEqual(expected: config.RoleId, actual: options.RoleId,
                    message: "An explicit host choice wins over the Hub default.");
                Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: options.RoleId);
                Assert.IsTrue(condition: options.ShowToolCallsInChat);
            }
            finally
            {
                Object.DestroyImmediate(obj: config);
            }
        }

        [Test]
        public void HostCanReplaceTheHubDefault()
        {
            HubChatPage page = new() { DefaultRoleId = " AINpc " };

            Assert.AreEqual(expected: "AINpc",
                actual: HubChatPage.BuildRuntimeOptions(chatConfig: null, defaultRoleId: page.DefaultRoleId).RoleId);
        }

        [Test]
        public void StandaloneChatDefault_UsesSmartChat()
        {
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: CoreAiChatOptions.DefaultRoleId);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: CoreAiChatOptions.CreateDefault().RoleId);
        }

        [Test]
        public async Task AttachedPage_FollowsSuccessiveHostDefaultsUntilThePlayerOverrides()
        {
            VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml");
            HubChatPage page = new(chatTemplate: template) { DefaultRoleId = BuiltInAgentRoleIds.Agent };
            HubPageRegistry registry = new();
            registry.Register(pageId: page.PageId, factory: () => page);
            using HubContractRegressionTests.WindowHarness window = new(registry: registry);
            window.Window.SetCollapsed(collapsed: false);
            CoreAiChatPanel panel = window.OpenEmbeddedChat(page: page);
            RecordingSender sender = new();
            AgentMemoryPolicy policy = new();
            panel.ChatService = new CoreAiChatService(orchestrator: sender, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { EnableStreaming = false, LlmRequestTimeoutSeconds = 0f },
                memoryStore: null, actorIdentityProvider: CoreServicesInstaller.DefaultLocalHostIdentityProvider);
            await panel.SubmitMessageFromExternalAsync(messageText: "initial");
            page.DefaultRoleId = BuiltInAgentRoleIds.PlainChat;
            await panel.SubmitMessageFromExternalAsync(messageText: "tools-free");
            page.DefaultRoleId = BuiltInAgentRoleIds.AiNpc;
            await panel.SubmitMessageFromExternalAsync(messageText: "npc");
            policy.SetPlayerChatRoleOffered(roleId: BuiltInAgentRoleIds.PlainChat, offered: true);
            RefreshRoles(panel: panel);
            PickRole(panel: panel, role: BuiltInAgentRoleIds.PlainChat);
            page.DefaultRoleId = BuiltInAgentRoleIds.SmartChat;
            await panel.SubmitMessageFromExternalAsync(messageText: "player override");
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.PlainChat,
                BuiltInAgentRoleIds.AiNpc, BuiltInAgentRoleIds.PlainChat }, actual: sender.Roles);
        }

        [Test]
        public async Task BuiltPageOffersAgentAndLiveHostRoles_StopsOnSwitchAndRestoresTheRoleTranscript()
        {
            bool ignoreLogs = UnityEngine.TestTools.LogAssert.ignoreFailingMessages;
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml");
            Assert.IsNotNull(anObject: template, message: "the chat template");
            HubChatPage page = new(chatTemplate: template) { DefaultRoleId = BuiltInAgentRoleIds.Agent };
            try
            {
                HubPageRegistry registry = new();
                registry.Register(pageId: page.PageId, factory: () => page);
                using HubContractRegressionTests.WindowHarness window = new(registry: registry);
                window.Window.SetCollapsed(collapsed: false);
                CoreAiChatPanel panel = window.OpenEmbeddedChat(page: page);
                RecordingSender sender = new();
                const string guide = "FieldGuide";
                AgentMemoryPolicy policy = new();
                policy.ApplyRoleDefinition(definition: new RoleDefinition(id: guide));
                panel.ChatService = new CoreAiChatService(orchestrator: sender, memoryPolicy: policy,
                    settings: new CoreAISettingsOptions { EnableStreaming = false, LlmRequestTimeoutSeconds = 0f },
                    memoryStore: null, logger: null, llmClient: null, cameraService: null,
                    actorIdentityProvider: CoreServicesInstaller.DefaultLocalHostIdentityProvider, scopeProvider: null);
                Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: ActiveRole(panel: panel),
                    message: "the Hub chat talks to the Agent, which carries the Lua and world tools");
                VisualElement root = window.Window.PopupBounds;
                Assert.IsNull(anObject: root.Q<DropdownField>(className: "coreai-chat-agent-dropdown"));
                await panel.SubmitMessageFromExternalAsync(messageText: "first-agent");
                policy.SetPlayerChatRoleOffered(roleId: guide, offered: true);
                RefreshRoles(panel: panel);
                DropdownField dropdown = root.Q<DropdownField>(className: "coreai-chat-agent-dropdown");
                Assert.IsNotNull(anObject: dropdown);
                CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, guide }, actual: dropdown.choices);

                PickRole(panel: panel, role: guide);
                await panel.SubmitMessageFromExternalAsync(messageText: "guide-message");
                sender.HoldNext = true;
                Task<string> pending = panel.SubmitMessageFromExternalAsync(messageText: "held-guide-turn");
                await sender.Started.Task;
                PickRole(panel: panel, role: BuiltInAgentRoleIds.Agent);
                Assert.IsTrue(condition: sender.HeldToken.IsCancellationRequested);
                Assert.IsNull(anObject: await pending);
                CollectionAssert.AreEqual(expected: new[] { guide }, actual: sender.CancelledRoles);
                Assert.IsTrue(condition: root.Query<Label>().ToList().Exists(match: label => label.text.Contains("first-agent")));
                Assert.IsFalse(condition: root.Query<Label>().ToList().Exists(match: label => label.text.Contains("guide-message")));
                PickRole(panel: panel, role: guide);
                policy.SetPlayerChatRoleOffered(roleId: guide, offered: false);
                RefreshRoles(panel: panel);
                Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: ActiveRole(panel: panel));
                Assert.IsNull(anObject: root.Q<DropdownField>(className: "coreai-chat-agent-dropdown"));
                Assert.AreEqual(expected: 1, actual: root.Query<Label>().ToList().FindAll(
                    match: label => label.text.Contains("Using Agent.")).Count);
                await panel.SubmitMessageFromExternalAsync(messageText: "last-agent");
                CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, guide, guide, BuiltInAgentRoleIds.Agent },
                    actual: sender.Roles);
            }
            finally
            {
                UnityEngine.TestTools.LogAssert.ignoreFailingMessages = ignoreLogs;
            }
        }

        private static void RefreshRoles(CoreAiChatPanel panel) => typeof(CoreAiChatPanel)
            .GetMethod(name: "RefreshAgentDropdown", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(obj: panel, parameters: null);

        private static void PickRole(CoreAiChatPanel panel, string role)
        {
            using ChangeEvent<string> selection = ChangeEvent<string>.GetPooled(
                previousValue: ActiveRole(panel: panel), newValue: role);
            typeof(CoreAiChatPanel).GetMethod(name: "OnAgentDropdownChanged", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: panel, parameters: new object[] { selection });
        }

        private static string ActiveRole(CoreAiChatPanel panel)
        {
            return (string)typeof(CoreAiChatPanel)
                .GetProperty(name: "ActiveRoleId", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(obj: panel);
        }

        private sealed class RecordingSender : IAiOrchestrationService, IAiTaskResultService, IActorScopedAiTaskCancellation
        {
            public readonly List<string> Roles = new();
            public readonly List<string> CancelledRoles = new();
            public readonly TaskCompletionSource<bool> Started = new();
            public bool HoldNext;
            public CancellationToken HeldToken;

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Roles.Add(item: task.RoleId);
                if (!HoldNext) return "Answer";
                HoldNext = false;
                HeldToken = cancellationToken;
                TaskCompletionSource<string> completion = new();
                using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                    completion.TrySetCanceled(cancellationToken: cancellationToken));
                Started.TrySetResult(result: true);
                return await completion.Task;
            }

            public async Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                return new LlmCompletionResult
                {
                    Ok = true, Content = await RunTaskAsync(task: task, cancellationToken: cancellationToken)
                };
            }

            public IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                throw new System.InvalidOperationException(message: "This test uses buffered messages.");
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public void CancelActorScope(ActorContext actorContext, string roleId, string cancellationScope) =>
                CancelledRoles.Add(item: roleId);
        }
    }
}
