using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using CoreAI.Chat;
using CoreAI.ChatMarkdown;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Regression pins for the chat panel paths that render or re-render transcript content:
    /// the WebGL render cap must sit on the single bubble-append entry point (so the streaming and
    /// persisted-history paths cannot bypass it), the typing animation must not accumulate scheduled
    /// jobs, deferred scroll jobs must survive the panel being torn down under them, and disabling the
    /// panel must leave the embedded tree re-bindable.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelRenderPathsEditModeTests
    {
        private const string HugeAssistantAnswerMarker = "coreai-huge-answer";

        [Test]
        public void AddMessage_OversizedAssistantText_IsClampedForRender()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();

            ctx.Panel.AddMessage(text: HugeAssistantAnswer(), isUser: false);

            Assert.LessOrEqual(
                arg1: SingleAiLabelText(scroll: ctx.Scroll).Length,
                arg2: MaxRenderedBubbleLength,
                message: "Rendering an oversized bubble overflows UI Toolkit's GPU vertex buffer and crashes WebGL.");
        }

        [Test]
        public void RightClickMessage_CopiesWithoutFirstFocusingTheBubble()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            ctx.Panel.ConfigureEndpointPopup(bounds: () => ctx.Document.rootVisualElement, openModelSettings: () => { });
            ctx.Panel.AddMessage(text: "Copy this answer", isUser: true);
            Label label = ctx.Scroll.Q<Label>(className: "coreai-user-message");
            label.focusable = false;
            string copied = null;
            System.Action<string> previous = CoreAiMarkdownClipboard.Writer;
            CoreAiMarkdownClipboard.Writer = text => copied = text;
            try
            {
                using PointerUpEvent click = PointerUpEvent.GetPooled(systemEvent:
                    new Event { type = EventType.MouseUp, button = 1 });
                click.target = label;
                label.SendEvent(e: click);
                VisualElement popup = ctx.Document.rootVisualElement.Q(name: "coreai-anchored-menu");
                Assert.IsNotNull(anObject: popup);
                HubContractRegressionTests.Submit(control: popup.Q<Button>(className: "coreai-anchored-menu-row"));
                Assert.AreEqual(expected: "Copy this answer", actual: copied);
            }
            finally
            {
                CoreAiMarkdownClipboard.Writer = previous;
            }
        }

        [Test]
        public void ReloadTranscriptFromStore_ShowsWhatTheStoreNowHolds()
        {
            // WHY: since 7.62 HydrateStartupMessagesFromStore keeps the rows of a transcript already on screen, so
            // a host that imported history into the store had no way to show it short of clearing the chat.
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            CoreAI.Ai.InMemoryAgentMemoryStore store = new();
            store.AppendChatMessage(roleId: "SmartChat", role: "user", content: "first question");
            store.AppendChatMessage(roleId: "SmartChat", role: "assistant", content: "first answer");
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
                { RoleId = "SmartChat", LoadPersistedChatOnStartup = true, WelcomeMessage = "" });
            ctx.Panel.ChatService = new CoreAiChatService(orchestrator: new SilentOrchestrator(), memoryStore: store);
            Assert.IsTrue(condition: ctx.Panel.ReloadTranscriptFromStore());
            store.AppendChatMessage(roleId: "SmartChat", role: "user", content: "imported question");
            store.AppendChatMessage(roleId: "SmartChat", role: "assistant", content: "imported answer");

            bool reloaded = ctx.Panel.ReloadTranscriptFromStore();

            Assert.IsTrue(condition: reloaded);
            List<string> texts = ctx.Scroll.Query<Label>().ToList().Select(label => label.text).ToList();
            Assert.AreEqual(expected: 1, actual: texts.Count(text => text.Contains(value: "first answer")),
                message: "The rows on screen are replaced, not duplicated.");
            Assert.AreEqual(expected: 1, actual: texts.Count(text => text.Contains(value: "imported answer")),
                message: "What the host added to the store is shown.");
        }

        private sealed class SilentOrchestrator : CoreAI.Ai.IAiOrchestrationService
        {
            public System.Threading.Tasks.Task<string> RunTaskAsync(CoreAI.Ai.AiTaskRequest task,
                System.Threading.CancellationToken cancellationToken = default)
            {
                return System.Threading.Tasks.Task.FromResult(result: "");
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        [Test]
        public void RoleTranscriptCacheRestore_OversizedAssistantText_IsClampedForRender()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();

            SetPrivateField(panel: ctx.Panel, fieldName: "_activeRoleId", value: "RoleA");
            ctx.Panel.AddMessage(text: HugeAssistantAnswer(), isUser: false);
            SetPrivateField(panel: ctx.Panel, fieldName: "_activeRoleId", value: "RoleB");
            InvokePrivate(panel: ctx.Panel, methodName: "HydrateStartupMessagesFromStore");
            SetPrivateField(panel: ctx.Panel, fieldName: "_activeRoleId", value: "RoleA");
            InvokePrivate(panel: ctx.Panel, methodName: "HydrateStartupMessagesFromStore");

            StringAssert.StartsWith(expected: HugeAssistantAnswerMarker, actual: SingleAiLabelText(scroll: ctx.Scroll));
            Assert.LessOrEqual(
                arg1: SingleAiLabelText(scroll: ctx.Scroll).Length,
                arg2: MaxRenderedBubbleLength,
                message: "Restoring the rendered answer must preserve the WebGL render cap.");
        }

        [Test]
        public void ShowTypingIndicator_CalledTwice_StopsThePreviousAnimation()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            VisualElement indicator = new();
            Label typingLabel = new();
            indicator.Add(child: typingLabel);
            ctx.Document.rootVisualElement.Add(child: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingIndicator", value: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingLabel", value: typingLabel);

            ctx.Panel.ShowTypingIndicator();
            IVisualElementScheduledItem first =
                GetPrivateField<IVisualElementScheduledItem>(panel: ctx.Panel, fieldName: "_typingAnimation");
            Assert.IsNotNull(anObject: first, message: "The first call must schedule the dot animation.");

            ctx.Panel.ShowTypingIndicator();
            IVisualElementScheduledItem second =
                GetPrivateField<IVisualElementScheduledItem>(panel: ctx.Panel, fieldName: "_typingAnimation");

            Assert.AreNotSame(expected: first, actual: second,
                message: "A second call schedules a new animation item.");
            Assert.IsFalse(
                condition: first.isActive,
                message: "Streaming calls ShowTypingIndicator per chunk: leaking the previous repeating job floods " +
                         "the scheduler and makes the tool-progress hint flicker.");
        }

        [Test]
        public void ShowTypingIndicator_WithoutAuthoredDots_CreatesThreeDotElements()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            VisualElement indicator = new();
            Label typingLabel = new();
            indicator.Add(child: typingLabel);
            ctx.Document.rootVisualElement.Add(child: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingIndicator", value: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingLabel", value: typingLabel);

            ctx.Panel.ShowTypingIndicator();

            VisualElement dots = indicator.Q<VisualElement>(name: "coreai-typing-dots");
            Assert.IsNotNull(anObject: dots,
                message: "A host UXML that predates the dots must still get them built in code.");
            Assert.AreEqual(expected: 3, actual: dots.childCount,
                message: "The indicator animates three separate dot elements.");
            Assert.IsTrue(condition: dots[key: 2].ClassListContains(cls: "coreai-typing-dot--3"),
                message: "Per-dot classes carry the USS transition-delay stagger.");
        }

        [Test]
        public void HideTypingIndicator_ClearsThePulseClass()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            VisualElement indicator = new();
            Label typingLabel = new();
            indicator.Add(child: typingLabel);
            ctx.Document.rootVisualElement.Add(child: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingIndicator", value: indicator);
            SetPrivateField(panel: ctx.Panel, fieldName: "TypingLabel", value: typingLabel);

            ctx.Panel.ShowTypingIndicator();
            VisualElement dots = indicator.Q<VisualElement>(name: "coreai-typing-dots");
            dots.AddToClassList(className: "coreai-typing-dots--pulse");

            ctx.Panel.HideTypingIndicator();

            Assert.IsFalse(condition: dots.ClassListContains(cls: "coreai-typing-dots--pulse"),
                message: "A hidden indicator must not come back mid-transition on a stale pulse class.");
        }

        [Test]
        public void OnDisable_ClearsEmbeddedTreeBuiltFlag_SoReEnableRebindsTheUi()
        {
            GameObject go = new(name: "CoreAiChatPanel_EmbeddedRebind_Test");
            go.SetActive(value: false);
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                SetPrivateField(panel: panel, fieldName: "_embeddedHostMode", value: true);
                SetPrivateField(panel: panel, fieldName: "_embeddedTreeBuilt", value: true);

                InvokePrivate(panel: panel, methodName: "OnDisable");

                Assert.IsFalse(
                    condition: GetPrivateField<bool>(panel: panel, fieldName: "_embeddedTreeBuilt"),
                    message:
                    "OnDisable nulls every UI reference, so BuildEmbeddedChatTree must run again on re-enable " +
                    "— otherwise the embedded chat renders but reacts to nothing.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void ScheduledScrollJob_AfterUiReferencesCleared_IsSkippedInsteadOfDereferencingNull()
        {
            using PanelCtx ctx = NewPanelWithAttachedScroll();
            int runs = 0;
            System.Action job = () => runs++;

            InvokePrivate(panel: ctx.Panel, methodName: "RunMessageScrollJob", job);
            Assert.AreEqual(expected: 1, actual: runs,
                message: "A live panel must still run the scroll work it scheduled.");

            // ResetUiReferences() is what teardown and every UI rebuild run. It does NOT kill the jobs
            // already queued on the ScrollView: they keep firing on the still-live visual tree until
            // Unity detaches it, and one landing in that window used to dereference the nulled field.
            InvokePrivate(panel: ctx.Panel, methodName: "ResetUiReferences");

            Assert.DoesNotThrow(
                () => InvokePrivate(panel: ctx.Panel, methodName: "RunMessageScrollJob", job),
                message: "A scroll job firing after the UI references were cleared must bail out, not throw " +
                         "NullReferenceException out of BaseRuntimePanel.Update.");
            Assert.AreEqual(expected: 1, actual: runs,
                message: "The job body must not run once MessageScroll is gone.");
        }

        [Test]
        public void TypingDotsPulseInterval_CoversTheStyleSheetWave()
        {
            string uss = ReadTypingDotsStyleSheetText();
            int durationMs = MaxTimeMilliseconds(uss: uss, property: "transition-duration");
            int lastDelayMs = MaxTimeMilliseconds(uss: uss, property: "transition-delay");

            Assert.Greater(arg1: durationMs, arg2: 0,
                message: "The dot transition must declare a duration in the stylesheet.");
            Assert.GreaterOrEqual(
                arg1: PrivateConstInt(fieldName: "TypingDotsPulseIntervalMilliseconds"),
                arg2: durationMs + lastDelayMs,
                message: "The class flip that drives the dots must not reverse a wave that is still travelling. " +
                         "The interval lives in C# and the timing in USS, so this pin is the only thing that " +
                         "notices when one of the two moves.");
        }

        // ---------- helpers ----------

        /// <summary>Clamped length plus the closing marker the render cap appends.</summary>
        private static int MaxRenderedBubbleLength => CoreAiChatPanel.MaxAssistantRenderChars + 32;

        /// <summary>Raw text of the shipped typing-dots stylesheet, wherever the package is mounted.</summary>
        private static string ReadTypingDotsStyleSheetText()
        {
            string[] guids = AssetDatabase.FindAssets(filter: "CoreAiChatTypingDots t:StyleSheet");
            Assert.IsNotEmpty(
                collection: guids,
                message: "CoreAiChatTypingDots.uss must ship with the package — the panel loads it by resource path " +
                         "so hosts with their own chat UXML still get the animation.");

            return File.ReadAllText(path: AssetDatabase.GUIDToAssetPath(guid: guids[0]));
        }

        /// <summary>Largest time value declared for <paramref name="property"/> anywhere in the sheet.</summary>
        private static int MaxTimeMilliseconds(string uss, string property)
        {
            int max = 0;
            foreach (Match declaration in Regex.Matches(input: uss,
                         pattern: Regex.Escape(str: property) + @"\s*:\s*([^;}]+)"))
            foreach (Match time in Regex.Matches(input: declaration.Groups[groupnum: 1].Value,
                         pattern: @"([0-9]*\.?[0-9]+)\s*(ms|s)\b"))
            {
                float value = float.Parse(s: time.Groups[groupnum: 1].Value, provider: CultureInfo.InvariantCulture);
                int milliseconds = time.Groups[groupnum: 2].Value == "s" ? (int)(value * 1000f) : (int)value;
                if (milliseconds > max) max = milliseconds;
            }

            return max;
        }

        private static int PrivateConstInt(string fieldName)
        {
            FieldInfo field = typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Const '{fieldName}' not found on CoreAiChatPanel.");
            return (int)field.GetRawConstantValue();
        }

        private static string HugeAssistantAnswer()
        {
            return HugeAssistantAnswerMarker + new string(c: 'x', count: 20_000);
        }

        private static string SingleAiLabelText(ScrollView scroll)
        {
            List<Label> labels = scroll.contentContainer
                .Query<Label>().Class(classname: "coreai-ai-message").ToList();

            Assert.AreEqual(expected: 1, actual: labels.Count, message: "Exactly one assistant bubble expected.");
            return labels.Single().text;
        }

        private readonly struct PanelCtx : System.IDisposable
        {
            public readonly GameObject Go;
            public readonly GameObject PanelHost;
            public readonly PanelSettings PanelSettings;
            public readonly UIDocument Document;
            public readonly CoreAiChatPanel Panel;
            public readonly ScrollView Scroll;

            public PanelCtx(
                GameObject go,
                GameObject panelHost,
                PanelSettings panelSettings,
                UIDocument document,
                CoreAiChatPanel panel,
                ScrollView scroll)
            {
                Go = go;
                PanelHost = panelHost;
                PanelSettings = panelSettings;
                Document = document;
                Panel = panel;
                Scroll = scroll;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(obj: Go);
                Object.DestroyImmediate(obj: PanelHost);
                Object.DestroyImmediate(obj: PanelSettings);
            }
        }

        /// <summary>
        /// A real UI Toolkit panel is required: bubble rendering schedules a scroll-to-bottom job and the
        /// typing indicator is skipped entirely while its element is unattached.
        /// </summary>
        private static PanelCtx NewPanelWithAttachedScroll()
        {
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject panelHost = new(name: "CoreAiChatPanel_RenderPaths_PanelHost_Test");
            panelHost.SetActive(value: false);
            UIDocument document = panelHost.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            panelHost.SetActive(value: true);

            ScrollView scroll = new();
            document.rootVisualElement.Add(child: scroll);

            GameObject go = new(name: "CoreAiChatPanel_RenderPaths_Test");
            CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
            panel.SetRuntimeOptions(options: new CoreAiChatOptions { RoleId = "SmartChat" });
            SetPrivateField(panel: panel, fieldName: "MessageScroll", value: scroll);
            SetPrivateField(panel: panel, fieldName: "ChatContainer", value: scroll);

            return new PanelCtx(go: go, panelHost: panelHost, panelSettings: panelSettings, document: document,
                panel: panel, scroll: scroll);
        }

        private static void SetPrivateField(CoreAiChatPanel panel, string fieldName, object value)
        {
            FieldInfo field = typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field '{fieldName}' not found on CoreAiChatPanel.");
            field.SetValue(obj: panel, value: value);
        }

        private static T GetPrivateField<T>(CoreAiChatPanel panel, string fieldName)
        {
            FieldInfo field = typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field '{fieldName}' not found on CoreAiChatPanel.");
            return (T)field.GetValue(obj: panel);
        }

        private static object InvokePrivate(CoreAiChatPanel panel, string methodName, params object[] args)
        {
            MethodInfo method = typeof(CoreAiChatPanel)
                .GetMethod(name: methodName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method, message: $"Method '{methodName}' not found on CoreAiChatPanel.");
            return method.Invoke(obj: panel, parameters: args);
        }
    }
}
