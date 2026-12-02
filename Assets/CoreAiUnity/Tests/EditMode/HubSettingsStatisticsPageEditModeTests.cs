using System;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine.UIElements;

namespace CoreAI.Tests
{
    public sealed class HubSettingsStatisticsPageEditModeTests
    {
        private ILlmUsageTotalsStore _previousUsage;
        private ICoreAiDeviceKeyStore _previousKeys;

        private sealed class UsageStore : ILlmUsageTotalsStore
        {
            public string Json = "{}";

            public LlmUsageState Load()
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<LlmUsageState>(value: Json);
            }

            public void Save(LlmUsageState state)
            {
                Json = Newtonsoft.Json.JsonConvert.SerializeObject(value: state);
            }
        }

        private CoreAISettingsAsset _settings;
        private readonly List<HubSettingsPage> _pages = new();

        [SetUp]
        public void SetUp()
        {
            _previousUsage = CoreAiApiUsage.Store;
            _previousKeys = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new EditMode.MemoryDeviceKeyStore();
            CoreAiApiUsage.Store = new UsageStore();
            LlmSetupNavigation.Reset();
            LlmSetupNavigation.Enabled = true;
            _settings = UnityEngine.ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureClientOwnedApi(baseUrl: "http://old/v1", key: "existing-key", model: "old-model");
            CoreAISettingsAsset.SetInstance(settings: _settings);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiApiUsage.Store = _previousUsage;
            CoreAiDeviceKeys.Store = _previousKeys;
            LlmSetupNavigation.Reset();
            LlmSetupNavigation.Enabled = true;
            foreach (HubSettingsPage page in _pages) page.OnDestroyed();

            _pages.Clear();
            CoreAISettingsAsset.ResetInstance();
            if (_settings != null) UnityEngine.Object.DestroyImmediate(obj: _settings);
        }

        private HubSettingsPage Own(HubSettingsPage page)
        {
            _pages.Add(item: page);
            return page;
        }

        [Test]
        public void StatisticsShowsPendingProviderRequestsAndMeasuredUsageFromTheChatTracker()
        {
            using IDisposable pending = CoreAiApiUsage.TrackRequest(contextWindowTokens: 32768, local: false);
            VisualElement panel = HubPageWidgets.CreateApiUsagePanel(refresh: out Action refresh);
            Assert.IsTrue(condition: panel.Query<Label>().ToList()
                .Exists(label => label.text.Contains(value: "Provider requests in progress: 1")));
            Assert.IsFalse(condition: panel.Query<Label>().ToList()
                .Exists(label => label.text.Contains(value: "No provider usage")));

            CoreAiApiUsage.Record(endpoint: "mod-ai", model: "model", trace: "mod-turn", input: 123, output: 12,
                reasoning: 0, cacheRead: 0, cacheWrite: 0);
            pending.Dispose();
            refresh();

            Assert.AreEqual(expected: 123, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input);
            Assert.IsTrue(condition: panel.Query<Label>().ToList()
                .Exists(label => label.text.Contains(value: "123 in / 12 out")));
            Assert.IsFalse(condition: panel.Query<Label>().ToList()
                .Exists(label => label.text.Contains(value: "Provider requests in progress")));
        }

        [Test]
        public void StatisticsShowsLocalCostWhileTheProviderHasNoUsage()
        {
            VisualElement panel = HubPageWidgets.CreateApiUsagePanel(refresh: out Action refresh);
            using (CoreAiApiUsage.TrackRequest(contextWindowTokens: 0, local: true))
            {
                refresh();
                Assert.IsTrue(condition: panel.Query<Label>().ToList().Exists(label => label.text == "free (local)"));
            }
            refresh();
            Assert.IsTrue(condition: panel.Query<Label>().ToList().Exists(label => label.text == "free (local)"));
            Assert.IsFalse(condition: panel.Query<Label>().ToList()
                .Exists(label => label.text.Contains(value: "No provider usage")));
        }

