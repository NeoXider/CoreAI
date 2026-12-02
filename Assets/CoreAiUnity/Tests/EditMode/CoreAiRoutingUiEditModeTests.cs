using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Chat;
using CoreAI.Hub.UI;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests
{
    public sealed class CoreAiRoutingUiEditModeTests
    {
        private FakeController _controller;
        private readonly List<HubSettingsPage> _pages = new();
        private ICoreAiDeviceKeyStore _previousKeys;

        [SetUp]
        public void SetUp()
        {
            _controller = new FakeController();
            CoreAiRoutingUi.Controller = _controller;
            // WHY a memory store: a save with Remember on writes the key to PlayerPrefs, which the editor keeps.
            _previousKeys = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new EditMode.MemoryDeviceKeyStore();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (HubSettingsPage page in _pages) page.OnDestroyed();

            _pages.Clear();
            CoreAiRoutingUi.Controller = null;
            CoreAiDeviceKeys.Store = _previousKeys;
        }

        private HubSettingsPage Own(HubSettingsPage page)
        {
            _pages.Add(item: page);
            return page;
        }

        [Test]
        public void ChatApiSelector_IsHiddenUntilExpanded_AndUsesActiveAgentProfile()
        {
            GameObject gameObject = new(name: "RoutingChatTest");
            try
            {
                CoreAiChatPanel panel = gameObject.AddComponent<CoreAiChatPanel>();
                VisualElement header = new();
                Label title = new(text: "Chat");
                header.Add(child: title);
                SetField(target: panel, name: "HeaderTitle", value: title);

                panel.EnableApiSwitching();

                Assert.IsNull(anObject: header.Q(name: "coreai-anchored-menu"));
                Assert.AreEqual(expected: "profile-a", actual: panel.SelectedRoutingProfileId);

                Invoke(target: panel, name: "ToggleApiProfileSelector");

                Assert.IsTrue(condition: panel.IsApiSelectorExpanded);
                VisualElement menu = header.Q(name: "coreai-anchored-menu");
                Assert.IsNotNull(anObject: menu);
                Assert.IsNull(anObject: menu.Q<DropdownField>());
                Assert.IsNotNull(anObject: menu.Q<Button>(className: "coreai-anchored-menu-row--selected"));
            }
            finally
            {
                DestroyRoutingPanel(gameObject: gameObject);
            }
        }

        [Test]
        public void ChatEndpointPickerOffersOneSettingsRowAndNoNestedDropdown()
        {
            GameObject gameObject = new(name: "RoutingChatSettingsTest");
            try
            {
                CoreAiChatPanel panel = gameObject.AddComponent<CoreAiChatPanel>();
                VisualElement header = new();
                Label title = new(text: "Chat");
                header.Add(child: title);
                SetField(target: panel, name: "HeaderTitle", value: title);
                panel.EnableApiSwitching(expanded: true);
                VisualElement menu = header.Q(name: "coreai-anchored-menu");
                Assert.IsNull(anObject: menu.Q<DropdownField>());
                Assert.AreEqual(expected: "AI Settings > Model", actual: menu.Query<Label>(className: "coreai-anchored-menu-title").ToList()[^1].text);
            }
            finally
            {
                DestroyRoutingPanel(gameObject: gameObject);
            }
        }

        [Test]
        public void ChatApiSelector_ZeroProfilesShowsAutomaticReadableState()
        {
            _controller.HasProfiles = false;
            GameObject gameObject = new(name: "RoutingChatEmptyTest");
            try
            {
                CoreAiChatPanel panel = gameObject.AddComponent<CoreAiChatPanel>();
                VisualElement header = new();
                Label title = new(text: "Chat");
                header.Add(child: title);
                SetField(target: panel, name: "HeaderTitle", value: title);

                panel.EnableApiSwitching();

                Assert.AreEqual(expected: string.Empty, actual: panel.SelectedRoutingProfileId);
                Button toggle = header.Q<Button>(className: "coreai-chat-api-toggle");
                StringAssert.DoesNotContain(expected: "profile-a", actual: toggle.text);
                Assert.AreEqual(expected: "host default", actual: toggle.text,
                    message: "The button names where the next message goes, never a bare Auto.");
                Label tooltip = header.Q<Label>(className: "coreai-chat-api-tooltip");
                Assert.AreEqual(expected: toggle.text, actual: tooltip.text);
                Assert.AreEqual(expected: PickingMode.Ignore, actual: tooltip.pickingMode);
                Invoke(target: panel, name: "ToggleApiProfileSelector");
                VisualElement menu = header.Q(name: "coreai-anchored-menu");
                List<string> titles = new();
                foreach (Label label in menu.Query<Label>(className: "coreai-anchored-menu-title").ToList())
                    titles.Add(item: label.text);
                CollectionAssert.AreEqual(expected: new[] { "Automatic", "AI Settings > Model" }, actual: titles);
                List<Button> selected = menu.Query<Button>(className: "coreai-anchored-menu-row--selected").ToList();
                Assert.AreEqual(expected: 1, actual: selected.Count);
                Assert.AreEqual(expected: "Automatic", actual: selected[0].Q<Label>(className: "coreai-anchored-menu-title").text);
            }
            finally
            {
                DestroyRoutingPanel(gameObject: gameObject);
            }
        }

        [Test]
        public void UnavailableRoute_NamesTheEndpointAndItsAddress_TheReasonAndTheWayOut_NeverTheKey()
        {
            LlmEndpointDescriptor endpoint = new()
            {
                EndpointId = "bn7tiguy68-hv", DisplayName = "gpt", BaseUrl = "https://api.openai.com/v1",
                Model = "gpt-6.2-sol"
            };

            string text = LlmClientRegistry.DescribeUnavailableRoute(profileId: "bn7tiguy68-hv",
                detail: "Nothing answered at https://api.openai.com/v1: the connection was refused.", endpoint: endpoint,
                readinessStatus: 0, keySent: false);

            StringAssert.StartsWith(expected: "The endpoint 'gpt' (https://api.openai.com/v1) - " +
                                              "Nothing answered at this address: the connection was refused.", actual: text);
            StringAssert.DoesNotContain(expected: "No key is set", actual: text);
            StringAssert.Contains(expected: "Open F2 AI Settings > Model to fix it or pick another endpoint.", actual: text);
            StringAssert.DoesNotContain(expected: "bn7tiguy68-hv", actual: text);
            string missing = LlmClientRegistry.DescribeUnavailableRoute(profileId: "fixture-missing-profile", detail: "", endpoint: null);
            StringAssert.StartsWith(expected: "The endpoint chosen for this chat is not saved on this device any more", actual: missing);
            StringAssert.DoesNotContain(expected: "fixture-missing-profile", actual: missing);
        }

        [Test]
        public void ChatApiButton_NamesTheRoutedEndpoint_ByItsNameOrHostAndModel()
        {
            LlmEndpointSnapshot[] endpoints =
            {
                new()
                {
                    Descriptor = new LlmEndpointDescriptor
                    {
                        EndpointId = "bn7tiguy68-hv", BaseUrl = "https://api.openai.com/v1", Model = "gpt-6.2-sol"
                    }
                },
                new() { Descriptor = new LlmEndpointDescriptor { EndpointId = "gptt", DisplayName = "gptt" } }
            };

            Assert.AreEqual(expected: "api.openai.com - gpt-6.2-sol", actual: CoreAiChatPanel.DescribeRoutedProfile(
                profileId: "bn7tiguy68-hv", profiles: Array.Empty<LlmRuntimeProfile>(), endpoints: endpoints));
            Assert.AreEqual(expected: "gptt", actual: CoreAiChatPanel.DescribeRoutedProfile(profileId: "gptt",
                profiles: null, endpoints: endpoints));
            Assert.AreEqual(expected: "host default", actual: CoreAiChatPanel.DescribeRoutedProfile(profileId: "",
                profiles: null, endpoints: endpoints));
        }

        private void DestroyRoutingPanel(GameObject gameObject)
        {
            try
            {
                CoreAiChatPanel panel = gameObject.GetComponent<CoreAiChatPanel>();
                if (panel != null)
                {
                    // WHY: EditMode tests subscribe manually without running the panel's runtime lifecycle.
                    MethodInfo destroy = typeof(CoreAiChatPanel).GetMethod(name: "OnDestroy",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(anObject: destroy,
                        message: "The manually enabled panel must run its destruction lifecycle.");
                    destroy.Invoke(obj: panel, parameters: null);
                    Assert.IsFalse(condition: _controller.HasSubscriber(owner: panel),
                        message: "A destroyed fixture-owned panel must release its routing-controller subscription.");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: gameObject);
            }
        }

        [Test]
        public void CredentialRebind_OriginChangesRestoreBothKeyFieldHints()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: _controller));
            page.CreatePageContent();
            TextField quickKey = PageField<TextField>(page: page, name: "_apiKey");
            TextField endpointKey = PageField<TextField>(page: page, name: "_endpointSessionKey");
            Label quickHint = quickKey.Q<Label>(className: "coreai-hub-placeholder");
            Label endpointHint = endpointKey.Q<Label>(className: "coreai-hub-placeholder");
            Assert.IsNotNull(anObject: quickHint, message: "The quick API key field must carry its hint.");
            Assert.IsNotNull(anObject: endpointHint, message: "The endpoint key field must carry its hint.");

            HubSettingsPage.SetTextFieldValue(field: quickKey, value: "old-key");
            HubSettingsPage.SetTextFieldValue(field: endpointKey, value: "old-endpoint-key");
            Assert.AreEqual(expected: DisplayStyle.None, actual: quickHint.style.display.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: endpointHint.style.display.value);

            PageField<TextField>(page: page, name: "_baseUrl").value = "https://quick-new.test/v1";
            PageField<TextField>(page: page, name: "_endpointBaseUrl").value = "https://endpoint-new.test/v1";
            InvokePage(page: page, name: "RefreshLegacyCredentialWarning", true);
            InvokePage(page: page, name: "RefreshEndpointCredential", true);

            Assert.AreEqual(expected: "", actual: quickKey.value);
            Assert.AreEqual(expected: "", actual: endpointKey.value);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: quickHint.style.display.value,
                message: "Clearing the quick key on an origin change must restore its placeholder.");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: endpointHint.style.display.value,
                message: "Clearing the endpoint key on an origin change must restore its placeholder.");
        }

        [Test]
        public void HubEndpointEditor_SendsSessionKeyWriteOnly_AndAssignsAgentProfile()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: _controller));
            VisualElement root = (VisualElement)page.CreatePageContent();

            FindTextField(root: root, label: "Name").value = "Production API";
            FindTextField(root: root, label: "Endpoint ID").value = "production";
            FindTextField(root: root, label: "Base URL").value = "https://example.test/v1";
            // WHY: a detached editor fires no ChangeEvent; this is what the Base URL field's callback runs, so the
            // secret reference typed after it belongs to the new address, as it does for a player.
            InvokePage(page: page, name: "RefreshEndpointCredential", true);
            FindTextField(root: root, label: "Model").value = "model-1";
            FindTextField(root: root, label: "LLMUnity agent name").value = "QwenAgent";
            FindTextField(root: root, label: "Secret reference").value = "OPENAI_PROD";
            // WHY the page's field: the quick form and the endpoint editor both label their key field "API key".
            TextField sessionKey = PageField<TextField>(page: page, name: "_endpointSessionKey");
            sessionKey.value = "session-secret";

            InvokePage(page: page, name: "SaveEndpoint");

            Assert.IsNotNull(anObject: _controller.LastSavedEndpoint);
            Assert.AreEqual(expected: "production", actual: _controller.LastSavedEndpoint.EndpointId);
            Assert.AreEqual(expected: "OPENAI_PROD", actual: _controller.LastSavedEndpoint.SecretReference);
            Assert.AreEqual(expected: "QwenAgent", actual: _controller.LastSavedEndpoint.UnityAgentName);
            Assert.AreEqual(expected: "session-secret", actual: _controller.LastSessionKey);
            // WHY masked and not blank: after a save the editor reloads the endpoint and shows its remembered key, masked.
            Assert.IsTrue(condition: sessionKey.isPasswordField);
            Assert.AreNotEqual(expected: "session-secret", actual: _controller.LastSavedEndpoint.SecretReference);

            DropdownField agent = FindDropdown(root: root, label: "Agent");
            DropdownField profile = FindDropdown(root: root, label: "API profile");
            agent.value = "Agent";
            profile.value = profile.choices[index: 1];
            InvokePage(page: page, name: "AssignProfileToAgent");

            Assert.AreEqual(expected: "profile-a", actual: _controller.GetProfileForRole(roleId: "Agent"));

            FindTextField(root: root, label: "Custom agent role").value = "QuestDesigner";
            InvokePage(page: page, name: "AssignProfileToAgent");
            Assert.AreEqual(expected: "profile-a", actual: _controller.GetProfileForRole(roleId: "QuestDesigner"));

            FindTextField(root: root, label: "Custom agent role").value = "";
            agent.value = "SmartChat";
            profile.value = profile.choices[index: 0];
            InvokePage(page: page, name: "AssignProfileToAgent");
            Assert.AreEqual(expected: string.Empty, actual: _controller.GetProfileForRole(roleId: "SmartChat"));
            page.OnDestroyed();
        }

        [Test]
        public void HubEndpointEditor_HidesSessionKeyClearOutsideHttpEndpoints()
        {
            // WHY a stored key: Forget key is offered only for an endpoint that has one to forget.
            KeyedFakeController keyed = new();
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: keyed));
            page.CreatePageContent();
            // WHY the page's fields: the Type dropdown now reads "Mode" beside the saved-endpoint picker, and both the
            // quick form and the endpoint editor carry a "Forget key" button.
            DropdownField kind = PageField<DropdownField>(page: page, name: "_endpointKind");
            Button clearKey = PageField<Button>(page: page, name: "_endpointClearSessionKeyButton");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: clearKey.style.display.value,
                message: "opening Settings loads the selected saved endpoint and its key controls");
            InvokePage(page: page, name: "BeginNewEndpoint");
            Assert.AreEqual(expected: DisplayStyle.None, actual: clearKey.style.display.value,
                message: "a new draft has no key to forget");
            InvokePage(page: page, name: "LoadEndpointById", "endpoint-a");

            Assert.AreEqual(expected: DisplayStyle.Flex, actual: clearKey.style.display.value);
            kind.SetValueWithoutNotify(newValue: "LLMUnity");
            InvokePage(page: page, name: "RefreshEndpointEditorVisibility");
            Assert.AreEqual(expected: DisplayStyle.None, actual: clearKey.style.display.value);
            kind.SetValueWithoutNotify(newValue: "Offline");
            InvokePage(page: page, name: "RefreshEndpointEditorVisibility");
            Assert.AreEqual(expected: DisplayStyle.None, actual: clearKey.style.display.value);
            kind.SetValueWithoutNotify(newValue: "HTTP API");
            InvokePage(page: page, name: "RefreshEndpointEditorVisibility");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: clearKey.style.display.value);
            page.OnDestroyed();
        }

        [Test]
        public void HubEndpointEditor_BlankKeyOnEditMeansPreserve_AndIdIsLocked()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: _controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            // WHY: the picker dropdown was replaced by a per-row Edit button that loads a specific endpoint;
            // drive the same load path the row's Edit button calls.
            InvokePage(page: page, name: "LoadEndpointById", "endpoint-a");

            TextField id = FindTextField(root: root, label: "Endpoint ID");
            Assert.IsFalse(condition: id.enabledSelf);
            FindTextField(root: root, label: "Name").value = "API A edited";
            InvokePage(page: page, name: "SaveEndpoint");

            // WHY empty and not null: the editor shows the remembered key in the field, so a blank field sends no key.
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: _controller.LastSessionKey));
            Assert.AreEqual(expected: "endpoint-a", actual: _controller.LastSavedEndpoint.EndpointId);
            page.OnDestroyed();
        }

        [Test]
        public void HubEndpointEditor_RemoveRequiresSecondConfirmation()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: _controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            // WHY: removal is now a two-click inline confirm on the endpoint row's own Remove button; the
            // first click arms it (text -> "Confirm?") without removing, the second click removes.
            Button rowRemove = FindButton(root: root, text: "Remove");

            InvokePage(page: page, name: "RemoveEndpointRow", "endpoint-a", "API A", rowRemove);
            Assert.AreEqual(expected: 0, actual: _controller.RemoveCalls);
            Assert.AreEqual(expected: "Confirm?", actual: rowRemove.text);

            InvokePage(page: page, name: "RemoveEndpointRow", "endpoint-a", "API A", rowRemove);
            Assert.AreEqual(expected: 1, actual: _controller.RemoveCalls);
            page.OnDestroyed();
        }

        [Test]
        public void HubEndpointEditor_InvalidHttpUrl_DoesNotCallRegistry()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(routingController: _controller));
            VisualElement root = (VisualElement)page.CreatePageContent();
            FindTextField(root: root, label: "Name").value = "Broken API";
            FindTextField(root: root, label: "Endpoint ID").value = "broken";
            FindTextField(root: root, label: "Base URL").value = "not-a-url";

            InvokePage(page: page, name: "SaveEndpoint");

            Assert.IsNull(anObject: _controller.LastSavedEndpoint);
            page.OnDestroyed();
        }

        [Test]
        public void ShippedHubPrefab_EnablesBuiltInSettingsAndWiresChatAssets()
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(
                assetPath: "Assets/CoreAIHub/Runtime/CoreAiHub.prefab");
            Assert.IsNotNull(anObject: prefab);
            CoreAiHubDemo demo = prefab.GetComponent<CoreAiHubDemo>();
            Assert.IsNotNull(anObject: demo);
            Assert.IsTrue(condition: GetField<bool>(target: demo, name: "registerBuiltInPages"));
            Assert.IsNotNull(anObject: GetField<VisualTreeAsset>(target: demo, name: "chatTemplate"));
            Assert.IsNotNull(anObject: GetField<StyleSheet>(target: demo, name: "chatStyleSheet"));
        }

        private static TextField FindTextField(VisualElement root, string label)
        {
            foreach (TextField field in root.Query<TextField>().ToList())
                if (field.label == label)
                    return field;

            Assert.Fail(message: "Text field not found: " + label);
            return null;
        }

        private static DropdownField FindDropdown(VisualElement root, string label)
        {
            foreach (DropdownField field in root.Query<DropdownField>().ToList())
                if (field.label == label)
                    return field;

            Assert.Fail(message: "Dropdown not found: " + label);
            return null;
        }

        private static T PageField<T>(HubSettingsPage page, string name) where T : class
        {
            FieldInfo field = typeof(HubSettingsPage).GetField(name: name,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: "HubSettingsPage field not found: " + name);
            T value = field.GetValue(obj: page) as T;
            Assert.IsNotNull(anObject: value, message: "HubSettingsPage field is empty: " + name);
            return value;
        }

        private static Button FindButton(VisualElement root, string text)
        {
            foreach (Button button in root.Query<Button>().ToList())
                if (button.text == text)
                    return button;

            Assert.Fail(message: "Button not found: " + text);
            return null;
        }

        private static void SetField(object target, string name, object value)
        {
            typeof(CoreAiChatPanel).GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(obj: target, value: value);
        }

        private static T GetField<T>(object target, string name)
        {
            return (T)target.GetType().GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(obj: target);
        }

        private static void Invoke(object target, string name)
        {
            typeof(CoreAiChatPanel).GetMethod(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: target, parameters: null);
        }

        private static void InvokePage(HubSettingsPage page, string name, params object[] args)
        {
            MethodInfo method = typeof(HubSettingsPage).GetMethod(name: name,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method, message: "Method not found: " + name);
            method.Invoke(obj: page, parameters: args);
        }

        /// <summary>The fake with a stored key for <c>endpoint-a</c>, as a host that keeps keys reports it.</summary>
        private sealed class KeyedFakeController : FakeController, ICoreAiCredentialUiController
        {
            public string GetKey(string endpointId)
            {
                return endpointId == "endpoint-a" ? "stored-key" : "";
            }

            public CoreAiRoutingUiResult ForgetKey(string endpointId)
            {
                return new CoreAiRoutingUiResult(ok: true);
            }
        }

        private class FakeController : ICoreAiRoutingUiController
        {
            private readonly Dictionary<string, string> _roleProfiles = new(comparer: StringComparer.Ordinal)
            {
                [key: BuiltInAgentRoleIds.Agent] = "profile-a",
                [key: "SmartChat"] = "profile-a"
            };

            public event Action Changed;

            public bool HasSubscriber(object owner)
            {
                foreach (Delegate subscriber in Changed?.GetInvocationList() ?? Array.Empty<Delegate>())
                    if (ReferenceEquals(objA: subscriber.Target, objB: owner))
                        return true;

                return false;
            }

            public LlmEndpointDescriptor LastSavedEndpoint { get; private set; }
            public string LastSessionKey { get; private set; }
            public bool HasProfiles { get; set; } = true;

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                if (!HasProfiles) return Array.Empty<LlmEndpointSnapshot>();

                return new[]
                {
                    new LlmEndpointSnapshot
                    {
                        Descriptor = new LlmEndpointDescriptor
                        {
                            EndpointId = "endpoint-a",
                            DisplayName = "API A",
                            Kind = LlmEndpointKind.HttpOpenAi,
                            BaseUrl = "https://example.test/v1",
                            Model = "model-a",
                            Active = true
                        },
                        State = LlmEndpointLifecycleState.Ready
                    }
                };
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                if (!HasProfiles) return Array.Empty<LlmRuntimeProfile>();

                return new[]
                {
                    new LlmRuntimeProfile
                    {
                        ProfileId = "profile-a",
                        DisplayName = "API A",
                        EndpointId = "endpoint-a"
                    }
                };
            }

            public string GetProfileForRole(string roleId)
            {
                return _roleProfiles.TryGetValue(key: roleId ?? "", value: out string profileId) ? profileId : "";
            }

            public CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId)
            {
                _roleProfiles[key: roleId] = profileId;
                Changed?.Invoke();
                return new CoreAiRoutingUiResult(ok: true);
            }

            public Task<CoreAiRoutingUiResult> SaveEndpointAsync(
                LlmEndpointDescriptor endpoint,
                string sessionApiKey,
                CancellationToken cancellationToken = default)
            {
                LastSavedEndpoint = endpoint;
                LastSessionKey = sessionApiKey;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }

            public Task<CoreAiRoutingUiResult> RemoveEndpointAsync(
                string endpointId,
                CancellationToken cancellationToken = default)
            {
                RemoveCalls++;
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }

            public int RemoveCalls { get; private set; }
        }
    }
}
