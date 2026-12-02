using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubSettingsRegressionEditModeTests
    {
        private ICoreAiDeviceKeyStore _previousKeys;
        private CoreAISettingsAsset _settings;
        private readonly List<HubSettingsPage> _pages = new();

        [SetUp]
        public void SetUp()
        {
            _previousKeys = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new MemoryDeviceKeyStore();
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset.SetInstance(settings: _settings);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiDeviceKeys.Store = _previousKeys;
            foreach (HubSettingsPage page in _pages) page.OnDestroyed();

            _pages.Clear();
            CoreAISettingsAsset.ResetInstance();
            if (_settings != null) UnityEngine.Object.DestroyImmediate(obj: _settings);
        }

        [Test]
        public void Placeholder_FollowsSilentFieldWritesWithoutAPeriodicTick()
        {
            TextField field = new();
            HubSettingsPage.SetPlaceholder(field: field, placeholder: "Type a value");
            Label hint = field.Q<Label>(className: "coreai-hub-placeholder");
            Assert.IsNotNull(anObject: hint);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: hint.style.display.value);

            HubSettingsPage.SetTextFieldValue(field: field, value: "silent write");
            Assert.AreEqual(expected: "silent write", actual: field.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: hint.style.display.value);

            HubSettingsPage.SetTextFieldValue(field: field, value: "");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: hint.style.display.value);
        }

        [Test]
        public void RetiredCustomRoleRouteIsMarkedAndCanBeRemoved()
        {
            const string roleId = "RetiredBuilder";
            FakeRoutingController controller = new();
            controller.AssignProfileToRole(roleId: roleId, profileId: "old-route");
            controller.AssignProfileToRole(roleId: "*", profileId: "shared");
            AgentMemoryPolicy previous = CoreAIAgent.Policy;
            IActorIdentityProvider identity = CoreAIAgent.ActorIdentityProvider;
            CoreAIAgent.Initialize(orchestrator: CoreAIAgent.Orchestrator, policy: new AgentMemoryPolicy(),
                memoryStore: CoreAIAgent.MemoryStore, actorIdentityProvider: identity);
            HubContractRegressionTests.PanelHost window =
                ScriptableObject.CreateInstance<HubContractRegressionTests.PanelHost>();
            EditorWindowTestShow.Show(window: window);
            try
            {
                HubSettingsPage page = new(settings: _settings, routingController: controller);
                _pages.Add(item: page);
                VisualElement root = (VisualElement)page.CreatePageContent();
                window.rootVisualElement.Add(child: root);
                page.SelectTab(tab: "Endpoints");
                TextField customRole = root.Q<TextField>(name: "coreai-custom-routing-role");
                Label notice = root.Q<Label>(name: "coreai-stale-role-route");
                Button clear = root.Q<Button>(name: "coreai-clear-stale-role-route");
                Assert.AreEqual(expected: DisplayStyle.None, actual: notice.style.display.value);

                customRole.value = roleId;
                StringAssert.Contains(expected: roleId, actual: notice.text);
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: clear.style.display.value);
                HubContractRegressionTests.Submit(control: clear);

                Assert.AreEqual(expected: "", actual: controller.GetProfileForRole(roleId: roleId));
                Assert.AreEqual(expected: "shared", actual: controller.GetProfileForRole(roleId: "*"));
                Assert.AreEqual(expected: DisplayStyle.None, actual: notice.style.display.value);
            }
            finally
            {
                EditorWindowTestShow.Close(window: window);
                if (identity == null) CoreAIAgent.Reset();
                else CoreAIAgent.Initialize(orchestrator: CoreAIAgent.Orchestrator, policy: previous,
                    memoryStore: CoreAIAgent.MemoryStore, actorIdentityProvider: identity);
            }
        }

        [Test]
        public void ControllerReplacement_LoadsItsSelectionAndDropsThePreviousDraftKey()
        {
            FakeRoutingController previous = new();
            previous.Add(endpointId: "same", displayName: "Previous");
            FakeRoutingController replacement = new();
            replacement.Add(endpointId: "same", displayName: "Replacement");
            replacement.GetEndpoints()[index: 0].Descriptor.Model = "replacement-model";
            replacement.AssignProfileToRole(roleId: "*", profileId: "same");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: previous));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "same");
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-unapplied-old-key";
            Invoke(target: page, method: "AttachRoutingController", replacement);
            Assert.AreEqual(expected: "Replacement", actual: Text(page: page, name: "_endpointName").value);
            Assert.AreEqual(expected: "replacement-model", actual: Text(page: page, name: "_endpointModel").value);
            Assert.IsEmpty(aString: Text(page: page, name: "_endpointSessionKey").value);
        }

        [Test]
        public void ControllerAvailability_ReparentsThinkingAndVisionIntoTheVisibleEditor()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            page.CreatePageContent();
            VisualElement thinking = (VisualElement)Field(target: page, name: "_thinking").GetValue(obj: page);
            VisualElement vision = (VisualElement)Field(target: page, name: "_visionGroup").GetValue(obj: page);
            Assert.AreSame(expected: Field(target: page, name: "_httpGroup").GetValue(obj: page),
                actual: thinking.parent);
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            Invoke(target: page, method: "AttachRoutingController", controller);
            Assert.AreSame(expected: Field(target: page, name: "_endpointEditor").GetValue(obj: page),
                actual: thinking.parent);
            Assert.AreSame(expected: thinking.parent, actual: vision.parent);
            Invoke(target: page, method: "AttachRoutingController", args: new object[] { null });
            Assert.AreSame(expected: Field(target: page, name: "_httpGroup").GetValue(obj: page),
                actual: thinking.parent);
            Assert.AreSame(expected: thinking.parent, actual: vision.parent);
        }

        [Test]
        public void RefreshWhileEditingB_KeepsPickerAndFieldsOnBEvenWhenChatUsesA()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.Add(endpointId: "b", displayName: "B");
            controller.AssignProfileToRole(roleId: "*", profileId: "a");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "b");
            Invoke(target: page, method: "RefreshEndpointManagement");
            DropdownField picker = (DropdownField)Field(target: page, name: "_savedEndpointPicker").GetValue(obj: page);
            StringAssert.StartsWith(expected: "B —", actual: picker.value);
            Assert.AreEqual(expected: "B", actual: Text(page: page, name: "_endpointName").value);
        }

        [Test]
        public void LateSave_CannotRestoreAForgottenDeviceKeyOrRememberPreference()
        {
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "a", displayName: "A");
                TaskCompletionSource<CoreAiRoutingUiResult> completion = new();
                controller.SaveHandler = (_, __, ___) => completion.Task;
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                page.CreatePageContent();
                Invoke(target: page, method: "LoadEndpointById", "a");
                Text(page: page, name: "_endpointSessionKey").value = "synthetic-in-flight-key";
                Invoke(target: page, method: "SaveEndpoint");
                CoreAiDeviceKeys.Set(id: "a", key: "", remember: false);
                Invoke(target: page, method: "InvalidateEndpointEditor");
                completion.SetResult(result: new CoreAiRoutingUiResult(ok: true));
                Assert.IsFalse(condition: CoreAiDeviceKeys.Remember(id: "a"));
                Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: "a"));
                CoreAiDeviceKeys.ResetSession();
                Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: "a"));
            });
        }

        [Test]
        public void StatisticsPrices_ApplyImmediatelyWithoutSavingOrClearingOtherDraftFields()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "a");
            Text(page: page, name: "_endpointModel").value = "unsaved-model";
            Text(page: page, name: "_inputPrice").value = "2";
            Text(page: page, name: "_outputPrice").value = "5";
            Invoke(target: page, method: "ChangePrices");
            Assert.AreEqual(expected: 2d, actual: controller.GetEndpoints()[index: 0].Descriptor.InputPricePerMillion);
            Assert.AreEqual(expected: 5d, actual: controller.GetEndpoints()[index: 0].Descriptor.OutputPricePerMillion);
            Assert.AreEqual(expected: "unsaved-model", actual: Text(page: page, name: "_endpointModel").value);
            Assert.IsEmpty(collection: controller.SaveTokens);
            Text(page: page, name: "_inputPrice").value = "";
            Text(page: page, name: "_outputPrice").value = "";
            Invoke(target: page, method: "ChangePrices");
            Assert.IsNull(anObject: controller.GetEndpoints()[index: 0].Descriptor.InputPricePerMillion);
        }

        [Test]
        public void InnerTabs_HaveOneCurrentActionRow_AndKeepTheMaskedDraft()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Assert.AreEqual(expected: 2, actual: root.Q(name: "coreai-settings-tabs").Query<Button>().ToList().Count,
                message: "Model and Statistics: the endpoint list folds into Model.");
            foreach (Button tab in root.Q(name: "coreai-settings-tabs").Query<Button>().ToList())
            {
                Assert.IsTrue(condition: tab.ClassListContains(cls: "coreai-hub-tab"));
                Assert.AreEqual(expected: tab.text == "Model",
                    actual: tab.ClassListContains(cls: "coreai-hub-tab-active"));
            }

            Assert.AreEqual(expected: "Endpoint",
                actual: root.Q(name: "coreai-settings-current").Q<DropdownField>().label);
            VisualElement actions = root.Q(name: "coreai-settings-current-actions");
            CollectionAssert.AreEqual(expected: new[] { "Test connection", "Missing: the base URL, a model", "Delete" },
                actual: actions.Query<Button>().ToList().ConvertAll(button => button.text),
                message: "A new draft is never labelled Saved, and the primary action says what it misses.");
            Assert.IsNull(anObject: root.Q<Button>(name: "coreai-settings-save-use"),
                message: "One primary action: Save and use is what Save says when it switches the chats.");
            Assert.AreEqual(expected: DisplayStyle.None,
                actual: root.Q<Button>(name: "coreai-settings-delete").style.display.value,
                message: "A new draft has nothing to delete.");
            Button fetch = root.Q(name: "coreai-settings-current").Query<Button>().ToList()
                .Find(button => button.text == "Fetch models");
            DropdownField modelPicker = (DropdownField)Field(target: page, name: "_endpointModelPicker")
                .GetValue(obj: page);
            Assert.IsNotNull(anObject: fetch);
            Assert.AreSame(expected: modelPicker.parent, actual: fetch.parent);
            Assert.AreEqual(expected: modelPicker.parent.IndexOf(element: modelPicker) + 1,
                actual: fetch.parent.IndexOf(element: fetch));
            Assert.AreEqual(expected: 1, actual: root.Query<Button>(name: "coreai-settings-save").ToList().Count);
            Invoke(target: page, method: "LoadEndpointById", "a");
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-tab-key";
            page.SelectTab(tab: "Statistics");
            Assert.AreEqual(expected: DisplayStyle.None,
                actual: root.Q(name: "coreai-settings-current").style.display.value);
            Assert.IsFalse(condition: root.Q<Button>(name: "coreai-settings-tab-current")
                .ClassListContains(cls: "coreai-hub-tab-active"));
            Assert.IsTrue(condition: root.Q<Button>(name: "coreai-settings-tab-statistics")
                .ClassListContains(cls: "coreai-hub-tab-active"));
            Assert.IsNotNull(anObject: root.Q(name: "coreai-settings-statistics").Q(name: "coreai-api-usage"));
            page.SelectTab(tab: "Endpoints");
            Assert.IsNull(anObject: root.Q(name: "coreai-settings-endpoints").Q<Foldout>());
            page.SelectTab(tab: "Current");
            Assert.IsNotNull(anObject: root.Q(name: "coreai-settings-current").Q<Foldout>());
            Assert.AreEqual(expected: "synthetic-tab-key", actual: Text(page: page, name: "_endpointSessionKey").value);
            Assert.IsTrue(condition: Text(page: page, name: "_endpointSessionKey").isPasswordField);
        }

        [TestCase("OpenAI", "https://api.openai.com/v1", "gpt-6-luna", LlmReasoningDialect.OpenAi)]
        [TestCase("Anthropic", "https://api.anthropic.com/v1", "claude-sonnet-5-5",
            LlmReasoningDialect.AnthropicCompat)]
        [TestCase("DeepSeek", "https://api.deepseek.com", "deepseek-flash", LlmReasoningDialect.PassthroughEffort)]
        [TestCase("Kimi", "https://api.moonshot.ai/v1", "kimi-k3.1-pro", LlmReasoningDialect.PassthroughEffort)]
        [TestCase("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-hydrogen",
            LlmReasoningDialect.GeminiCompat)]
        public void ProviderTemplate_OpensAnEditableUnsavedDraftWithAnEmptyKey(string provider, string baseUrl,
            string model, LlmReasoningDialect dialect)
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "existing", displayName: "Existing");
            controller.AssignProfileToRole(roleId: "*", profileId: "existing");
            CoreAiDeviceKeys.Set(id: "existing", key: "synthetic-existing-key", remember: true);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings,
                runtimePlatform: RuntimePlatform.WebGLPlayer, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            page.SelectTab(tab: "Endpoints");
            // WHY the whole page: the provider templates moved next to the saved endpoints in the one AI Settings path.
            DropdownField picker = root.Q<DropdownField>(name: "coreai-endpoint-provider-template");
            CollectionAssert.Contains(collection: picker.choices, actual: provider);

            Invoke(target: page, method: "BeginProviderEndpoint", provider);

            LlmEndpointDescriptor draft = ReadEndpoint(page: page);
            Assert.AreEqual(expected: DisplayStyle.Flex,
                actual: root.Q(name: "coreai-settings-current").style.display.value);
            Assert.AreEqual(expected: "New endpoint...",
                actual: ((DropdownField)Field(target: page, name: "_savedEndpointPicker").GetValue(obj: page)).value);
            Assert.AreEqual(expected: provider.ToLowerInvariant(), actual: draft.EndpointId);
            Assert.AreEqual(expected: provider, actual: draft.DisplayName);
            Assert.AreEqual(expected: LlmEndpointKind.HttpOpenAi, actual: draft.Kind);
            Assert.AreEqual(expected: baseUrl, actual: draft.BaseUrl);
            Assert.AreEqual(expected: model, actual: draft.Model);
            Assert.AreEqual(expected: dialect, actual: LlmReasoningDialectResolver.Resolve(apiBaseUrl: draft.BaseUrl,
                dialect: draft.ReasoningDialect,
                effort: draft.ReasoningEffort));
            Assert.IsEmpty(aString: Text(page: page, name: "_endpointSessionKey").value);
            Assert.AreEqual(expected: "synthetic-existing-key", actual: CoreAiDeviceKeys.Get(id: "existing"));
            Assert.AreEqual(expected: "existing", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.IsEmpty(collection: controller.SaveTokens);
            Assert.IsTrue(condition: root.Q<Button>(name: "coreai-settings-save").enabledSelf);
            Text(page: page, name: "_endpointModel").value = "different-model";
            Assert.AreEqual(expected: "different-model", actual: ReadEndpoint(page: page).Model);
        }

        [Test]
        public void ProviderDraft_ApplySelectsTheSavedEndpointByItsEditedName()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "gpt-copy", displayName: "gpt copy");
            controller.AssignProfileToRole(roleId: "*", profileId: "gpt-copy");
            controller.SaveHandler = (endpoint, key, token) =>
            {
                controller.Add(endpointId: endpoint.EndpointId, displayName: endpoint.DisplayName);
                LlmEndpointSnapshot snapshot = controller.GetEndpoints()[index: 1];
                snapshot.Descriptor = endpoint;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true, message: "Saved and ready.",
                    endpoint: snapshot));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "BeginProviderEndpoint", "OpenAI");
            Text(page: page, name: "_endpointName").value = "gpt";
            Assert.AreEqual(expected: "Save and use", actual: root.Q<Button>(name: "coreai-settings-save").text);
            Invoke(target: page, method: "SaveEndpoint");

            DropdownField picker = root.Q(name: "coreai-settings-current").Q<DropdownField>();
            Assert.AreEqual(expected: "gpt — gpt-6-luna — api.openai.com", actual: picker.value);
            Assert.AreEqual(expected: "gpt", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.AreEqual(expected: "gpt",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat));
            Assert.AreEqual(expected: "gpt",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreEqual(expected: "gpt", actual: Text(page: page, name: "_endpointId").value);
        }

        [Test]
        public void EndpointDropdown_PickingAnInactiveEndpointActivatesAndRoutesIt()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            LlmEndpointDescriptor saved = controller.GetEndpoints()[index: 0].Descriptor;
            saved.Active = false;
            controller.SaveHandler = (descriptor, key, token) =>
            {
                Assert.IsTrue(condition: descriptor.Active);
                saved.Active = descriptor.Active;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            DropdownField picker = (DropdownField)Field(target: page, name: "_savedEndpointPicker").GetValue(obj: page);
            Invoke(target: page, method: "SelectSavedEndpoint", picker.choices[index: 1]);
            Assert.IsTrue(condition: saved.Active);
            Assert.AreEqual(expected: "a",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreEqual(expected: 1, actual: controller.GetEndpoints().Count);
        }

        [Test]
        public void EndpointDropdown_PickBThenApplyModel_UpdatesBWithoutAddingAnEndpoint()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.Add(endpointId: "b", displayName: "B");
            LlmEndpointDescriptor b = controller.GetEndpoints()[index: 1].Descriptor;
            b.Kind = LlmEndpointKind.HttpOpenAi;
            b.BaseUrl = "http://192.168.1.44:1234/v1";
            b.Model = "model-b";
            controller.SaveHandler = (descriptor, key, token) =>
            {
                Assert.AreEqual(expected: "b", actual: descriptor.EndpointId);
                b.Model = descriptor.Model;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            DropdownField picker = (DropdownField)Field(target: page, name: "_savedEndpointPicker").GetValue(obj: page);
            string label = picker.choices.Find(choice =>
                choice.StartsWith(value: "B —", comparisonType: StringComparison.Ordinal));
            StringAssert.Contains(expected: "192.168.1.44:1234", actual: label);
            Invoke(target: page, method: "SelectSavedEndpoint", label);
            Assert.AreEqual(expected: b.BaseUrl, actual: Text(page: page, name: "_endpointBaseUrl").value);
            Assert.AreEqual(expected: "model-b", actual: Text(page: page, name: "_endpointModel").value);
            Assert.AreEqual(expected: "b",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreEqual(expected: "b", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat));
            Text(page: page, name: "_endpointModel").value = "model-b-updated";
            Invoke(target: page, method: "SaveEndpoint");
            Assert.AreEqual(expected: "model-b-updated", actual: b.Model);
            Assert.AreEqual(expected: 2, actual: controller.GetEndpoints().Count);
        }

        [Test]
        public void RevealSetupFailure_ReturnsFromStatisticsToCurrentWithoutClearingDraft()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Text(page: page, name: "_endpointModel").value = "draft-model";
            page.SelectTab(tab: "Statistics");
            page.RevealEndpointSection(reason: "Choose a model");
            Assert.AreEqual(expected: DisplayStyle.Flex,
                actual: root.Q(name: "coreai-settings-current").style.display.value);
            Assert.AreEqual(expected: "draft-model", actual: Text(page: page, name: "_endpointModel").value);
            StringAssert.Contains(expected: "Choose a model",
                actual: root.Q<Label>(name: "coreai-endpoint-operation-status").text);
        }

        [Test]
        public void EndpointKey_SurvivesFieldEditsSaveAndPageSwitch_MaskedAndUsed()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "credential-test", displayName: "Cloud");
            string requestedKey = "";
            controller.SaveHandler = (descriptor, key, token) =>
            {
                requestedKey = key;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "credential-test");
            Text(page: page, name: "_endpointBaseUrl").value = "https://api.openai.com/v1";
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-session-key";
            Text(page: page, name: "_endpointBaseUrl").value = "https://api.openai.com/v1/";
            Text(page: page, name: "_endpointModel").value = "gpt-6.1-terra";
            Invoke(target: page, method: "ChangeThinking", "High");
            Invoke(target: page, method: "SaveEndpoint");
            Assert.AreEqual(expected: "synthetic-session-key", actual: requestedKey);
            page.OnDeactivated();
            page.OnActivated();
            Assert.AreEqual(expected: "synthetic-session-key",
                actual: Text(page: page, name: "_endpointSessionKey").value);
            Assert.IsTrue(condition: Text(page: page, name: "_endpointSessionKey").isPasswordField);
            Invoke(target: page, method: "SaveEndpoint");
            Assert.AreEqual(expected: "synthetic-session-key", actual: requestedKey);
            CoreAiDeviceKeys.ResetSession();
            Assert.IsEmpty(aString: CoreAiDeviceKeys.Get(id: "credential-test"));
        }

        [Test]
        public void ThinkingControl_UpdatesChosenEndpointWithoutSavingOrReconnecting()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "cloud");
            Invoke(target: page, method: "ChangeThinking", "High");
            Assert.AreEqual(expected: LlmReasoningEffort.High,
                actual: controller.GetEndpoints()[index: 0].Descriptor.ReasoningEffort);
            Assert.IsEmpty(collection: controller.SaveTokens);
            Assert.AreEqual(expected: 1,
                actual: root.Query<HubReasoningEffortField>().ToList()
                    .FindAll(field => field.label == "Thinking — Cloud").Count,
                message: "The quick track is labelled for the loaded endpoint.");
            Assert.AreEqual(expected: 1,
                actual: root.Query<HubReasoningEffortField>().ToList()
                    .FindAll(field => field.label == "Thinking for this API profile").Count,
                message: "The per-profile route has its own labelled copy.");
            Assert.AreEqual(expected: 0,
                actual: root.Query<DropdownField>().ToList()
                    .FindAll(field =>
                        field.label.StartsWith(value: "Thinking", comparisonType: StringComparison.Ordinal)).Count);
            Assert.AreEqual(expected: 0,
                actual: root.Query<DropdownField>().ToList().FindAll(field => field.label == "Reasoning effort").Count);
            List<HubReasoningEffortField> advanced = root.Query<HubReasoningEffortField>().ToList()
                .FindAll(field => field.label == "Reasoning effort");
            Assert.AreEqual(expected: 1, actual: advanced.Count);
            Assert.AreEqual(expected: DisplayStyle.None, actual: advanced[index: 0].style.display.value,
                message: "One Thinking track per form: the Advanced copy keeps the draft value but is not shown.");
        }

        [Test]
        public void ThinkingSlider_ViewRestoreAndRefreshPreserveExplicitModesAndDraft()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.Add(endpointId: "b", displayName: "B");
            controller.GetEndpoints()[index: 0].Descriptor.ReasoningEffort = LlmReasoningEffort.None;
            controller.GetEndpoints()[index: 1].Descriptor.ReasoningEffort = LlmReasoningEffort.Max;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            HubReasoningEffortField quick =
                (HubReasoningEffortField)Field(target: page, name: "_thinking").GetValue(obj: page);
            HubReasoningEffortField advanced =
                (HubReasoningEffortField)Field(target: page, name: "_endpointReasoningEffort").GetValue(obj: page);
            int changes = 0;
            quick.RegisterValueChangedCallback(_ => changes++);
            advanced.RegisterValueChangedCallback(_ => changes++);
            Invoke(target: page, method: "LoadEndpointById", "a");
            Assert.AreEqual(expected: "None", actual: quick.value);
            Assert.AreEqual(expected: "None", actual: advanced.value);
            Text(page: page, name: "_endpointModel").value = "unapplied-draft";
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-draft-key";
            advanced.SetValueWithoutNotify(newValue: "Minimal");
            Invoke(target: page, method: "RefreshEndpointManagement");
            Assert.AreEqual(expected: "Minimal", actual: advanced.value);
            Assert.AreEqual(expected: "unapplied-draft", actual: Text(page: page, name: "_endpointModel").value);
            Assert.AreEqual(expected: "synthetic-draft-key",
                actual: Text(page: page, name: "_endpointSessionKey").value);
            Assert.AreEqual(expected: LlmReasoningEffort.None,
                actual: controller.GetEndpoints()[index: 0].Descriptor.ReasoningEffort);
            Invoke(target: page, method: "LoadEndpointById", "b");
            Assert.AreEqual(expected: "Max", actual: quick.value);
            Assert.AreEqual(expected: "Max", actual: advanced.value);
            Assert.AreEqual(expected: 0, actual: changes);
            Assert.IsEmpty(collection: controller.SaveTokens);
            Assert.IsTrue(condition: root.Query<DropdownField>().ToList()
                .Exists(field => field.label == "Reasoning dialect"));
        }

        [Test]
        public void AdvancedEffortSlider_ChangesDraftAndQuickDisplayWithoutApplying()
        {
            RequireGraphicsDevice();
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.GetEndpoints()[index: 0].Descriptor.ReasoningEffort = LlmReasoningEffort.None;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            EndpointEditorHostWindow window = ScriptableObject.CreateInstance<EndpointEditorHostWindow>();
            try
            {
                EditorWindowTestShow.Show(window: window);
                window.rootVisualElement.Add(child: (VisualElement)page.CreatePageContent());
                Invoke(target: page, method: "LoadEndpointById", "a");
                Text(page: page, name: "_endpointModel").value = "draft-model";
                HubReasoningEffortField advanced =
                    (HubReasoningEffortField)Field(target: page, name: "_endpointReasoningEffort").GetValue(obj: page);
                advanced.value = "Max";
                Assert.AreEqual(expected: "Max",
                    actual: ((HubReasoningEffortField)Field(target: page, name: "_thinking").GetValue(obj: page))
                    .value);
                Assert.AreEqual(expected: LlmReasoningEffort.Max, actual: ReadEndpoint(page: page).ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningEffort.None,
                    actual: controller.GetEndpoints()[index: 0].Descriptor.ReasoningEffort);
                Assert.IsTrue(condition: (bool)Field(target: page, name: "_thinkingNeedsSave").GetValue(obj: page));
                Assert.AreEqual(expected: "draft-model", actual: Text(page: page, name: "_endpointModel").value);
                Assert.IsEmpty(collection: controller.SaveTokens);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: window);
            }
        }

        [Test]
        public void EndpointDiscovery_SelectionChangesDraft_AndSwitchingEndpointDropsOldSuggestions()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.Add(endpointId: "b", displayName: "B");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "a");
            DropdownField picker = (DropdownField)Field(target: page, name: "_endpointModelPicker").GetValue(obj: page);
            picker.choices = new List<string> { "Choose", "gpt-6.1-terra" };
            Invoke(target: page, method: "PickEndpointModel", "gpt-6.1-terra");
            Assert.AreEqual(expected: "gpt-6.1-terra", actual: Text(page: page, name: "_endpointModel").value);
            Invoke(target: page, method: "LoadEndpointById", "b");
            Assert.AreEqual(expected: DisplayStyle.None, actual: picker.style.display.value);
            CollectionAssert.DoesNotContain(collection: picker.choices, actual: "gpt-6.1-terra");
        }

        [Test]
        public void SavedEndpoints_UseOneModelEditor_AndSelectBothChatsOnSave()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            LlmEndpointDescriptor saved = controller.GetEndpoints()[index: 0].Descriptor;
            saved.Kind = LlmEndpointKind.HttpOpenAi;
            saved.BaseUrl = "https://api.openai.com/v1";
            saved.Model = "old-model";
            saved.Active = true;
            controller.SaveHandler = (endpoint, key, token) =>
            {
                saved.Model = endpoint.Model;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Assert.AreEqual(expected: DisplayStyle.None,
                actual: ((VisualElement)Field(target: page, name: "_legacyBackendGroup").GetValue(obj: page)).style
                .display.value);
            Invoke(target: page, method: "LoadEndpointById", "cloud");
            Text(page: page, name: "_endpointModel").value = "gpt-6.1-terra";
            ((Toggle)Field(target: page, name: "_endpointUseForChat").GetValue(obj: page)).value = true;
            Invoke(target: page, method: "SaveEndpoint");

            Assert.AreEqual(expected: "cloud", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.AreEqual(expected: "cloud",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat));
            Assert.AreEqual(expected: "cloud",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            StringAssert.Contains(expected: "gpt-6.1-terra",
                actual: ((Label)Field(target: page, name: "_savedEndpointSummary").GetValue(obj: page)).text);
            Assert.AreEqual(expected: "gpt-6.1-terra", actual: Text(page: page, name: "_endpointModel").value);
        }

        [Test]
        public void SavedEndpointSelection_LoadsItsModel_AndReturnsToHostDefaultExplicitly()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            controller.GetEndpoints()[index: 0].Descriptor.Model = "gpt-6.1-terra";
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            DropdownField picker = (DropdownField)Field(target: page, name: "_savedEndpointPicker").GetValue(obj: page);
            Invoke(target: page, method: "SelectSavedEndpoint", picker.choices[index: 1]);
            Assert.AreEqual(expected: "gpt-6.1-terra", actual: Text(page: page, name: "_endpointModel").value);
            Assert.AreEqual(expected: "cloud",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Invoke(target: page, method: "SelectSavedEndpoint", picker.choices[index: 0]);
            Assert.AreEqual(expected: "", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.AreEqual(expected: "", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat));
        }

        [TestCase(true, false, false, 0, "New", "New draft, not saved.")]
        [TestCase(true, false, false, 2, "New", "New draft, not saved.")]
        [TestCase(true, true, false, 2, "Incomplete",
            "New draft, not saved. Missing: a name, a model.")]
        [TestCase(false, false, false, 0, "Saved", "Saved.")]
        [TestCase(false, true, false, 0, "Changed", "Unsaved changes.")]
        [TestCase(false, true, false, 1, "Incomplete",
            "Unsaved changes. Missing: a name.")]
        [TestCase(true, true, true, 2, "Busy", "Working...")]
        public void DraftState_NeverCallsANewOrIncompleteDraftSaved(bool isNew, bool dirty, bool busy, int missing,
            string expectedState, string text)
        {
            HubSettingsPage.EndpointDraftState expected = (HubSettingsPage.EndpointDraftState)Enum.Parse(
                enumType: typeof(HubSettingsPage.EndpointDraftState), value: expectedState);
            List<string> parts = new List<string> { "a name", "a model" }.GetRange(index: 0, count: missing);
            Assert.AreEqual(expected: expected, actual: HubSettingsPage.DescribeEndpointDraft(isNew: isNew,
                dirty: dirty, busy: busy, missing: parts, text: out string actual));
            Assert.AreEqual(expected: text, actual: actual);
            Assert.AreEqual(expected: "coreai-hub-draft-state--" + expected.ToString().ToLowerInvariant(),
                actual: HubSettingsPage.DraftStateClass(state: expected));
        }

        [Test]
        public void ProviderTemplates_KeepKeysOptionalForLocalAndHostedDrafts()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "existing", displayName: "Existing");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Label state = root.Q<Label>(name: HubSettingsPage.DraftStateName);
            Label hint = root.Q<Label>(name: "coreai-endpoint-template-hint");

            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved.", actual: state.text,
                message: "An untouched new endpoint is neither Saved nor a list of errors.");
            Assert.IsTrue(condition: state.ClassListContains(cls: "coreai-hub-draft-state--new"));
            Text(page: page, name: "_endpointName").value = "Typed";
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved. Missing: the base URL, a model.", actual: state.text,
                message: "From the first edit the line lists what is missing.");
            Assert.IsTrue(condition: state.ClassListContains(cls: "coreai-hub-draft-state--incomplete"));

            Invoke(target: page, method: "BeginProviderEndpoint", "LM Studio (local)");
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved. Missing: a model.", actual: state.text);
            Assert.IsTrue(condition: state.ClassListContains(cls: "coreai-hub-draft-state--incomplete"));
            Assert.AreEqual(expected: "http://127.0.0.1:1234/v1", actual: Text(page: page, name: "_endpointBaseUrl").value);
            StringAssert.Contains(expected: "No key is needed", actual: hint.text);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: hint.style.display.value);
            Text(page: page, name: "_endpointModel").value = "qwen-local";
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved.", actual: state.text,
                message: "A keyless local server is complete without a key.");
            Assert.IsTrue(condition: state.ClassListContains(cls: "coreai-hub-draft-state--new"));

            Invoke(target: page, method: "BeginProviderEndpoint", "OpenRouter");
            Text(page: page, name: "_endpointModel").value = "openai/gpt-6";
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved.", actual: state.text);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: ReadEndpoint(page: page).ReasoningDialect);
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-openrouter-key";
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "New draft, not saved.", actual: state.text);
            Assert.AreEqual(expected: "Save and use", actual: root.Q<Button>(name: "coreai-settings-save").text);
            Assert.IsEmpty(collection: controller.SaveTokens, message: "A template never saves by itself.");
        }

        [Test]
        public void ProviderTemplates_AreHostDataThePickerFollowsAtRuntime()
        {
            SynchronizationContext previous = SynchronizationContext.Current;
            // WHY a context: catalog changes reach the page through its UI context, as they do in a player.
            SynchronizationContext.SetSynchronizationContext(syncContext: new SynchronizationContext());
            try
            {
                ProviderTemplatesFollowTheCatalog();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
            }
        }

        private void ProviderTemplatesFollowTheCatalog()
        {
            FakeRoutingController controller = new();
            LlmProviderTemplateCatalog catalog = new(templates: new[]
            {
                new LlmProviderTemplate(id: "studio", displayName: "Studio gateway", baseUrl: "https://gw.example.test/v1",
                    hint: "Use the studio gateway key.")
            });
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller)
                { ProviderTemplates = catalog });
            VisualElement root = (VisualElement)page.CreatePageContent();
            DropdownField picker = root.Q<DropdownField>(name: "coreai-endpoint-provider-template");
            CollectionAssert.AreEqual(expected: new[] { "Choose a provider...", "Studio gateway" },
                actual: picker.choices);
            catalog.AddOrReplace(template: new LlmProviderTemplate(id: "local", displayName: "Local box",
                baseUrl: "http://192.168.1.10:8080/v1", requiresApiKey: false));
            CollectionAssert.Contains(collection: picker.choices, actual: "Local box",
                message: "A template added at runtime appears without rebuilding the page.");
            catalog.Remove(id: "studio");
            CollectionAssert.DoesNotContain(collection: picker.choices, actual: "Studio gateway");
            Invoke(target: page, method: "BeginProviderEndpoint", "Local box");
            Assert.AreEqual(expected: "http://192.168.1.10:8080/v1",
                actual: Text(page: page, name: "_endpointBaseUrl").value);
            page.OnDestroyed();
            catalog.AddOrReplace(template: new LlmProviderTemplate(id: "late", displayName: "Late", baseUrl: ""));
            CollectionAssert.DoesNotContain(collection: picker.choices, actual: "Late",
                message: "A destroyed page no longer follows the catalog.");
        }

        [Test]
        public void EndpointsList_MarksTheUnsavedDraftTheEditedRowAndInactiveRows()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "a", displayName: "A");
            controller.Add(endpointId: "b", displayName: "B");
            controller.GetEndpoints()[index: 1].Descriptor.Active = false;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "a");
            page.SelectTab(tab: "Endpoints");
            Assert.IsTrue(condition: root.Q(name: "coreai-endpoint-row-a")
                .ClassListContains(cls: "coreai-hub-endpoint-row--editing"));
            Assert.IsTrue(condition: root.Q(name: "coreai-endpoint-row-b")
                .ClassListContains(cls: "coreai-hub-endpoint-row--inactive"));
            Assert.IsNull(anObject: root.Q(name: "coreai-endpoint-row-draft"));

            Invoke(target: page, method: "BeginNewEndpoint");
            Text(page: page, name: "_endpointName").value = "My proxy";
            page.SelectTab(tab: "Endpoints");
            VisualElement draft = root.Q(name: "coreai-endpoint-row-draft");
            Assert.IsNotNull(anObject: draft, message: "An unsaved draft is listed, marked as a draft.");
            StringAssert.StartsWith(expected: "Draft, not saved: My proxy", actual: draft.Q<Label>().text);
            Assert.AreEqual(expected: 2, actual: controller.GetEndpoints().Count, message: "Listing a draft saves nothing.");
            Button resume = draft.Query<Button>().ToList().Find(button => button.text == "Continue editing");
            Assert.IsNotNull(anObject: resume);
        }

        /// <summary>
        /// The owner's flow (2026-11-18): fresh storage, the page on the host default, the player types address, key
        /// and model, leaves the name empty and presses the ONE primary action. Both chats must then use exactly that
        /// endpoint (the Hub chat's role and the player's agent, which the in-world chat runs), and the page must say
        /// so at the top. Before this change the form looked like the configuration in use while the chats kept the
        /// dead host default.
        /// </summary>
        [Test]
        public void OnePath_FreshStorage_TypedEndpointAndOnePress_IsWhatBothChatsUse()
        {
            FakeRoutingController controller = SavingController(out List<(LlmEndpointDescriptor, string)> saves);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Label chatsUse = root.Q<Label>(name: HubSettingsPage.ChatsUseName);
            Label formNote = root.Q<Label>(name: HubSettingsPage.FormNoteName);
            StringAssert.StartsWith(expected: "Agent uses: the host default", actual: chatsUse.text);
            Invoke(target: page, method: "UpdateSaveState");
            StringAssert.StartsWith(expected: "The form below is a new endpoint.", actual: formNote.text,
                message: "A filled form that the chats do not use says so in plain words.");

            Text(page: page, name: "_endpointBaseUrl").value = "https://api.example.test/v1";
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-acceptance-key";
            Text(page: page, name: "_endpointModel").value = "example-model";
            Invoke(target: page, method: "UpdateSaveState");
            Button primary = root.Q<Button>(name: "coreai-settings-save");
            Assert.AreEqual(expected: "Save and use", actual: primary.text, message: "One primary action, named for what it does.");
            Assert.IsTrue(condition: primary.enabledSelf);

            Invoke(target: page, method: "SaveEndpoint");

            Assert.AreEqual(expected: 1, actual: saves.Count);
            (LlmEndpointDescriptor saved, string key) = saves[index: 0];
            Assert.AreEqual(expected: "https://api.example.test/v1", actual: saved.BaseUrl);
            Assert.AreEqual(expected: "example-model", actual: saved.Model);
            Assert.AreEqual(expected: "synthetic-acceptance-key", actual: key, message: "The typed key goes with it.");
            Assert.AreEqual(expected: "api.example.test - example-model", actual: saved.DisplayName,
                message: "No name typed: a readable one is derived, Save is never blocked for it.");
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                Assert.AreEqual(expected: saved.EndpointId, actual: controller.GetProfileForRole(roleId: role),
                    message: "Both chats resolve to the saved endpoint: " + role);
            Assert.AreEqual(expected: saved.EndpointId, actual: page.ChatsUseEndpointId());
            StringAssert.StartsWith(expected: "Agent uses: api.example.test - example-model", actual: chatsUse.text);
            StringAssert.Contains(expected: "example-model", actual: chatsUse.text);
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: "", actual: formNote.text, message: "The form is now what the chats use.");
        }

        /// <summary>
        /// Storage carried over from an older build: a saved default with a key the server rejects serves the chats.
        /// The player picks the host default (or + New), fills the form and presses the primary action: the fresh
        /// endpoint replaces the stale one for both chats.
        /// </summary>
        [Test]
        public void OnePath_StaleDefaultWithARejectedKey_IsReplacedByTheFreshEndpointForBothChats()
        {
            FakeRoutingController controller = SavingController(out List<(LlmEndpointDescriptor, string)> saves);
            controller.Add(endpointId: "old", displayName: "old");
            LlmEndpointDescriptor old = controller.GetEndpoints()[index: 0].Descriptor;
            old.Kind = LlmEndpointKind.HttpOpenAi;
            old.BaseUrl = "https://api.example.test/v1";
            old.Model = "old-model";
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                controller.AssignProfileToRole(roleId: role, profileId: "old");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            StringAssert.StartsWith(expected: "Agent uses: old", actual: root.Q<Label>(name: HubSettingsPage.ChatsUseName).text);

            Invoke(target: page, method: "BeginNewEndpoint");
            Text(page: page, name: "_endpointBaseUrl").value = "https://api.example.test/v1";
            Text(page: page, name: "_endpointSessionKey").value = "synthetic-fresh-key";
            Text(page: page, name: "_endpointModel").value = "fresh-model";
            Invoke(target: page, method: "UpdateSaveState");
            StringAssert.Contains(expected: "keep using 'old'",
                actual: root.Q<Label>(name: HubSettingsPage.FormNoteName).text);
            Invoke(target: page, method: "SaveEndpoint");

            (LlmEndpointDescriptor saved, string key) = saves[index: 0];
            Assert.AreEqual(expected: "synthetic-fresh-key", actual: key);
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                Assert.AreEqual(expected: saved.EndpointId, actual: controller.GetProfileForRole(roleId: role), message: role);
            StringAssert.StartsWith(expected: "Agent uses: api.example.test - fresh-model",
                actual: root.Q<Label>(name: HubSettingsPage.ChatsUseName).text);
        }

        [Test]
        public void OnePath_DeleteTheEndpointInUse_AsksOnce_ThenSaysWhatTheChatsUse()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "gone", displayName: "Gone");
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                controller.AssignProfileToRole(roleId: role, profileId: "gone");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "gone");
            Invoke(target: page, method: "UpdateSaveState");
            Button delete = root.Q<Button>(name: "coreai-settings-delete");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: delete.style.display.value);

            Invoke(target: page, method: "DeleteEditedEndpoint");
            Assert.AreEqual(expected: "Confirm?", actual: delete.text, message: "The first press only asks.");
            Assert.IsEmpty(collection: controller.Removed);
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                controller.AssignProfileToRole(roleId: role, profileId: "");
            Invoke(target: page, method: "DeleteEditedEndpoint");

            CollectionAssert.AreEqual(expected: new[] { "gone" }, actual: controller.Removed);
            Label status = (Label)Field(target: page, name: "_endpointOperationStatus").GetValue(obj: page);
            StringAssert.StartsWith(expected: "Removed 'Gone'. Agent uses: the host default", actual: status.text);
            Assert.AreEqual(expected: "Delete", actual: delete.text);
        }

        [TestCase(false, false, false, true, 0, "Save and use", "Save")]
        [TestCase(false, true, true, true, 0, "Save", "Save")]
        [TestCase(false, false, true, true, 0, "Saved", "Nothing")]
        [TestCase(false, true, false, false, 0, "Save", "Save")]
        [TestCase(false, true, false, true, 1, "Missing: a model", "Missing")]
        [TestCase(true, true, false, true, 0, "Saving...", "Busy")]
        public void PrimaryAction_SaysWhatItDoes(bool busy, bool dirty, bool serves, bool useOnSave, int missing,
            string text, string expectedAction)
        {
            HubSettingsPage.PrimaryAction expected = (HubSettingsPage.PrimaryAction)Enum.Parse(
                enumType: typeof(HubSettingsPage.PrimaryAction), value: expectedAction);
            List<string> parts = new List<string> { "a model" }.GetRange(index: 0, count: missing);
            Assert.AreEqual(expected: expected, actual: HubSettingsPage.DescribePrimaryAction(busy: busy, dirty: dirty,
                serves: serves, useOnSave: useOnSave, missing: parts, text: out string actual));
            Assert.AreEqual(expected: text, actual: actual);
        }

        [Test]
        public void FormNote_SaysWhetherTheFormIsWhatTheChatsUse()
        {
            StringAssert.Contains(expected: "keep using 'x' (https://h/v1) until you press Save and use",
                actual: HubSettingsPage.DescribeFormUse(isNew: true, dirty: true, serves: false,
                    chatsUse: "'x' (https://h/v1)"));
            StringAssert.StartsWith(expected: "The Agent uses the host default. Save and use switches the Agent",
                actual: HubSettingsPage.DescribeFormUse(isNew: false, dirty: false, serves: false, chatsUse: ""));
            Assert.AreEqual(expected: "", actual: HubSettingsPage.DescribeFormUse(isNew: false, dirty: false,
                serves: true, chatsUse: "'x'"));
            StringAssert.StartsWith(expected: "Unsaved changes", actual: HubSettingsPage.DescribeFormUse(isNew: false,
                dirty: true, serves: true, chatsUse: "'x'"));
        }

        [Test]
        public void InlineWarnings_NoModelFromTheField_NoKeyOnlyAfterTheServerRefusedIt()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "warning-cloud", displayName: "Cloud");
            CoreAiDeviceKeys.Forget(id: "warning-cloud");
            LlmEndpointDescriptor cloud = controller.GetEndpoints()[index: 0].Descriptor;
            cloud.Kind = LlmEndpointKind.HttpOpenAi;
            cloud.BaseUrl = "https://api.example.test/v1";
            cloud.Model = "";
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "warning-cloud");
            Invoke(target: page, method: "UpdateSaveState");
            Label model = root.Q<Label>(name: "coreai-settings-model-warning");
            Label key = root.Q<Label>(name: "coreai-settings-key-warning");
            StringAssert.StartsWith(expected: "No model chosen", actual: model.text);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: model.style.display.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: key.style.display.value,
                message: "No host list decides that a key is needed: only a refusal from this server does.");
            StringAssert.StartsWith(expected: "Missing: a model", actual: root.Q<Button>(name: "coreai-settings-save").text);

            Field(target: page, name: "_keyRefusedAt").SetValue(obj: page, value: "https://api.example.test/v1");
            Invoke(target: page, method: "UpdateSaveState");
            StringAssert.StartsWith(expected: "No key: this server refused", actual: key.text);
            Text(page: page, name: "_endpointModel").value = "picked";
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreEqual(expected: DisplayStyle.None, actual: model.style.display.value);
        }

        private static FakeRoutingController SavingController(out List<(LlmEndpointDescriptor, string)> saves)
        {
            FakeRoutingController controller = new();
            List<(LlmEndpointDescriptor, string)> recorded = new();
            saves = recorded;
            controller.SaveHandler = (endpoint, key, _) =>
            {
                recorded.Add(item: (endpoint, key));
                controller.Add(endpointId: endpoint.EndpointId, displayName: endpoint.DisplayName);
                LlmEndpointSnapshot snapshot = controller.GetEndpoints()[index: controller.GetEndpoints().Count - 1];
                snapshot.Descriptor = endpoint;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true, message: "Saved and ready.",
                    endpoint: snapshot));
            };
            return controller;
        }

        [Test]
        public void SaveAndUse_ActivatesAndRoutesAnEditedEndpoint_KeepingItsIdAndKey()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            controller.Add(endpointId: "spare", displayName: "Spare");
            foreach (LlmEndpointSnapshot snapshot in controller.GetEndpoints())
            {
                snapshot.Descriptor.Kind = LlmEndpointKind.HttpOpenAi;
                snapshot.Descriptor.BaseUrl = "https://api.example.test/v1";
                snapshot.Descriptor.Model = "model-" + snapshot.Descriptor.EndpointId;
            }

            LlmEndpointDescriptor spare = controller.GetEndpoints()[index: 1].Descriptor;
            spare.Active = false;
            controller.AssignProfileToRole(roleId: "*", profileId: "cloud");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.SmartChat, profileId: "cloud");
            controller.SeedKey(endpointId: "spare", key: "synthetic-spare-key");
            LlmEndpointDescriptor submitted = null;
            string submittedKey = null;
            controller.SaveHandler = (endpoint, key, _) =>
            {
                submitted = endpoint;
                submittedKey = key;
                spare.Active = endpoint.Active;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "spare");
            Text(page: page, name: "_endpointBaseUrl").value = "https://api.example.test/v2";
            Text(page: page, name: "_endpointSessionKey").value = "";
            Invoke(target: page, method: "UpdateSaveState");
            Button saveAndUse = root.Q<Button>(name: "coreai-settings-save");
            Assert.AreEqual(expected: "Save and use", actual: saveAndUse.text,
                message: "A saved endpoint that does not serve the chat: the primary action switches them.");
            Assert.IsTrue(condition: saveAndUse.enabledSelf);

            Invoke(target: page, method: "SaveAndUse");

            Assert.AreEqual(expected: "spare", actual: submitted.EndpointId);
            Assert.IsTrue(condition: submitted.Active);
            Assert.AreEqual(expected: "https://api.example.test/v2", actual: submitted.BaseUrl);
            Assert.AreEqual(expected: "synthetic-spare-key", actual: submittedKey);
            Assert.AreEqual(expected: 2, actual: controller.GetEndpoints().Count);
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.SmartChat, BuiltInAgentRoleIds.Agent })
                Assert.AreEqual(expected: "spare", actual: controller.GetProfileForRole(roleId: role));
            Invoke(target: page, method: "UpdateSaveState");
            Assert.AreNotEqual(expected: "Save and use", actual: saveAndUse.text,
                message: "Once it serves the chat, Save alone is enough.");
        }

        [Test]
        public void CurrentView_EditingTheChatEndpointKeepsItsIdKeyRoutesAndAdvancedRows()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            controller.Add(endpointId: "specialist", displayName: "Specialist");
            LlmEndpointDescriptor cloud = controller.GetEndpoints()[index: 0].Descriptor;
            cloud.Kind = LlmEndpointKind.HttpOpenAi;
            cloud.BaseUrl = "https://api.example.test/v1";
            cloud.Model = "example-model";
            cloud.Active = true;
            cloud.ToolChannel = LlmToolChannel.Text;
            cloud.ExtraBodyJson = "{\"provider\":{\"sort\":\"price\"}}";
            cloud.ReasoningMode = LlmReasoningMode.Disabled;
            controller.AssignProfileToRole(roleId: "*", profileId: "cloud");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.SmartChat, profileId: "cloud");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.Agent, profileId: "specialist");
            controller.SeedKey(endpointId: "cloud", key: "synthetic-cloud-key");
            LlmEndpointDescriptor submitted = null;
            string submittedKey = null;
            controller.SaveHandler = (endpoint, key, _) =>
            {
                submitted = endpoint;
                submittedKey = key;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "cloud");
            Assert.AreEqual(expected: "Cloud", actual: Text(page: page, name: "_endpointName").value,
                message: "The editor shows the selected default endpoint.");
            Assert.AreEqual(expected: "Text",
                actual: root.Q<DropdownField>(name: "coreai-endpoint-option-tool-channel").value);
            Assert.AreEqual(expected: cloud.ExtraBodyJson,
                actual: root.Q<TextField>(name: "coreai-endpoint-option-extra-body").value);
            StringAssert.Contains(expected: "Reasoning mode: Disabled",
                actual: root.Q<Label>(name: "coreai-endpoint-readonly").text,
                message: "Settings the form cannot edit are shown, read only.");

            root.Q<TextField>(name: "coreai-endpoint-option-request-timeout").value = "90";
            ((IntegerField)Field(target: page, name: "_endpointContextWindow").GetValue(obj: page)).value = 8192;
            Invoke(target: page, method: "SaveEndpoint");

            Assert.AreEqual(expected: "cloud", actual: submitted.EndpointId);
            Assert.AreEqual(expected: "synthetic-cloud-key", actual: submittedKey);
            Assert.AreEqual(expected: 90, actual: submitted.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 8192, actual: submitted.ContextWindowTokens);
            Assert.AreEqual(expected: LlmToolChannel.Text, actual: submitted.ToolChannel);
            Assert.AreEqual(expected: cloud.ExtraBodyJson, actual: submitted.ExtraBodyJson);
            Assert.AreEqual(expected: LlmReasoningMode.Disabled, actual: submitted.ReasoningMode);
            Assert.AreEqual(expected: "cloud", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.AreEqual(expected: "specialist",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent),
                message: "Saving from Current keeps an agent routed elsewhere.");
            CoreAiDeviceKeys.ResetSession();
            Assert.AreEqual(expected: "synthetic-cloud-key", actual: controller.GetKey(endpointId: "cloud"));
        }

        [Test]
        public void ApiSurfaceRow_LoadsSavesAndResets_KeepingIdentityKeyAndRoutes()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "openai", displayName: "OpenAI");
            controller.Add(endpointId: "specialist", displayName: "Specialist");
            LlmEndpointDescriptor openAi = controller.GetEndpoints()[index: 0].Descriptor;
            openAi.Kind = LlmEndpointKind.HttpOpenAi;
            openAi.BaseUrl = "https://api.openai.com/v1";
            openAi.Model = "gpt-6.1-terra";
            openAi.Active = true;
            openAi.ApiSurface = LlmApiSurface.Responses;
            controller.AssignProfileToRole(roleId: "*", profileId: "openai");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.SmartChat, profileId: "openai");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.Agent, profileId: "specialist");
            controller.SeedKey(endpointId: "openai", key: "synthetic-openai-key");
            LlmEndpointDescriptor submitted = null;
            string submittedKey = null;
            controller.SaveHandler = (endpoint, key, _) =>
            {
                submitted = endpoint;
                submittedKey = key;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "openai");
            DropdownField surface = root.Q<DropdownField>(name: "coreai-endpoint-option-api-surface");
            Assert.IsNotNull(anObject: surface);
            CollectionAssert.AreEqual(expected: Enum.GetNames(enumType: typeof(LlmApiSurface)), actual: surface.choices);
            Assert.AreEqual(expected: "API surface", actual: surface.label);
            Assert.AreEqual(expected: "Responses", actual: surface.value, message: "Loaded from the endpoint.");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: surface.style.display.value);
            Label hint = root.Q<Label>(name: "coreai-endpoint-option-api-surface-hint");
            // WHY this text: the surface is now sticky per endpoint and model (OpenAiApiSurfaceResolver).
            Assert.AreEqual(expected: "Auto defaults to Chat Completions on undeclared endpoints.", actual: hint.text);
            VisualElement advanced = (VisualElement)Field(target: page, name: "_endpointAdvanced").GetValue(obj: page);
            VisualElement dialect = (VisualElement)Field(target: page, name: "_endpointReasoningDialect").GetValue(obj: page);
            Assert.Less(arg1: advanced.IndexOf(element: dialect),
                arg2: advanced.IndexOf(element: root.Q(name: "coreai-endpoint-options")),
                message: "The API surface row follows the reasoning dialect.");
            StringAssert.DoesNotContain(expected: "Api surface", actual: root.Q<Label>(name: "coreai-endpoint-readonly").text);

            surface.value = "ChatCompletions";
            Invoke(target: page, method: "SaveEndpoint");
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions, actual: submitted.ApiSurface);
            Assert.AreEqual(expected: "openai", actual: submitted.EndpointId);
            Assert.AreEqual(expected: "synthetic-openai-key", actual: submittedKey);
            Assert.AreEqual(expected: "openai", actual: controller.GetProfileForRole(roleId: "*"));
            Assert.AreEqual(expected: "specialist",
                actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            Assert.AreEqual(expected: 2, actual: controller.GetEndpoints().Count);

            Invoke(target: page, method: "BeginNewEndpoint");
            Assert.AreEqual(expected: "Auto", actual: surface.value, message: "A new draft starts at Auto.");
            Assert.AreEqual(expected: LlmApiSurface.Auto, actual: ReadEndpoint(page: page).ApiSurface);
            ((DropdownField)Field(target: page, name: "_endpointKind").GetValue(obj: page))
                .SetValueWithoutNotify(newValue: "Offline");
            Invoke(target: page, method: "RefreshEndpointEditorVisibility");
            Assert.AreEqual(expected: DisplayStyle.None, actual: surface.style.display.value,
                message: "Only HTTP endpoints have an API surface.");
            Assert.AreEqual(expected: DisplayStyle.None, actual: hint.style.display.value);
        }

        [Test]
        public void AdvancedRows_ValidateBeforeSaving_AndAHostRowAppearsAndLeavesAtRuntime()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            LlmEndpointDescriptor cloud = controller.GetEndpoints()[index: 0].Descriptor;
            cloud.Kind = LlmEndpointKind.HttpOpenAi;
            cloud.BaseUrl = "https://api.example.test/v1";
            cloud.Model = "example-model";
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "cloud");
            Label status = root.Q<Label>(name: "coreai-endpoint-operation-status");

            root.Q<TextField>(name: "coreai-endpoint-option-request-timeout").value = "soon";
            Invoke(target: page, method: "SaveEndpoint");
            StringAssert.Contains(expected: "Total request timeout (s) must be empty or a whole number", actual: status.text);
            Assert.IsEmpty(collection: controller.SaveTokens, message: "An invalid row blocks Save.");
            root.Q<TextField>(name: "coreai-endpoint-option-request-timeout").value = "";
            root.Q<TextField>(name: "coreai-endpoint-option-extra-body").value = "[1, 2]";
            Invoke(target: page, method: "SaveEndpoint");
            StringAssert.Contains(expected: "one JSON object", actual: status.text);
            root.Q<TextField>(name: "coreai-endpoint-option-extra-body").value = "";
            Assert.IsNull(anObject: ReadEndpoint(page: page).RequestTimeoutSeconds, message: "Empty inherits the host value.");

            Label summary = root.Q<Label>(name: "coreai-endpoint-readonly");
            StringAssert.Contains(expected: "Decision protocol: None", actual: summary.text);
            page.AddEndpointOption(row: HubEndpointOptionRow.ForEnum<LlmDecisionProtocol>(id: "decision",
                label: "Decision protocol", propertyName: nameof(LlmEndpointDescriptor.DecisionProtocol),
                get: endpoint => endpoint.DecisionProtocol, set: (endpoint, value) => endpoint.DecisionProtocol = value));
            DropdownField decision = root.Q<DropdownField>(name: "coreai-endpoint-option-decision");
            Assert.IsNotNull(anObject: decision, message: "A host row renders at once.");
            StringAssert.DoesNotContain(expected: "Decision protocol", actual: summary.text,
                message: "A field with a row is no longer listed as read only.");
            Assert.IsTrue(condition: page.RemoveEndpointOption(id: "decision"));
            Assert.IsNull(anObject: root.Q<DropdownField>(name: "coreai-endpoint-option-decision"));
            StringAssert.Contains(expected: "Decision protocol: None", actual: summary.text);
        }

        [Test]
        public void EndpointDiscovery_PutsTheCurrentModelFirst_FiltersALongList_AndResetsForANewServer()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "router", displayName: "Router");
            LlmEndpointDescriptor router = controller.GetEndpoints()[index: 0].Descriptor;
            router.Kind = LlmEndpointKind.HttpOpenAi;
            router.BaseUrl = "https://openrouter.ai/api/v1";
            router.Model = "zeta/custom-model";
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "router");
            List<string> models = new() { "zeta/custom-model" };
            for (int index = 0; index < 30; index++) models.Add(item: "vendor/model-" + index);
            models.Add(item: "anthropic/claude-sonnet-5-5");
            object discovery = Field(target: page, name: "_endpointDiscovery").GetValue(obj: page);
            discovery.GetType().GetMethod(name: "SetResult").Invoke(obj: discovery, parameters: new object[]
                { new CoreAiModelListResult(ok: true, models: models, error: ""), "zeta/custom-model", null });
            DropdownField picker = (DropdownField)Field(target: page, name: "_endpointModelPicker").GetValue(obj: page);
            TextField filter = root.Q<TextField>(name: "coreai-endpoint-model-filter");
            // WHY offered and not first: the picker is in the arranger's order (newest first, grouped by vendor), and
            // the current model is always offered.
            CollectionAssert.Contains(collection: picker.choices, actual: "zeta/custom-model");
            CollectionAssert.Contains(collection: picker.choices, actual: "anthropic/claude-sonnet-5-5");
            Assert.AreEqual(expected: "zeta/custom-model", actual: picker.value, message: "The current model stays selected.");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: filter.style.display.value);
            discovery.GetType().GetMethod(name: "Apply").Invoke(obj: discovery, parameters: new object[] { "claude" });
            CollectionAssert.AreEqual(expected: new[] { "[ Select a model… (1 of 32) ]", "anthropic/claude-sonnet-5-5" },
                actual: picker.choices);
            Invoke(target: page, method: "PickEndpointModel", picker.choices[index: 0]);
            Assert.AreEqual(expected: "zeta/custom-model", actual: Text(page: page, name: "_endpointModel").value,
                message: "The prompt is never copied as a model.");
            Invoke(target: page, method: "PickEndpointModel", "anthropic/claude-sonnet-5-5");
            Assert.AreEqual(expected: "anthropic/claude-sonnet-5-5", actual: Text(page: page, name: "_endpointModel").value);
            Invoke(target: page, method: "ResetEndpointModelPicker");
            Assert.AreEqual(expected: DisplayStyle.None, actual: picker.style.display.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: filter.style.display.value);
            CollectionAssert.DoesNotContain(collection: picker.choices, actual: "anthropic/claude-sonnet-5-5",
                message: "Suggestions belong to the server that sent them.");
        }

        [Test]
        public void DecideRemoveAction_CommitsOnlyForTheArmedEndpoint()
        {
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Arm,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: "", clickedEndpointId: "a"));
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Commit,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: "a", clickedEndpointId: "a"));
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Arm,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: "a", clickedEndpointId: "b"));
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Arm,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: "a", clickedEndpointId: ""));
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Arm,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: "", clickedEndpointId: ""));
            Assert.AreEqual(expected: HubSettingsPage.RemoveAction.Arm,
                actual: HubSettingsPage.DecideRemoveAction(armedEndpointId: null, clickedEndpointId: null));
        }

        [Test]
        public void EndpointList_Rebuild_KeepsTheArmedRowLabelledConfirm()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "alpha", displayName: "Alpha");
            controller.Add(endpointId: "beta", displayName: "Beta");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();

            Button armed = RemoveButton(page: page, endpointId: "alpha");
            Invoke(target: page, method: "RemoveEndpointRow", "alpha", "Alpha", armed);
            Assert.AreEqual(expected: "Confirm?", actual: armed.text);

            // A routing Changed notification rebuilds the whole list mid-confirm. The pending id must not
            // survive behind a button labelled "Remove" — that turned the next single click into an
            // unconfirmed delete.
            Invoke(target: page, method: "RefreshEndpointManagement");

            Button rebuilt = RemoveButton(page: page, endpointId: "alpha");
            Assert.AreNotSame(expected: armed, actual: rebuilt, message: "The row button is recreated by the rebuild.");
            Assert.AreEqual(expected: "Confirm?", actual: rebuilt.text);
            Assert.AreEqual(expected: "Remove", actual: RemoveButton(page: page, endpointId: "beta").text);
            Assert.AreSame(expected: rebuilt, actual: PendingRemoveButton(page: page),
                message: "The pending button must track the live row, not the detached one.");
        }

        [Test]
        public void EndpointList_RemovingTheArmedEndpoint_ClearsThePendingState()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "alpha", displayName: "Alpha");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();

            Button remove = RemoveButton(page: page, endpointId: "alpha");
            Invoke(target: page, method: "RemoveEndpointRow", "alpha", "Alpha", remove);
            Invoke(target: page, method: "RemoveEndpointRow", "alpha", "Alpha",
                RemoveButton(page: page, endpointId: "alpha"));

            CollectionAssert.AreEqual(expected: new[] { "alpha" }, actual: controller.Removed);
            Assert.IsNull(anObject: PendingRemoveButton(page: page));
            Assert.AreEqual(expected: "", actual: ArmedEndpointId(page: page));
        }

        [Test]
        public void ModeOption_RoundTripsForEveryExecutionMode()
        {
            foreach (LlmExecutionMode mode in Enum.GetValues(enumType: typeof(LlmExecutionMode)))
                Assert.AreEqual(
                    expected: mode,
                    actual: HubSettingsPage.ResolveSelectedMode(option: HubSettingsPage.ModeToOption(mode: mode),
                        liveMode: mode),
                    message: "Leaving the Mode dropdown untouched must never rewrite the live execution mode.");
        }

        [Test]
        public void ModeOption_StillHonoursAnExplicitDropdownChange()
        {
            Assert.AreEqual(
                expected: LlmExecutionMode.Offline,
                actual: HubSettingsPage.ResolveSelectedMode(
                    option: HubSettingsPage.ModeToOption(mode: LlmExecutionMode.Offline),
                    liveMode: LlmExecutionMode.ClientLimited));
            Assert.AreEqual(
                expected: LlmExecutionMode.ClientOwnedApi,
                actual: HubSettingsPage.ResolveSelectedMode(
                    option: HubSettingsPage.ModeToOption(mode: LlmExecutionMode.ClientOwnedApi),
                    liveMode: LlmExecutionMode.Offline));
            Assert.AreEqual(
                expected: LlmExecutionMode.LocalModel,
                actual: HubSettingsPage.ResolveSelectedMode(
                    option: HubSettingsPage.ModeToOption(mode: LlmExecutionMode.LocalModel),
                    liveMode: LlmExecutionMode.ServerManagedApi));
        }

        [Test]
        public void VisionOption_RoundTripsForEveryVisionMode()
        {
            foreach (VisionSupportMode mode in Enum.GetValues(enumType: typeof(VisionSupportMode)))
                Assert.AreEqual(
                    expected: mode,
                    actual: HubSettingsPage.OptionToVisionMode(option: HubSettingsPage.VisionModeToOption(mode: mode)));
        }

        [Test]
        public void Apply_KeepsClientLimitedMode_WhenTheUserDidNotChangeIt()
        {
            _settings.ConfigureClientLimited(baseUrl: "http://old/v1", key: "key", model: "old-model",
                maxRequestsPerSession: 5, maxPromptChars: 1000);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Query<TextField>().AtIndex(index: 0).value = "http://new/v1";
            root.Query<TextField>().AtIndex(index: 2).value = "new-model";

            Invoke(target: page, method: "Apply");

            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: _settings.ExecutionMode,
                message: "Applying an unrelated field must not downgrade ClientLimited to ClientOwnedApi.");
            Assert.AreEqual(expected: "http://new/v1", actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: "new-model", actual: _settings.ModelName);
        }

        [Test]
        public void Apply_ClientLimited_IsASessionOverride_ThatLeavesTheAssetsOwnFields()
        {
            _settings.ConfigureClientLimited(baseUrl: "http://old/v1", key: "key", model: "old-model",
                maxRequestsPerSession: 5, maxPromptChars: 1000);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Query<TextField>().AtIndex(index: 0).value = "http://new/v1";
            root.Query<TextField>().AtIndex(index: 2).value = "new-model";

            Invoke(target: page, method: "Apply");

            Assert.IsTrue(condition: _settings.HasSessionOverrides, message: "a runtime switch is a session override");
            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: 5, actual: _settings.MaxClientLimitedRequestsPerSession,
                message: "the asset's request cap stays in force");
            _settings.ClearSessionOverrides();
            Assert.AreEqual(expected: "http://old/v1", actual: _settings.ApiBaseUrl,
                message: "the asset itself was not written");
            Assert.AreEqual(expected: "old-model", actual: _settings.ModelName);
            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: _settings.ExecutionMode);
        }

        [Test]
        public void Apply_KeepsServerManagedMode_WhenTheUserDidNotChangeIt()
        {
            _settings.ConfigureServerManagedApi(backendBaseUrl: "http://proxy/v1", model: "old-model",
                backendAuthToken: "token");
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Query<TextField>().AtIndex(index: 2).value = "new-model";

            Invoke(target: page, method: "Apply");

            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: "new-model", actual: _settings.ModelName);
        }

        [Test]
        public void BrowserSettings_DisablesLocalModelAndShowsActionableLimitation()
        {
            _settings.ConfigureLlmUnity(ggufPath: "browser.gguf");
            HubSettingsPage page =
                Own(page: new HubSettingsPage(settings: _settings, runtimePlatform: RuntimePlatform.WebGLPlayer));
            VisualElement root = (VisualElement)page.CreatePageContent();

            DropdownField mode = root.Q<DropdownField>(name: "coreai-backend-mode");
            CollectionAssert.DoesNotContain(collection: mode.choices,
                actual: HubSettingsPage.ModeToOption(mode: LlmExecutionMode.LocalModel));
            CollectionAssert.DoesNotContain(
                collection: HubSettingsPage.EndpointKindOptionsForPlatform(platform: RuntimePlatform.WebGLPlayer),
                actual: "LLMUnity");
            CollectionAssert.Contains(
                collection: HubSettingsPage.ModeOptionsForPlatform(platform: RuntimePlatform.WindowsPlayer),
                actual: HubSettingsPage.ModeToOption(mode: LlmExecutionMode.LocalModel));

            Button apply = root.Q<Button>(name: "coreai-settings-save");
            Assert.IsNotNull(anObject: apply);
            Assert.IsFalse(condition: apply.enabledSelf,
                message: "A persisted local mode must not be actionable in the browser.");
            Assert.IsTrue(
                condition: ContainsLabel(root: root, text: LocalModelPlatformSupport.BrowserUnavailableMessage),
                message: "The page must explain the browser limitation instead of reporting only 'no live scope'.");

            Invoke(target: page, method: "Apply");
            Assert.IsTrue(condition: ContainsLabel(root: root,
                text: LocalModelPlatformSupport.BrowserUnavailableMessage));
        }

        [TestCase(arg: LlmEndpointKind.HttpOpenAi)]
        [TestCase(arg: LlmEndpointKind.LlmUnity)]
        public void EndpointEditor_RoundTripsRequestSettingsAndPreservesHiddenFields(LlmEndpointKind kind)
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "configured", displayName: "Configured");
            LlmEndpointDescriptor original = controller.GetEndpoints()[index: 0].Descriptor;
            original.Kind = kind;
            original.Model = "model-alias";
            original.LocalModelPath = kind == LlmEndpointKind.LlmUnity ? "model.gguf" : "";
            original.ReasoningEffort = LlmReasoningEffort.High;
            original.ReasoningDialect = LlmReasoningDialect.OpenRouter;
            original.Temperature = 0.75f;
            original.OverrideMaxTokens = true;
            original.MaxTokens = 2048;
            original.ExtraBodyJson = "{\"custom_option\":true}";
            original.ThinkingBudgetTokens = 512;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings,
                runtimePlatform: RuntimePlatform.WindowsPlayer, routingController: controller));
            page.CreatePageContent();

            Invoke(target: page, method: "LoadEndpointById", "configured");
            LlmEndpointDescriptor edited = ReadEndpoint(page: page);

            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: edited.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: edited.ReasoningDialect);
            Assert.AreEqual(expected: 0.75f, actual: edited.Temperature);
            Assert.IsTrue(condition: edited.OverrideMaxTokens);
            Assert.AreEqual(expected: 2048, actual: edited.MaxTokens);
            Assert.AreEqual(expected: original.ExtraBodyJson, actual: edited.ExtraBodyJson);
            Assert.AreEqual(expected: 512, actual: edited.ThinkingBudgetTokens);
            Assert.AreEqual(expected: "model-alias", actual: edited.Model);
            Assert.AreEqual(expected: original.LocalModelPath, actual: edited.LocalModelPath);
            Assert.AreNotSame(expected: original, actual: edited);
        }

        [UnityTest]
        public IEnumerator EndpointAdvanced_SaveFromCurrentClearsKeyAtNewOriginAndPreservesLegacyModeAndRoleRoutes()
        {
            RequireGraphicsDevice();
            FakeRoutingController controller = new();
            controller.Add(endpointId: "cloud", displayName: "Cloud");
            controller.Add(endpointId: "specialist", displayName: "Specialist");
            controller.AssignProfileToRole(roleId: "*", profileId: "cloud");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.SmartChat, profileId: "cloud");
            controller.AssignProfileToRole(roleId: BuiltInAgentRoleIds.Agent, profileId: "specialist");
            LlmEndpointDescriptor saved = controller.GetEndpoints()[index: 0].Descriptor;
            saved.Kind = LlmEndpointKind.HttpOpenAi;
            saved.BaseUrl = "https://api.example.test/v1";
            saved.Model = "example-model";
            saved.Active = true;
            saved.ReasoningMode = LlmReasoningMode.Disabled;
            const string Key = "synthetic-advanced-settings-key";
            controller.SeedKey(endpointId: "cloud", key: Key);
            LlmEndpointDescriptor submitted = null;
            string submittedKey = null;
            controller.SaveHandler = (endpoint, key, _) =>
            {
                submitted = endpoint;
                submittedKey = key;
                saved.ContextWindowTokens = endpoint.ContextWindowTokens;
                saved.ReasoningMode = endpoint.ReasoningMode;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            };
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            EndpointEditorHostWindow window = ScriptableObject.CreateInstance<EndpointEditorHostWindow>();
            try
            {
                EditorWindowTestShow.Show(window: window);
                VisualElement content = (VisualElement)page.CreatePageContent();
                window.rootVisualElement.Add(child: content);
                page.SelectTab(tab: "Endpoints");
                VisualElement list = (VisualElement)Field(target: page, name: "_endpointListContainer").GetValue(obj: page);
                Button edit = list.ElementAt(index: 0).Query<Button>().ToList().Find(button => button.text == "Edit");
                Assert.IsNotNull(anObject: edit);
                yield return null;
                edit.Focus();
                yield return null;
                using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
                    edit.SendEvent(e: submit);

                VisualElement current = content.Q(name: "coreai-settings-current");
                Foldout advanced = (Foldout)Field(target: page, name: "_endpointAdvanced").GetValue(obj: page);
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: current.style.display.value);
                Assert.IsTrue(condition: current.Contains(child: advanced));
                Assert.IsTrue(condition: advanced.value);
                IntegerField context = advanced.Q<IntegerField>();
                context.value = 6144;
                Assert.AreEqual(expected: Key, actual: Text(page: page, name: "_endpointSessionKey").value);
                Text(page: page, name: "_endpointBaseUrl").value = "https://other-api.example.test/v1";
                Assert.IsEmpty(aString: Text(page: page, name: "_endpointSessionKey").value);
                StringAssert.Contains(expected: "server origin changed",
                    actual: current.Q<Label>(name: "coreai-settings-key-warning").text);
                // WHY off: Save now switches the chats to the edited endpoint unless the player says otherwise; this
                // case is the "otherwise" that keeps every route as it was.
                ((Toggle)Field(target: page, name: "_endpointUseForChat").GetValue(obj: page)).value = false;
                Button save = (Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page);
                Assert.IsTrue(condition: current.Contains(child: save));
                Assert.IsTrue(condition: save.enabledInHierarchy);
                Assert.AreEqual(expected: "Save", actual: save.text);
                save.Focus();
                yield return null;
                using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
                    save.SendEvent(e: submit);

                Assert.AreEqual(expected: 1, actual: controller.SaveTokens.Count);
                Assert.AreEqual(expected: "cloud", actual: submitted.EndpointId);
                Assert.AreEqual(expected: 6144, actual: saved.ContextWindowTokens);
                Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: submitted.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningMode.Disabled, actual: saved.ReasoningMode);
                Assert.AreEqual(expected: "https://other-api.example.test/v1", actual: submitted.BaseUrl);
                Assert.IsEmpty(aString: submittedKey);
                Assert.AreEqual(expected: "cloud", actual: controller.GetProfileForRole(roleId: "*"));
                Assert.AreEqual(expected: "cloud", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.SmartChat));
                Assert.AreEqual(expected: "specialist", actual: controller.GetProfileForRole(roleId: BuiltInAgentRoleIds.Agent));
            }
            finally
            {
                window.Close();
            }
        }

        [Test]
        public void EndpointEditor_ChangesRequestSettingsWithoutMutatingTheStoredDescriptor()
        {
            FakeRoutingController controller = new();
            controller.Add(endpointId: "configured", displayName: "Configured");
            LlmEndpointDescriptor original = controller.GetEndpoints()[index: 0].Descriptor;
            original.Kind = LlmEndpointKind.HttpOpenAi;
            original.Model = "model";
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, method: "LoadEndpointById", "configured");

            ((HubReasoningEffortField)Field(target: page, name: "_endpointReasoningEffort").GetValue(obj: page)).value =
                "Low";
            ((DropdownField)Field(target: page, name: "_endpointReasoningDialect").GetValue(obj: page)).value =
                "OpenAi";
            ((Toggle)Field(target: page, name: "_endpointOverrideTemperature").GetValue(obj: page)).value = true;
            ((FloatField)Field(target: page, name: "_endpointTemperature").GetValue(obj: page)).value = 0f;
            ((Toggle)Field(target: page, name: "_endpointOverrideMaxTokens").GetValue(obj: page)).value = true;
            ((IntegerField)Field(target: page, name: "_endpointMaxTokens").GetValue(obj: page)).value = 0;
            LlmEndpointDescriptor edited = ReadEndpoint(page: page);

            Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: edited.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: edited.ReasoningDialect);
            Assert.AreEqual(expected: 0f, actual: edited.Temperature);
            Assert.IsTrue(condition: edited.OverrideMaxTokens,
                message: "An explicit zero cap must preserve the override flag.");
            Assert.AreEqual(expected: 0, actual: edited.MaxTokens);
            Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: original.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: original.ReasoningDialect);
            Assert.IsNull(anObject: original.Temperature);
            Assert.IsFalse(condition: original.OverrideMaxTokens);
        }

        [Test]
        public void EndpointEditor_DisablingOverridesRestoresNullableDefaults()
        {
            RequireGraphicsDevice();
            FakeRoutingController controller = new();
            controller.Add(endpointId: "configured", displayName: "Configured");
            LlmEndpointDescriptor original = controller.GetEndpoints()[index: 0].Descriptor;
            original.Kind = LlmEndpointKind.HttpOpenAi;
            original.Model = "model";
            original.Temperature = 0.6f;
            original.MaxTokens = 1000;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            EndpointEditorHostWindow window = ScriptableObject.CreateInstance<EndpointEditorHostWindow>();
            try
            {
                // WHY: change callbacks require an attached panel; detached value setters only change stored values.
                EditorWindowTestShow.Show(window: window);
                window.rootVisualElement.Add(child: (VisualElement)page.CreatePageContent());
                Invoke(target: page, method: "LoadEndpointById", "configured");

                Toggle overrideTokens =
                    (Toggle)Field(target: page, name: "_endpointOverrideMaxTokens").GetValue(obj: page);
                Assert.IsTrue(condition: overrideTokens.value,
                    message: "Legacy positive caps must remain enabled when opened.");
                ((Toggle)Field(target: page, name: "_endpointOverrideTemperature").GetValue(obj: page)).value = false;
                overrideTokens.value = false;
                LlmEndpointDescriptor edited = ReadEndpoint(page: page);

                Assert.IsNull(anObject: edited.Temperature);
                Assert.IsFalse(condition: edited.OverrideMaxTokens);
                Assert.AreEqual(expected: 0, actual: edited.MaxTokens);
                Assert.IsFalse(
                    condition: ((FloatField)Field(target: page, name: "_endpointTemperature").GetValue(obj: page))
                    .enabledSelf);
                Assert.IsFalse(
                    condition: ((IntegerField)Field(target: page, name: "_endpointMaxTokens").GetValue(obj: page))
                    .enabledSelf);

                Invoke(target: page, method: "ClearEndpointEditor");
                ((TextField)Field(target: page, name: "_endpointName").GetValue(obj: page)).value = "New endpoint";
                LlmEndpointDescriptor fresh = ReadEndpoint(page: page);
                Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: fresh.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: fresh.ReasoningDialect);
                Assert.IsNull(anObject: fresh.Temperature);
                Assert.IsFalse(condition: fresh.OverrideMaxTokens);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: window);
            }
        }

        [Test]
        public void EndpointSave_NotSavedPreservesTheEditedDescriptorAndRetryKey()
        {
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "alpha", displayName: "Alpha");
                controller.SaveHandler = (_, __, ___) => Task.FromResult(
                    result: new CoreAiRoutingUiResult(ok: false, message: "store refused"));
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                page.CreatePageContent();
                try
                {
                    Invoke(target: page, method: "LoadEndpointById", "alpha");
                    Text(page: page, name: "_endpointName").value = "Unsaved name";
                    Text(page: page, name: "_endpointModel").value = "unsaved-model";
                    Text(page: page, name: "_endpointSessionKey").value = "retry-key";

                    Invoke(target: page, method: "SaveEndpoint");

                    Assert.AreEqual(expected: "Unsaved name", actual: Text(page: page, name: "_endpointName").value);
                    Assert.AreEqual(expected: "unsaved-model", actual: Text(page: page, name: "_endpointModel").value);
                    Assert.AreEqual(expected: "retry-key", actual: Text(page: page, name: "_endpointSessionKey").value);
                    Assert.AreEqual(expected: "alpha",
                        actual: Field(target: page, name: "_editingEndpointId").GetValue(obj: page));
                    Assert.AreEqual(expected: "store refused",
                        actual: ((Label)Field(target: page, name: "_endpointOperationStatus").GetValue(obj: page))
                        .text);
                    Assert.IsTrue(
                        condition: ((Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page))
                        .enabledSelf);
                }
                finally
                {
                    page.OnDestroyed();
                }
            });
        }

        [Test]
        public void EndpointSave_OldCompletionCannotOverwriteAnotherDraftOrReleaseItsBusyState()
        {
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "alpha", displayName: "Alpha");
                controller.Add(endpointId: "beta", displayName: "Beta");
                TaskCompletionSource<CoreAiRoutingUiResult> first = new();
                TaskCompletionSource<CoreAiRoutingUiResult> second = new();
                Queue<Task<CoreAiRoutingUiResult>> completions = new();
                completions.Enqueue(item: first.Task);
                completions.Enqueue(item: second.Task);
                controller.SaveHandler = (_, __, ___) => completions.Dequeue();
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                page.CreatePageContent();
                try
                {
                    Invoke(target: page, method: "LoadEndpointById", "alpha");
                    Invoke(target: page, method: "SaveEndpoint");
                    Invoke(target: page, method: "LoadEndpointById", "beta");
                    Text(page: page, name: "_endpointName").value = "Beta draft";
                    Text(page: page, name: "_endpointSessionKey").value = "beta-key";
                    Invoke(target: page, method: "SaveEndpoint");
                    Assert.IsTrue(condition: controller.SaveTokens[index: 0].IsCancellationRequested);

                    first.SetResult(result: new CoreAiRoutingUiResult(ok: true, message: "Old success"));

                    Assert.AreEqual(expected: "beta",
                        actual: Field(target: page, name: "_editingEndpointId").GetValue(obj: page));
                    Assert.AreEqual(expected: "Beta draft", actual: Text(page: page, name: "_endpointName").value);
                    Assert.AreEqual(expected: "beta-key", actual: Text(page: page, name: "_endpointSessionKey").value);
                    Assert.IsFalse(
                        condition: ((Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page))
                        .enabledSelf,
                        message:
                        "An older completion cannot enable Save while the current operation is still running.");
                    second.SetResult(result: new CoreAiRoutingUiResult(ok: false, message: "New refusal"));
                    Assert.AreEqual(expected: "beta-key", actual: Text(page: page, name: "_endpointSessionKey").value);
                    Assert.IsTrue(
                        condition: ((Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page))
                        .enabledSelf);
                }
                finally
                {
                    page.OnDestroyed();
                }
            });
        }

        [Test]
        public void EndpointSave_ControllerReplacementFencesTheOldResultAndCancelsItsToken()
        {
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController firstController = new();
                firstController.Add(endpointId: "same", displayName: "Old");
                TaskCompletionSource<CoreAiRoutingUiResult> completion = new();
                firstController.SaveHandler = (_, __, ___) => completion.Task;
                FakeRoutingController replacement = new();
                replacement.Add(endpointId: "same", displayName: "Replacement");
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: firstController));
                page.CreatePageContent();
                try
                {
                    Invoke(target: page, method: "LoadEndpointById", "same");
                    Invoke(target: page, method: "SaveEndpoint");
                    Invoke(target: page, method: "AttachRoutingController", replacement);
                    Invoke(target: page, method: "LoadEndpointById", "same");
                    Text(page: page, name: "_endpointName").value = "Replacement draft";
                    Text(page: page, name: "_endpointSessionKey").value = "replacement-key";
                    completion.SetResult(result: new CoreAiRoutingUiResult(ok: true));

                    Assert.IsTrue(condition: firstController.SaveTokens[index: 0].IsCancellationRequested);
                    Assert.AreEqual(expected: "Replacement draft",
                        actual: Text(page: page, name: "_endpointName").value);
                    Assert.AreEqual(expected: "replacement-key",
                        actual: Text(page: page, name: "_endpointSessionKey").value);
                    Assert.AreEqual(expected: 0, actual: firstController.Subscribers);
                    Assert.AreEqual(expected: 1, actual: replacement.Subscribers);
                }
                finally
                {
                    page.OnDestroyed();
                }

                Assert.AreEqual(expected: 0, actual: replacement.Subscribers);
            });
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void EndpointSave_FoldoutToggleDuringPendingSave_KeepsReceiptAndMaskedKey(bool toggleFoldout)
        {
            RequireGraphicsDevice();
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "alpha", displayName: "Alpha");
                TaskCompletionSource<CoreAiRoutingUiResult> completion = new();
                controller.SaveHandler = (_, __, ___) => completion.Task;
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                EndpointEditorHostWindow window = ScriptableObject.CreateInstance<EndpointEditorHostWindow>();
                try
                {
                    EditorWindowTestShow.Show(window: window);
                    window.rootVisualElement.Add(child: (VisualElement)page.CreatePageContent());
                    Invoke(target: page, method: "LoadEndpointById", "alpha");
                    Text(page: page, name: "_endpointSessionKey").value = "accepted-key";

                    Invoke(target: page, method: "SaveEndpoint");

                    if (toggleFoldout)
                    {
                        Foldout advanced = (Foldout)Field(target: page, name: "_endpointAdvanced").GetValue(obj: page);
                        advanced.value = !advanced.value;
                    }

                    completion.SetResult(result: new CoreAiRoutingUiResult(ok: true));

                    Label status = (Label)Field(target: page, name: "_endpointOperationStatus").GetValue(obj: page);
                    Assert.IsTrue(condition: status.text.Contains(value: "saved",
                                                 comparisonType: StringComparison.OrdinalIgnoreCase) ||
                                             status.text.Contains(value: "ready",
                                                 comparisonType: StringComparison.OrdinalIgnoreCase) ||
                                             status.text.Contains(value: "Endpoint",
                                                 comparisonType: StringComparison.OrdinalIgnoreCase),
                        message: "Successful completion should settle the operation status. Actual: " + status.text);
                    Assert.AreEqual(expected: "accepted-key",
                        actual: Text(page: page, name: "_endpointSessionKey").value,
                        message: "An accepted session key stays masked after a successful save.");
                    Assert.IsFalse(
                        condition: ((Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page))
                        .enabledSelf,
                        message: "An unchanged saved draft cannot be applied again.");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(obj: window);
                    page.OnDestroyed();
                }
            });
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void EndpointSave_RealDescriptorEditDuringPendingSave_StillInvalidatesReceipt(bool editBoolean)
        {
            RequireGraphicsDevice();
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "alpha", displayName: "Alpha");
                TaskCompletionSource<CoreAiRoutingUiResult> completion = new();
                controller.SaveHandler = (_, __, ___) => completion.Task;
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                EndpointEditorHostWindow window = ScriptableObject.CreateInstance<EndpointEditorHostWindow>();
                try
                {
                    EditorWindowTestShow.Show(window: window);
                    window.rootVisualElement.Add(child: (VisualElement)page.CreatePageContent());
                    Invoke(target: page, method: "LoadEndpointById", "alpha");
                    Text(page: page, name: "_endpointSessionKey").value = "accepted-key";

                    Invoke(target: page, method: "SaveEndpoint");

                    Toggle active = (Toggle)Field(target: page, name: "_endpointActive").GetValue(obj: page);
                    bool originalActive = active.value;
                    if (editBoolean)
                        active.value = !originalActive;
                    else
                        Text(page: page, name: "_endpointName").value = "edited-during-wait";

                    completion.SetResult(result: new CoreAiRoutingUiResult(ok: true));

                    Assert.AreEqual(expected: editBoolean ? "Alpha" : "edited-during-wait",
                        actual: Text(page: page, name: "_endpointName").value,
                        message: "A real descriptor edit must keep the draft intact.");
                    Assert.AreEqual(expected: editBoolean ? !originalActive : originalActive, actual: active.value);
                    Assert.AreEqual(expected: "accepted-key",
                        actual: Text(page: page, name: "_endpointSessionKey").value,
                        message: "An invalidated receipt must not clear the accepted key.");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(obj: window);
                    page.OnDestroyed();
                }
            });
        }

        [Test]
        public void EndpointSave_DestroyedViewCancelsAndIgnoresALateSuccessfulCompletion()
        {
            WithoutSynchronizationContext(() =>
            {
                FakeRoutingController controller = new();
                controller.Add(endpointId: "alpha", displayName: "Alpha");
                TaskCompletionSource<CoreAiRoutingUiResult> completion = new();
                controller.SaveHandler = (_, __, ___) => completion.Task;
                HubSettingsPage page =
                    Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
                page.CreatePageContent();
                Invoke(target: page, method: "LoadEndpointById", "alpha");
                Text(page: page, name: "_endpointSessionKey").value = "private draft";
                Invoke(target: page, method: "SaveEndpoint");

                page.OnDestroyed();
                completion.SetResult(result: new CoreAiRoutingUiResult(ok: true));

                Assert.IsTrue(condition: controller.SaveTokens[index: 0].IsCancellationRequested);
                Assert.AreEqual(expected: "private draft", actual: Text(page: page, name: "_endpointSessionKey").value);
                Assert.AreEqual(expected: 0, actual: controller.Subscribers);
                Assert.IsFalse(condition: ((Button)Field(target: page, name: "_endpointSaveButton").GetValue(obj: page))
                    .enabledSelf);
            });
        }

        [Test]
        public void EndpointControllerChange_QueuedBeforeDestructionCannotReattachTheView()
        {
            ICoreAiRoutingUiController previousController = CoreAiRoutingUi.Controller;
            SynchronizationContext previousContext = SynchronizationContext.Current;
            RecordingContext context = new();
            FakeRoutingController first = new();
            FakeRoutingController replacement = new();
            HubSettingsPage page = null;
            try
            {
                CoreAiRoutingUi.Controller = first;
                SynchronizationContext.SetSynchronizationContext(syncContext: context);
                page = Own(page: new HubSettingsPage(settings: _settings));
                page.CreatePageContent();
                Assert.AreEqual(expected: 1, actual: first.Subscribers, message: first.DescribeSubscribers());
                SynchronizationContext.SetSynchronizationContext(syncContext: null);
                CoreAiRoutingUi.Controller = replacement;
                Assert.AreEqual(expected: 1, actual: context.Pending.Count);

                page.OnDestroyed();
                Assert.AreEqual(expected: 0, actual: first.Subscribers);
                Assert.AreEqual(expected: 0, actual: replacement.Subscribers);
                foreach (Action callback in context.Pending) callback();

                Assert.AreEqual(expected: 0, actual: first.Subscribers);
                Assert.AreEqual(expected: 0, actual: replacement.Subscribers,
                    message: "A queued global-controller event must not revive a destroyed page subscription.");
            }
            finally
            {
                page?.OnDestroyed();
                CoreAiRoutingUi.Controller = previousController;
                SynchronizationContext.SetSynchronizationContext(syncContext: previousContext);
            }
        }

        [Test]
        public void DestroyingTheHubChatBeforeItsRuntimeLifecycleReleasesRoutingSubscriptions()
        {
            ICoreAiRoutingUiController previous = CoreAiRoutingUi.Controller;
            FakeRoutingController controller = new();
            VisualTreeAsset template = ScriptableObject.CreateInstance<VisualTreeAsset>();
            HubChatPage chat = new(chatTemplate: template);
            try
            {
                CoreAiRoutingUi.Controller = controller;
                chat.CreatePageContent();
                Assert.AreEqual(expected: 1, actual: controller.Subscribers, message: controller.DescribeSubscribers());

                chat.OnDestroyed();

                Assert.AreEqual(expected: 0, actual: controller.Subscribers, message: controller.DescribeSubscribers());
            }
            finally
            {
                chat.OnDestroyed();
                CoreAiRoutingUi.Controller = previous;
                UnityEngine.Object.DestroyImmediate(obj: template);
            }
        }

        private static TextField Text(HubSettingsPage page, string name)
        {
            return (TextField)Field(target: page, name: name).GetValue(obj: page);
        }

        private static void RequireGraphicsDevice()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message:
                    "This attached-panel interaction test requires a graphics device; headless structure tests run separately.");
        }

        private HubSettingsPage Own(HubSettingsPage page)
        {
            _pages.Add(item: page);
            return page;
        }

        private static void WithoutSynchronizationContext(Action action)
        {
            SynchronizationContext previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: null);
                action();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
            }
        }

        private sealed class RecordingContext : SynchronizationContext
        {
            public List<Action> Pending { get; } = new();

            public override void Post(SendOrPostCallback callback, object state)
            {
                Pending.Add(() => callback(state: state));
            }
        }

        private sealed class EndpointEditorHostWindow : UnityEditor.EditorWindow
        {
        }

        private static LlmEndpointDescriptor ReadEndpoint(HubSettingsPage page)
        {
            MethodInfo read = typeof(HubSettingsPage).GetMethod(
                name: "ReadEndpointEditor", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: read);
            return (LlmEndpointDescriptor)read.Invoke(obj: page, parameters: null);
        }

        private static Button RemoveButton(HubSettingsPage page, string endpointId)
        {
            VisualElement list = (VisualElement)Field(target: page, name: "_endpointListContainer").GetValue(obj: page);
            foreach (VisualElement row in list.Children())
            {
                Label label = row.Q<Label>();
                if (label != null &&
                    label.text.ToLowerInvariant().Contains(value: endpointId.ToLowerInvariant()))
                {
                    List<Button> buttons = row.Query<Button>().ToList();
                    return buttons[index: buttons.Count - 1];
                }
            }

            return null;
        }

        private static Button FindButton(VisualElement root, string text)
        {
            foreach (Button button in root.Query<Button>().ToList())
                if (string.Equals(a: button.text, b: text, comparisonType: StringComparison.Ordinal))
                    return button;

            return null;
        }

        private static bool ContainsLabel(VisualElement root, string text)
        {
            foreach (Label label in root.Query<Label>().ToList())
                if (string.Equals(a: label.text, b: text, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }

        private static Button PendingRemoveButton(HubSettingsPage page)
        {
            return (Button)Field(target: page, name: "_pendingRemoveButton").GetValue(obj: page);
        }

        private static string ArmedEndpointId(HubSettingsPage page)
        {
            return (string)Field(target: page, name: "_removeConfirmEndpointId").GetValue(obj: page);
        }

        private static FieldInfo Field(object target, string name)
        {
            return target.GetType().GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
        }

        private static void Invoke(object target, string method, params object[] args)
        {
            MethodInfo info = target.GetType()
                .GetMethod(name: method, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: info, message: "Missing method " + method);
            info.Invoke(obj: target, parameters: args.Length == 0 ? null : args);
        }

        private sealed class FakeRoutingController : ICoreAiRoutingUiController, ICoreAiThinkingUiController,
            ICoreAiPricingUiController, ICoreAiPlayerEndpointUiController, ICoreAiCredentialUiController
        {
            public CoreAiRoutingUiResult SetPrices(string endpointId, double? input, double? output)
            {
                foreach (LlmEndpointSnapshot snapshot in _endpoints)
                    if (snapshot.Descriptor.EndpointId == endpointId)
                    {
                        snapshot.Descriptor.InputPricePerMillion = input;
                        snapshot.Descriptor.OutputPricePerMillion = output;
                    }

                return new CoreAiRoutingUiResult(ok: true, message: "Prices saved.");
            }

            public CoreAiRoutingUiResult SetThinking(string endpointId, LlmReasoningEffort effort)
            {
                foreach (LlmEndpointSnapshot snapshot in _endpoints)
                    if (snapshot.Descriptor.EndpointId == endpointId)
                        snapshot.Descriptor.ReasoningEffort = effort;
                return new CoreAiRoutingUiResult(ok: true, message: "Thinking saved.");
            }

            private readonly List<LlmEndpointSnapshot> _endpoints = new();
            private Action _changed;

            public event Action Changed
            {
                add => _changed += value;
                remove => _changed -= value;
            }

            public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

            public string DescribeSubscribers()
            {
                List<string> owners = new();
                foreach (Delegate subscriber in _changed?.GetInvocationList() ?? Array.Empty<Delegate>())
                {
                    object target = subscriber.Target;
                    UnityEngine.Object unityTarget = target as UnityEngine.Object;
                    string state = ReferenceEquals(objA: unityTarget, objB: null)
                        ? ""
                        : ", UnityDestroyed=" + (unityTarget == null);
                    owners.Add(item: subscriber.Method.DeclaringType?.FullName + "." + subscriber.Method.Name
                                     + " target=" + (target?.GetType().FullName ?? "<static>") + state);
                }

                return string.Join(separator: Environment.NewLine, values: owners);
            }

            public Func<LlmEndpointDescriptor, string, CancellationToken, Task<CoreAiRoutingUiResult>> SaveHandler;
            public List<CancellationToken> SaveTokens { get; } = new();

            public List<string> Removed { get; } = new();
            public Dictionary<string, string> AssignedProfiles { get; } = new();
            private readonly Dictionary<string, string> _keys = new();

            public void SeedKey(string endpointId, string key) => _keys[key: endpointId] = key;

            public string GetKey(string endpointId) => _keys.TryGetValue(key: endpointId, value: out string key) ? key : "";

            public CoreAiRoutingUiResult ForgetKey(string endpointId)
            {
                _keys.Remove(key: endpointId);
                return new CoreAiRoutingUiResult(ok: true);
            }

            public void Add(string endpointId, string displayName)
            {
                _endpoints.Add(item: new LlmEndpointSnapshot
                {
                    Descriptor = new LlmEndpointDescriptor
                    {
                        EndpointId = endpointId,
                        DisplayName = displayName,
                        Kind = LlmEndpointKind.Offline,
                        ContextWindowTokens = 1024,
                        ParallelSlots = 1
                    },
                    State = LlmEndpointLifecycleState.Ready
                });
            }

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                return _endpoints;
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                return Array.Empty<LlmRuntimeProfile>();
            }

            public string GetProfileForRole(string roleId)
            {
                return AssignedProfiles.TryGetValue(key: roleId, value: out string profile) ? profile : "";
            }

            public CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId)
            {
                AssignedProfiles[key: roleId] = profileId;
                return new CoreAiRoutingUiResult(ok: true);
            }

            public Task<CoreAiRoutingUiResult> SaveEndpointAsync(
                LlmEndpointDescriptor endpoint,
                string sessionApiKey,
                CancellationToken cancellationToken = default)
            {
                SaveTokens.Add(item: cancellationToken);
                return SaveHandler == null
                    ? Task.FromResult(result: new CoreAiRoutingUiResult(ok: true))
                    : SaveHandler(arg1: endpoint, arg2: sessionApiKey, arg3: cancellationToken);
            }

            public async Task<CoreAiRoutingUiResult> SavePlayerEndpointAsync(LlmEndpointDescriptor endpoint, string sessionApiKey,
                bool rememberKey, bool useForChat, CancellationToken cancellationToken = default)
            {
                CoreAiRoutingUiResult result = await SaveEndpointAsync(endpoint: endpoint, sessionApiKey: sessionApiKey,
                    cancellationToken: cancellationToken);
                if (result.Ok && !cancellationToken.IsCancellationRequested)
                {
                    _keys[key: endpoint.EndpointId] = sessionApiKey;
                    if (useForChat) SelectPlayerEndpoint(endpointId: endpoint.EndpointId);
                }
                return result;
            }

            public CoreAiRoutingUiResult SelectPlayerEndpoint(string endpointId)
            {
                foreach (string role in new[] { "*", BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.SmartChat })
                    AssignProfileToRole(roleId: role, profileId: endpointId);
                return new CoreAiRoutingUiResult(ok: true);
            }

            public string ResolveChatEndpointId(string roleId, string explicitProfileId = "")
            {
                if (!string.IsNullOrEmpty(value: explicitProfileId)) return explicitProfileId;
                string selected = GetProfileForRole(roleId: roleId);
                return selected.Length > 0 ? selected : GetProfileForRole(roleId: "*");
            }

            public Task<CoreAiRoutingUiResult> RemoveEndpointAsync(
                string endpointId,
                CancellationToken cancellationToken = default)
            {
                Removed.Add(item: endpointId);
                _endpoints.RemoveAll(s => s.Descriptor.EndpointId == endpointId);
                _changed?.Invoke();
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }
        }
    }
}
