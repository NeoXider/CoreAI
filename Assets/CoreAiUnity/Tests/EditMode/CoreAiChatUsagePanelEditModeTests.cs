using System;
using System.Collections.Generic;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class CoreAiChatUsagePanelEditModeTests
    {
        private sealed class UsageStore : ILlmUsageTotalsStore
        {
            public int Loads;

            public LlmUsageState Load()
            {
                Loads++;
                return new LlmUsageState();
            }

            public void Save(LlmUsageState state)
            {
            }
        }

        private sealed class Tracker : ICoreAiUsageTracker
        {
            private Action _changed;
            public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

            public event Action Changed
            {
                add => _changed += value;
                remove => _changed -= value;
            }

            public long Input = 12300;
            public double? Cost = 0.04;
            public bool ThrowOnRead;

            public CoreAiUsageSnapshot GetSnapshot()
            {
                if (ThrowOnRead) throw new InvalidOperationException(message: "Synthetic usage source failure.");
                return new CoreAiUsageSnapshot(
                    lastTurn: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = Input, Output = 1100 },
                        estimatedCost: Cost),
                    session: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = Input * 2, Output = 2200 },
                        estimatedCost: Cost * 2));
            }

            public void Notify()
            {
                _changed?.Invoke();
            }
        }

        private GameObject _host;
        private CoreAiChatPanel _panel;
        private VisualElement _root;
        private ILlmUsageTotalsStore _previousStore;

        [SetUp]
        public void SetUp()
        {
            _previousStore = CoreAiApiUsage.Store;
            CoreAiApiUsage.Store = new UsageStore();
            _host = new GameObject(name: "headless-chat-usage");
            _host.SetActive(value: false);
            _panel = _host.AddComponent<CoreAiChatPanel>();
            _root = new VisualElement();
            VisualElement chat = new() { name = "coreai-chat-root" };
            chat.Add(child: new ScrollView { name = "coreai-chat-scroll" });
            VisualElement row = new();
            row.Add(child: new TextField { name = "coreai-chat-input" });
            row.Add(child: new Button { name = "coreai-chat-send" });
            chat.Add(child: row);
            _root.Add(child: chat);
            Set(field: "Root", value: _root);
        }

        [TearDown]
        public void TearDown()
        {
            Invoke(method: "ResetUiReferences");
            UnityEngine.Object.DestroyImmediate(obj: _host);
            CoreAiApiUsage.Store = _previousStore;
        }

        [Test]
        public void BoundPanel_ShowsMeasuredUsageAndLiveOffOnOffAndCurrencyChanges()
        {
            Tracker tracker = new();
            _panel.UsageTracker = tracker;
            Invoke(method: "BindUI");
            Label line = _root.Q<Label>(name: "coreai-chat-usage");
            Assert.IsNotNull(anObject: line);
            StringAssert.Contains(expected: "12.3k in / 1.1k out - $0.04", actual: line.text);
            StringAssert.Contains(expected: "Session:", actual: line.text);
            Assert.AreEqual(expected: 1, actual: tracker.Subscribers);
            _panel.UsageDisplayOptions.ShowUsage = false;
            Invoke(method: "RefreshUsageLine");
            Assert.AreEqual(expected: DisplayStyle.None, actual: line.style.display.value);
            _panel.UsageDisplayOptions.ShowUsage = true;
            _panel.UsageDisplayOptions.ShowCost = false;
            Invoke(method: "RefreshUsageLine");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: line.style.display.value);
            StringAssert.DoesNotContain(expected: "$", actual: line.text);
            _panel.UsageDisplayOptions.ShowCost = true;
            _panel.UsageDisplayOptions.CurrencySymbol = "USD ";
            Invoke(method: "RefreshUsageLine");
            StringAssert.Contains(expected: "USD 0.04", actual: line.text);
            _panel.UsageDisplayOptions.ShowUsage = false;
            Invoke(method: "RefreshUsageLine");
            Assert.AreEqual(expected: DisplayStyle.None, actual: line.style.display.value);
        }

        [Test]
        public void TrackerNotification_UpdatesTokensWithoutInventingAnUnknownPrice()
        {
            Tracker tracker = new() { Cost = null };
            _panel.UsageTracker = tracker;
            Invoke(method: "BindUI");
            Label line = _root.Q<Label>(name: "coreai-chat-usage");
            StringAssert.DoesNotContain(expected: "$", actual: line.text);
            tracker.Input = 42000;
            tracker.Notify();
            Invoke(method: "RefreshUsageLine");
            StringAssert.Contains(expected: "42k in", actual: line.text);
            StringAssert.DoesNotContain(expected: "$", actual: line.text);
        }

        [Test]
        public void RebindAndTrackerReplacement_KeepOneUsageLineAndReleaseOldSubscriptions()
        {
            Tracker first = new();
            Tracker replacement = new();
            _panel.UsageTracker = first;
            Invoke(method: "BindUI");
            _panel.UsageTracker = replacement;
            Invoke(method: "RefreshUsageLine");
            Assert.AreEqual(expected: 0, actual: first.Subscribers);
            Assert.AreEqual(expected: 1, actual: replacement.Subscribers);
            Invoke(method: "ResetUiReferences");
            Assert.AreEqual(expected: 0, actual: replacement.Subscribers);
            Set(field: "Root", value: _root);
            Invoke(method: "BindUI");
            Assert.AreEqual(expected: 1, actual: _root.Query<Label>(name: "coreai-chat-usage").ToList().Count);
            Assert.AreEqual(expected: 1, actual: replacement.Subscribers);
        }

        [Test]
        public void ReplacingUsageSource_AvoidsDefaultStorageAndCannotBreakChatCleanup()
        {
            UsageStore store = new();
            CoreAiApiUsage.Store = store;
            Tracker tracker = new() { ThrowOnRead = true };
            _panel.UsageTracker = tracker;
            Assert.DoesNotThrow(() => Invoke(method: "BindUI"));
            Assert.AreEqual(expected: 0, actual: store.Loads);
            Assert.AreEqual(expected: DisplayStyle.None,
                actual: _root.Q<Label>(name: "coreai-chat-usage").style.display.value);
            Assert.DoesNotThrow(() => _panel.ResetBusyStateWithoutCancellation());
            tracker.ThrowOnRead = false;
            tracker.Notify();
            Invoke(method: "RefreshUsageLine");
            Assert.AreEqual(expected: DisplayStyle.Flex,
                actual: _root.Q<Label>(name: "coreai-chat-usage").style.display.value);
        }

        [Test]
        public void RetryStatus_IsSeparateFromTheTranscriptAndClearsAfterTheWait()
        {
            Invoke(method: "BindUI");
            LlmRequestProgress progress = new();
            Set(field: "_activeUiProgress", value: progress);
            progress.ReportStatus(status: "Rate limited - retrying in 3s (attempt 2/6)");
            Invoke(method: "RefreshRetryStatus");
            Label status = _root.Q<Label>(name: "coreai-chat-retry-status");
            StringAssert.Contains(expected: "attempt 2/6", actual: status.text);
            Assert.IsNull(anObject: status.GetFirstAncestorOfType<ScrollView>());
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: status.style.display.value);
            progress.ReportStatus(status: "");
            Invoke(method: "RefreshRetryStatus");
            Assert.AreEqual(expected: DisplayStyle.None, actual: status.style.display.value);
            progress.ReportStatus(status: "Temporary failure - retrying in 1s (attempt 2/6)");
            Invoke(method: "RefreshRetryStatus");
            _panel.ResetBusyStateWithoutCancellation();
            Assert.AreEqual(expected: DisplayStyle.None, actual: status.style.display.value);
        }

        private void Set(string field, object value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: field, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(obj: _panel, value: value);
        }

        private void Invoke(string method)
        {
            typeof(CoreAiChatPanel)
                .GetMethod(name: method, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: _panel, parameters: null);
        }
    }
}