        [Test]
        public void PlainHttpPrices_SurviveOpeningThePageAndAnUnrelatedApply()
        {
            CoreAiApiUsage.SetPrices(endpoint: CoreAiDeviceKeys.DefaultHttpEndpoint, input: 2, output: 5);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            page.CreatePageContent();
            TextField input = (TextField)typeof(HubSettingsPage)
                .GetField(name: "_inputPrice", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: page);
            Assert.AreEqual(expected: "2", actual: input.value);
            InvokePrivate(target: page, method: "Apply");
            Assert.AreEqual(expected: 2d,
                actual: CoreAiApiUsage.GetPrices(endpoint: CoreAiDeviceKeys.DefaultHttpEndpoint).Input);
            Assert.AreEqual(expected: 5d,
                actual: CoreAiApiUsage.GetPrices(endpoint: CoreAiDeviceKeys.DefaultHttpEndpoint).Output);
        }

        [Test]
        public void PlainHttpModelPicker_ManualClearReturnsToPromptSoTheSameModelCanBePickedAgain()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            DropdownField picker = FindDropdown(root: root, label: "Discovered models");
            TextField model = root.Query<TextField>().AtIndex(index: 2);
            picker.choices = new List<string> { "[ Fetch models to list ]", "picked-model" };
            model.value = "picked-model";
            InvokePrivate(target: page, method: "SyncHttpModelPicker");
            Assert.AreEqual(expected: "picked-model", actual: picker.value);
            model.value = "";
            InvokePrivate(target: page, method: "SyncHttpModelPicker");
            Assert.AreEqual(expected: picker.choices[index: 0], actual: picker.value);
            InvokePrivateStatic(type: typeof(HubSettingsPage), method: "CopyPickedModelInto", model, "picked-model");
            Assert.AreEqual(expected: "picked-model", actual: model.value);
        }

        [Test]
        public void PlainHttpModelPicker_PickingAModelHidesTheFieldPlaceholder()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            TextField model = root.Query<TextField>().AtIndex(index: 2);
            Label hint = model.Q<Label>(className: "coreai-hub-placeholder");
            Assert.IsNotNull(anObject: hint, message: "The HTTP model field must carry its hint.");
            HubSettingsPage.SetTextFieldValue(field: model, value: "");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: hint.style.display.value);

            InvokePrivateStatic(type: typeof(HubSettingsPage), method: "CopyPickedModelInto", model, "picked-model");

            Assert.AreEqual(expected: "picked-model", actual: model.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: hint.style.display.value,
                message: "A picked model must not leave the placeholder painted over the real id.");
        }

        [Test]
        public void StatisticsRefresh_KeepsTheSameResetButtonWhileUpdatingUsage()
        {
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "before", input: 4, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null);
            VisualElement usage = HubPageWidgets.CreateApiUsagePanel(refresh: out Action refresh);
            Button reset = usage.Q<Button>();

            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "after", input: 8, output: 2,
                reasoning: null, cacheRead: null, cacheWrite: null);
            refresh();

            Assert.AreSame(expected: reset, actual: usage.Q<Button>());
            Assert.IsNotNull(anObject: usage.Query<Label>()
                .Where(label => label.text.StartsWith(value: "8 in / 2 out", comparisonType: StringComparison.Ordinal))
                .First());
        }

        [Test]
        public void ReportedUsage_CostRoundTripResetAndEndpointModelIsolation()
        {
            UsageStore store = new();
            CoreAiApiUsage.Store = store;
            CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 2, output: 3);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model-a", trace: "turn", input: 1000000, output: 3000000,
                reasoning: 200, cacheRead: 500, cacheWrite: 100);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model-b", trace: "turn-2", input: 40, output: 20,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "other", model: "model-a", trace: "turn-3", input: 5, output: 6,
                reasoning: null, cacheRead: null, cacheWrite: null);
            IReadOnlyList<LlmEndpointUsage> rows = CoreAiApiUsage.Snapshot();
            Assert.AreEqual(expected: 3, actual: rows.Count);
            Assert.AreEqual(expected: 11d,
                actual: CoreAiApiUsage.GetPrices(endpoint: "cloud").Estimate(counts: rows[index: 0].Total));
            Assert.AreEqual(expected: 200, actual: rows[index: 0].Session.Reasoning);
            Assert.IsNull(anObject: new LlmTokenPrices().Estimate(counts: rows[index: 0].Total));
            CoreAiApiUsage.Store = store;
            rows = CoreAiApiUsage.Snapshot();
            Assert.AreEqual(expected: 1000000, actual: rows[index: 0].Total.Input);
            Assert.AreEqual(expected: 0, actual: rows[index: 0].Session.Input);
            Assert.AreEqual(expected: 0, actual: rows[index: 0].LastTurn.Input);
            CoreAiApiUsage.Reset(endpoint: "cloud");
            Assert.AreEqual(expected: 1, actual: CoreAiApiUsage.Snapshot().Count);
            CoreAiApiUsage.Store = store;
            Assert.AreEqual(expected: 1, actual: CoreAiApiUsage.Snapshot().Count);
        }

        [Test]
        public void MissingPlainHttpModel_TriggersSetupNavigation_ButAnUnrelatedBadRequestDoesNot()
        {
            Assert.IsTrue(condition: LlmSetupNavigation.IsSetupFailure(code: LlmErrorCode.InvalidRequest,
                detail: "No LLM model is configured. Set the model id on the CoreAI settings asset."));
            Assert.IsFalse(condition: LlmSetupNavigation.IsSetupFailure(code: LlmErrorCode.InvalidRequest,
                detail: "Unsupported parameter: temperature"));
        }

        [Test]
        public void HubNavigation_RuntimeOffOnOffControlsNextFailureWithoutTakingFocus()
        {
            UnityEngine.GameObject host = new(name: "headless-settings-navigation");
            host.SetActive(value: false);
            try
            {
                CoreAiHubWindow window = host.AddComponent<CoreAiHubWindow>();
                window.AutoOpenSettingsOnSetupFailure = false;
                LlmSetupNavigation.Request(failureId: "host-turn-1", reason: "Choose a model");
                Assert.IsFalse(condition: window.TryTakeSetupFailure(isTyping: false, reason: out string reason));
                window.AutoOpenSettingsOnSetupFailure = true;
                Assert.IsFalse(condition: window.TryTakeSetupFailure(isTyping: true, reason: out reason));
                Assert.IsTrue(condition: window.TryTakeSetupFailure(isTyping: false, reason: out reason));
                Assert.AreEqual(expected: "Choose a model", actual: reason);
                Assert.IsFalse(condition: window.TryTakeSetupFailure(isTyping: false, reason: out reason));
                window.AutoOpenSettingsOnSetupFailure = false;
                LlmSetupNavigation.Request(failureId: "host-turn-2", reason: "Enter a key");
                Assert.IsFalse(condition: window.TryTakeSetupFailure(isTyping: false, reason: out reason));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: host);
            }
        }

        [Test]
        public void SetupNavigation_RuntimeOffOnOffControlsTheNextFailureAndDropsQueuedNavigation()
        {
            LlmSetupNavigation.Enabled = false;
            LlmSetupNavigation.Request(failureId: "runtime-1", reason: "missing model");
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out string reason));
            LlmSetupNavigation.Enabled = true;
            LlmSetupNavigation.Request(failureId: "runtime-1", reason: "missing model");
            Assert.IsTrue(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            LlmSetupNavigation.Request(failureId: "runtime-2", reason: "missing key");
            LlmSetupNavigation.Enabled = false;
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            LlmSetupNavigation.Enabled = true;
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            LlmSetupNavigation.Enabled = false;
        }

        [Test]
        public void SetupNavigation_DefersWhileTypingAndConsumesEachFailureOnce()
        {
            LlmSetupNavigation.Request(failureId: "turn-1", reason: "API key required");
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: true, reason: out string reason));
            Assert.IsTrue(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            Assert.AreEqual(expected: "API key required", actual: reason);
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            LlmSetupNavigation.Request(failureId: "turn-1", reason: "same failure");
            Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
            LlmSetupNavigation.Request(failureId: "turn-2", reason: "Choose a model");
            Assert.IsTrue(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
        }

        [Test]
        public void CurrentActionRow_TracksDirtyRevertedAndSavedFields()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Button save = root.Q<Button>(name: "coreai-settings-save");
            Assert.AreEqual(expected: "coreai-settings-current-actions", actual: save.parent.name);
            Assert.AreEqual(expected: "Saved", actual: save.text);
            Assert.IsFalse(condition: save.enabledSelf);
            TextField model = (TextField)typeof(HubSettingsPage)
                .GetField(name: "_model", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: page);
            model.value = "new-model";
            typeof(HubSettingsPage).GetMethod(name: "UpdateSaveState",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: page, parameters: null);
            Assert.AreEqual(expected: "Apply", actual: save.text);
            Assert.IsTrue(condition: save.enabledSelf);
            model.value = "old-model";
            typeof(HubSettingsPage).GetMethod(name: "UpdateSaveState",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: page, parameters: null);
            Assert.IsFalse(condition: save.enabledSelf);
            Assert.IsNotNull(anObject: root.Q(name: "coreai-api-usage"));
            VisualElement stats = (VisualElement)new HubStatisticsPage().CreatePageContent();
            Assert.IsNotNull(anObject: stats.Q(name: "coreai-api-usage"));
        }

        [Test]
        public void HubScrollPolicy_AppliesReducedBrowserSpeedToRootAndNestedScrollViews()
        {
            ScrollView root = new();
            ScrollView nested = new();
            root.Add(child: nested);
            float browser = HubPageWidgets.DefaultWheelScrollSize(platform: UnityEngine.RuntimePlatform.WebGLPlayer);
            Assert.Greater(arg1: browser, arg2: 0f);
            Assert.Less(arg1: browser,
                arg2: HubPageWidgets.DefaultWheelScrollSize(platform: UnityEngine.RuntimePlatform.WindowsPlayer));
            HubPageWidgets.ConfigureScrollViews(root: root, wheelScrollSize: browser);
            Assert.AreEqual(expected: browser, actual: root.mouseWheelScrollSize);
            Assert.AreEqual(expected: browser, actual: nested.mouseWheelScrollSize);
        }

        [Test]
        public void WheelStep_IsOneAndAHalfTimesFaster_ChangesAtRuntime_AndAFollowedScrollViewFollows()
        {
            Assert.AreEqual(expected: 27f, actual: CoreAiWheelScroll.StepFor(platform: UnityEngine.RuntimePlatform.WindowsPlayer));
            Assert.AreEqual(expected: 6f, actual: CoreAiWheelScroll.StepFor(platform: UnityEngine.RuntimePlatform.WebGLPlayer));
            Assert.AreEqual(expected: CoreAiWheelScroll.StepFor(platform: UnityEngine.RuntimePlatform.WebGLPlayer),
                actual: HubPageWidgets.DefaultWheelScrollSize(platform: UnityEngine.RuntimePlatform.WebGLPlayer),
                message: "The Hub reads the one shared step.");
            ScrollView existing = new();
            ScrollView nested = new();
            existing.Add(child: nested);
            try
            {
                IDisposable follow = CoreAiWheelScroll.Follow(root: existing);
                Assert.AreEqual(expected: CoreAiWheelScroll.Current, actual: existing.mouseWheelScrollSize);
                CoreAiWheelScroll.DesktopStep = 40f;
                CoreAiWheelScroll.BrowserStep = 9f;
                Assert.AreEqual(expected: CoreAiWheelScroll.Current, actual: existing.mouseWheelScrollSize,
                    message: "A runtime change reaches a scroll view that already exists.");
                Assert.AreEqual(expected: CoreAiWheelScroll.Current, actual: nested.mouseWheelScrollSize);
                follow.Dispose();
                float kept = existing.mouseWheelScrollSize;
                CoreAiWheelScroll.DesktopStep = 50f;
                CoreAiWheelScroll.BrowserStep = 11f;
                Assert.AreEqual(expected: kept, actual: existing.mouseWheelScrollSize, message: "A disposed follow stops.");
            }
            finally
            {
                CoreAiWheelScroll.DesktopStep = 0f;
                CoreAiWheelScroll.BrowserStep = 0f;
            }

            Assert.AreEqual(expected: CoreAiWheelScroll.DefaultDesktopStep, actual: CoreAiWheelScroll.DesktopStep,
                message: "Zero or less restores the default.");
        }

        [Test]
        public void SettingsPage_BuildsEditableAiBackendSurface()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));

            VisualElement root = page.CreatePageContent() as VisualElement;

            Assert.IsNotNull(anObject: root);
            Assert.IsNotNull(anObject: root.Q<DropdownField>());
            Assert.IsNotNull(anObject: root.Q<TextField>());
            Assert.IsNotNull(anObject: root.Q<Button>(name: "coreai-settings-save"));
            Assert.IsNotNull(anObject: FindButton(root: root, text: "Test backend"));
            Assert.AreEqual(expected: "AI Settings", actual: page.DisplayName);
        }

        [TestCase(arg1: "http://old/v2", arg2: true)]
        [TestCase(arg1: "http://new/v1", arg2: false)]
        [TestCase(arg1: "http://old:8080/v1", arg2: false)]
        [TestCase(arg1: "https://old/v1", arg2: false)]
        public void SettingsPage_ApplyHttp_KeepsExistingKeyWhenFieldIsBlankOnlyOnTheSameOrigin(string address,
            bool keepKey)
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();

            DropdownField mode = root.Q<DropdownField>(name: "coreai-backend-mode");
            TextField baseUrl = root.Query<TextField>().AtIndex(index: 0);
            TextField apiKey = root.Query<TextField>().AtIndex(index: 1);
            TextField model = root.Query<TextField>().AtIndex(index: 2);

            mode.value = "HTTP API";
            baseUrl.value = address;
            apiKey.value = "";
            model.value = "new-model";

            InvokePrivate(target: page, method: "Apply");

            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: address, actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: keepKey ? "existing-key" : "", actual: _settings.ApiKey);
            if (!keepKey)
            {
                Label status = (Label)typeof(HubSettingsPage).GetField(name: "_status",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj: page);
                StringAssert.Contains(expected: "server origin changed", actual: status.text);
            }
            Assert.AreEqual(expected: "new-model", actual: _settings.ModelName);
        }

        [Test]
        public void SettingsPage_ApplyHttp_WhenOverrideTemperatureOff_UsesModelDefault()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();

            DropdownField mode = root.Q<DropdownField>(name: "coreai-backend-mode");
            TextField baseUrl = root.Query<TextField>().AtIndex(index: 0);
            TextField apiKey = root.Query<TextField>().AtIndex(index: 1);
            TextField model = root.Query<TextField>().AtIndex(index: 2);
            Toggle overrideTemp = FindToggle(root: root, label: "Override temperature");

            mode.value = "HTTP API";
            baseUrl.value = "http://new/v1";
            apiKey.value = "new-key";
            model.value = "new-model";
            overrideTemp.value = false;

            InvokePrivate(target: page, method: "Apply");

            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.IsFalse(condition: _settings.OverrideTemperature,
                message: "With override off, the backend should use its own default sampling temperature.");
        }

        [Test]
        public void SettingsPage_ModelPicker_SelectingDiscoveredModel_WritesHttpModelField()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();

            DropdownField mode = root.Q<DropdownField>(name: "coreai-backend-mode");
            TextField model = root.Query<TextField>().AtIndex(index: 2);
            mode.value = "HTTP API";

            DropdownField modelPicker = FindDropdown(root: root, label: "Discovered models");
            Assert.IsNotNull(anObject: modelPicker);

            CoreAiModelListResult result = new(ok: true, models: new[]
            {
                "gpt-image-2", "qwen3.5-4b", "gpt-realtime-2", "llama-3.1-8b-2026-01-01", "llama-3.1-8b",
                "text-embedding-3-small", "gpt-audio-1"
            }, error: "");
            object discovery = typeof(HubSettingsPage)
                .GetField(name: "_httpDiscovery", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: page);
            discovery.GetType().GetMethod(name: "SetResult")
                .Invoke(obj: discovery, parameters: new object[] { result, model.value, new LlmModelListArranger() });

            // The picker must not silently land on a real model without notifying (that was the bug:
            // the first fetched model used to be pre-selected via SetValueWithoutNotify, so it never
            // reached HTTP model unless the user reselected a different entry and back).
            Assert.AreEqual(expected: "qwen3.5-4b", actual: modelPicker.choices[index: 1]);
            CollectionAssert.AreEqual(expected: new[]
            {
                "qwen3.5-4b", "llama-3.1-8b", "gpt-audio-1", "gpt-image-2", "gpt-realtime-2", "text-embedding-3-small"
            }, actual: modelPicker.choices.GetRange(index: 1, count: modelPicker.choices.Count - 1),
                message: "the dated snapshot of a listed alias waits behind Show older models");
            Assert.AreNotEqual(expected: "llama-3.1-8b", actual: modelPicker.value);
            Assert.AreEqual(expected: "old-model", actual: model.value,
                message: "Populating the picker alone must not touch HTTP model.");

            // Picking the first real model — previously a silent no-op — must now reach HTTP model.
            // WHY: a detached DropdownField dispatches no ChangeEvent (event delivery needs an attached
            // panel), so drive the exact copy the picker's callback runs instead of setting picker.value.
            InvokePrivateStatic(type: typeof(HubSettingsPage), method: "CopyPickedModelInto", model, "llama-3.1-8b");
            Assert.AreEqual(expected: "llama-3.1-8b", actual: model.value);

            // The picker must still refuse to copy a non-model prompt into HTTP model.
            InvokePrivateStatic(type: typeof(HubSettingsPage), method: "CopyPickedModelInto", model,
                modelPicker.choices[index: 0]);
            Assert.AreEqual(expected: "llama-3.1-8b", actual: model.value,
                message: "Selecting the prompt entry must not overwrite HTTP model.");
        }

        [Test]
        public void SettingsPage_ModelPicker_HidesOlderModels_ShowsThemOnTheSwitch_AndKeepsTheSelectedOne()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Q<DropdownField>(name: "coreai-backend-mode").value = "HTTP API";
            DropdownField modelPicker = FindDropdown(root: root, label: "Discovered models");
            Toggle older = root.Q<Toggle>(name: "coreai-http-model-older");
            Assert.IsNotNull(anObject: older);
            Assert.AreEqual(expected: DisplayStyle.None, actual: older.style.display.value,
                message: "no list, no switch");

            CoreAiModelListResult result = new(ok: true, models: new[]
                { "gpt-6.1-sol", "gpt-6-luna", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6.2-astra" }, error: "");
            object discovery = typeof(HubSettingsPage)
                .GetField(name: "_httpDiscovery", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: page);
            MethodInfo setResult = discovery.GetType().GetMethod(name: "SetResult");
            setResult.Invoke(obj: discovery, parameters: new object[] { result, "", new LlmModelListArranger() });

            CollectionAssert.AreEqual(expected: new[] { "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna" },
                actual: modelPicker.choices.GetRange(index: 1, count: modelPicker.choices.Count - 1));
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: older.style.display.value);
            Assert.AreEqual(expected: "Show older models (1)", actual: older.label);

            discovery.GetType().GetMethod(name: "SetShowOlder").Invoke(obj: discovery, parameters: new object[] { true });
            CollectionAssert.AreEqual(expected: new[]
                    { "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6-luna" },
                actual: modelPicker.choices.GetRange(index: 1, count: modelPicker.choices.Count - 1));
            discovery.GetType().GetMethod(name: "SetShowOlder").Invoke(obj: discovery, parameters: new object[] { false });

            discovery.GetType().GetMethod(name: "Sync").Invoke(obj: discovery, parameters: new object[] { "gpt-6.1-sol" });
            CollectionAssert.Contains(collection: modelPicker.choices, actual: "gpt-6.1-sol",
                message: "the selected model is shown even though a newer sol is listed");
            Assert.AreEqual(expected: "gpt-6.1-sol", actual: modelPicker.value);

            setResult.Invoke(obj: discovery,
                parameters: new object[] { result, "", new LlmModelListArranger(hideSuperseded: false) });
            Assert.AreEqual(expected: 6, actual: modelPicker.choices.Count, message: "the prompt and every model");
            Assert.AreEqual(expected: DisplayStyle.None, actual: older.style.display.value,
                message: "nothing hidden, no switch");
        }

        [Test]
        public void SettingsPage_TestBadge_SitsBesideTheButton_AndSaysAnsweredOrWhyNot()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Label badge = root.Q<Label>(name: HubSettingsPage.TestBadgeName);
            Assert.IsNotNull(anObject: badge);
            Button test = root.Query<Button>().Where(button => button.text == HubSettingsPage.TestConnectionLabel)
                .First();
            Assert.AreSame(expected: test.parent, actual: badge.parent, message: "the badge shares the button's row");
            Assert.AreEqual(expected: test.parent.IndexOf(element: test) + 1, actual: badge.parent.IndexOf(element: badge),
                message: "immediately beside the button");
            Assert.AreEqual(expected: DisplayStyle.None, actual: badge.style.display.value, message: "hidden before a test");

            int token = page.ShowTestRunning();
            Assert.AreEqual(expected: "Testing...", actual: badge.text);
            Assert.IsTrue(condition: badge.ClassListContains(cls: "coreai-hub-test-badge--running"));

            page.ShowTestResult(token: token,
                result: new LlmConnectionCheckResult { Ok = true, LatencyMs = 600, Model = "m", AnsweredModel = "m-1" });
            Assert.AreEqual(expected: "OK \u00B7 Answered in 0.6 s by m-1", actual: badge.text);
            Assert.IsTrue(condition: badge.ClassListContains(cls: "coreai-hub-test-badge--ok"));
            Assert.IsFalse(condition: badge.ClassListContains(cls: "coreai-hub-test-badge--running"));
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: badge.style.display.value);

            (LlmConnectionCheckResult result, string text)[] failures =
            {
                (new LlmConnectionCheckResult { Problem = LlmConnectionProblem.KeyRefused, StatusCode = 401 },
                    "\u00D7 No reply: 401 wrong key"),
                (new LlmConnectionCheckResult { Problem = LlmConnectionProblem.Unreachable },
                    "\u00D7 No reply: cannot reach the server"),
                (new LlmConnectionCheckResult { Problem = LlmConnectionProblem.ModelNotFound, StatusCode = 404 },
                    "\u00D7 No reply: model not found"),
                (new LlmConnectionCheckResult { Problem = LlmConnectionProblem.Timeout, TimedOutAfterSeconds = 45 },
                    "\u00D7 Timed out after 45 s")
            };
            foreach ((LlmConnectionCheckResult result, string text) in failures)
            {
                page.ShowTestResult(token: page.ShowTestRunning(), result: result);
                Assert.AreEqual(expected: text, actual: badge.text);
                Assert.IsTrue(condition: badge.ClassListContains(cls: "coreai-hub-test-badge--fail"), message: text);
                Assert.IsFalse(condition: badge.ClassListContains(cls: "coreai-hub-test-badge--ok"), message: text);
            }

            page.ShowTestCancelled(token: page.ShowTestRunning());
            Assert.AreEqual(expected: "\u00D7 Test cancelled", actual: badge.text);
        }

        [Test]
        public void SettingsPage_TestBadge_ClearsOnAnEdit_AndDropsAResultThatArrivesAfterIt()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            Label badge = root.Q<Label>(name: HubSettingsPage.TestBadgeName);
            LlmConnectionCheckResult answered = new() { Ok = true, LatencyMs = 1200, Model = "m" };

            page.ShowTestResult(token: page.ShowTestRunning(), result: answered);
            // WHY the method and not the field: a detached TextField dispatches no ChangeEvent; the address, key and
            // model fields of both groups call exactly this from their change callbacks.
            page.ClearTestBadge();
            Assert.AreEqual(expected: HubSettingsPage.TestBadgeState.None, actual: page.TestBadgeShows);
            Assert.AreEqual(expected: DisplayStyle.None, actual: badge.style.display.value);

            int running = page.ShowTestRunning();
            page.ClearTestBadge();
            page.ShowTestResult(token: running, result: answered);
            Assert.AreEqual(expected: HubSettingsPage.TestBadgeState.None, actual: page.TestBadgeShows,
                message: "a verdict about values edited away is not shown");

            page.ShowTestResult(token: page.ShowTestRunning(), result: answered);
            Assert.AreEqual(expected: "OK \u00B7 Answered in 1.2 s by m", actual: badge.text);
            Assert.AreEqual(expected: 45, actual: page.ConnectionTestTimeoutSeconds);
            page.ConnectionTestTimeoutSeconds = 10;
            Assert.AreEqual(expected: 10, actual: page.ConnectionTestTimeoutSeconds, message: "the timeout is a runtime knob");
        }

        [Test]
        public void SettingsPage_RefreshFromStatus_SyncsModeWhenNotFocused()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            DropdownField mode = root.Q<DropdownField>(name: "coreai-backend-mode");

            Assert.AreEqual(expected: "HTTP API", actual: mode.value);

            // Simulate a stale display (e.g. left over from a prior status) and confirm a normal,
            // unfocused refresh still re-syncs it from the persisted backend status.
            mode.SetValueWithoutNotify(newValue: "Auto");
            InvokePrivate(target: page, method: "RefreshFromStatus");

            Assert.AreEqual(expected: "HTTP API", actual: mode.value,
                message: "Without focus, RefreshFromStatus must still re-sync Mode from the persisted status.");
        }

        [Test]
        public void IsFocusWithin_ReturnsFalse_ForUnattachedElement()
        {
            VisualElement element = new();

            bool result = (bool)typeof(HubSettingsPage)
                .GetMethod(name: "IsFocusWithin", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(obj: null, parameters: new object[] { element });

            Assert.IsFalse(condition: result);
        }

        [Test]
        public void StatisticsPage_ShowsDerivedDiagnosticsAndReset()
        {
            InMemoryAiOrchestrationMetrics metrics = new();
            metrics.RecordLlmCompletion(roleId: "writer", traceId: "t1", ok: true, wallMs: 100);
            metrics.RecordLlmCompletion(roleId: "writer", traceId: "t2", ok: false, wallMs: 300);
            metrics.RecordStructuredRetry(roleId: "writer", traceId: "t2", reason: "invalid-json");
            metrics.RecordCommandPublished(roleId: "writer", traceId: "t2");
            HubStatisticsPage page = new(metrics: metrics, settings: _settings);

            VisualElement root = page.CreatePageContent() as VisualElement;

            Assert.IsNotNull(anObject: root);
            Assert.IsNotNull(anObject: FindButton(root: root, text: "Reset counters"));

            InvokePrivate(target: page, method: "ResetMetrics");

            Assert.AreEqual(expected: 0, actual: metrics.TotalCompletions);
            Assert.AreEqual(expected: 0, actual: metrics.CommandsPublished);
        }

        private static Button FindButton(VisualElement root, string text)
        {
            foreach (Button button in root.Query<Button>().ToList())
                if (button.text == text)
                    return button;

            return null;
        }

        // WHY: query by label, not root.Q<Toggle>() — the Advanced foldout's own expand toggle is a
        // Toggle too, so the first Toggle in the tree is no longer the Override temperature one.
        private static Toggle FindToggle(VisualElement root, string label)
        {
            foreach (Toggle toggle in root.Query<Toggle>().ToList())
                if (toggle.label == label)
                    return toggle;

            return null;
        }

        private static void InvokePrivate(object target, string method)
        {
            target.GetType()
                .GetMethod(name: method, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: target, parameters: null);
        }

        private static void InvokePrivateStatic(System.Type type, string method, params object[] args)
        {
            type.GetMethod(name: method, bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(obj: null, parameters: args);
        }

        private static DropdownField FindDropdown(VisualElement root, string label)
        {
            foreach (DropdownField dropdown in root.Query<DropdownField>().ToList())
                if (dropdown.label == label)
                    return dropdown;

            return null;
        }
    }
}
