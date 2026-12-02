using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the <see cref="CoreAiChatConfig"/> ScriptableObject
    /// used by the reusable CoreAI chat panel.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatConfigEditModeTests
    {
        [Test]
        public void CreateInstance_Defaults_AreSensible()
        {
            CoreAiChatConfig config = ScriptableObject.CreateInstance<CoreAiChatConfig>();

            Assert.AreEqual(expected: "SmartChat", actual: config.RoleId);
            Assert.AreEqual(expected: "AI Chat", actual: config.HeaderTitle);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: config.WelcomeMessage));
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultSendButtonText, actual: config.SendButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultStopButtonText, actual: config.StopButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultSendButtonTooltip, actual: config.SendButtonTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultStopButtonTooltip, actual: config.StopButtonTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultClearButtonText, actual: config.ClearButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultClearButtonTooltip, actual: config.ClearButtonTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultCollapseButtonText, actual: config.CollapseButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultCollapseButtonTooltip,
                actual: config.CollapseButtonTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultCollapseButtonWithEscTooltip,
                actual: config.CollapseButtonWithEscTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultOpenChatTooltip, actual: config.OpenChatTooltip);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultOpenChatWithHotkeyTooltipFormat,
                actual: config.OpenChatWithHotkeyTooltipFormat);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultFabFallbackText, actual: config.FabFallbackText);
            Assert.IsTrue(condition: config.EnableStreaming, message: "streaming is on by default");
            Assert.AreEqual(expected: string.Empty, actual: config.TypingIndicatorText,
                message: "an empty prefix means the indicator animation shows nothing but the dots \"...\"");
            Assert.AreEqual(expected: 650, actual: config.ChatWidth);
            Assert.AreEqual(expected: 910, actual: config.ChatHeight);
            Assert.IsFalse(condition: config.UseFullscreenChat, message: "not fullscreen by default");
            Assert.IsFalse(condition: config.SendOnShiftEnter,
                message: "by default Enter sends and Shift+Enter inserts a line break");
            Assert.AreEqual(expected: 2000, actual: config.MaxMessageLength);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: config.ErrorMessagePrefix));
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: config.TimeoutMessage));
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: config.NoResponseMessage));
            Assert.IsTrue(condition: config.LoadPersistedChatOnStartup,
                message: "by default the saved history is loaded into the UI");
            Assert.IsTrue(condition: config.LongRequestHintFormat.Contains(value: "{elapsed}"),
                message: "the hint template must contain {elapsed} so the seconds can be substituted");
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: config.StreamingToolProgressHint),
                message: "the short hint for a tool call / buffering must not be empty by default");
            Assert.IsFalse(condition: config.ShowToolCallsInChat,
                message: "by default tool-call lines are not shown in the chat");
            Assert.IsTrue(condition: config.EnableStopGeneration,
                message: "by default the user can stop the generation");
            Assert.IsTrue(condition: config.ShowClearButton, message: "the clear button is available by default");
            Assert.IsTrue(condition: config.ChatRequiresVisibleCursor,
                message: "by default the chat reacts to hotkeys only while the cursor is visible");
            Assert.IsTrue(condition: config.EnableCameraTool,
                message: "by default chat agents are given the camera tool");

            Object.DestroyImmediate(obj: config);
        }

        [Test]
        public void ApplyOptions_TextOverrides_RoundTripThroughToOptions()
        {
            CoreAiChatConfig config = ScriptableObject.CreateInstance<CoreAiChatConfig>();

            config.ApplyOptions(options: new CoreAiChatOptions
            {
                HeaderTitle = "Teacher",
                WelcomeMessage = "Привет",
                SendButtonText = "Отправить",
                StopButtonText = "Стоп",
                SendButtonTooltip = "Отправить в чат",
                StopButtonTooltip = "Остановить ответ",
                ClearButtonText = "Очистить",
                ClearButtonTooltip = "Очистить чат",
                CollapseButtonText = "Свернуть",
                CollapseButtonTooltip = "Свернуть чат",
                CollapseButtonWithEscTooltip = "Свернуть чат (Esc)",
                OpenChatTooltip = "Открыть чат",
                OpenChatWithHotkeyTooltipFormat = "Открыть чат ({hotkey})",
                FabFallbackText = "Чат"
            });

            CoreAiChatOptions options = config.ToOptions();

            Assert.AreEqual(expected: "Teacher", actual: options.HeaderTitle);
            Assert.AreEqual(expected: "Привет", actual: options.WelcomeMessage);
            Assert.AreEqual(expected: "Отправить", actual: options.SendButtonText);
            Assert.AreEqual(expected: "Стоп", actual: options.StopButtonText);
            Assert.AreEqual(expected: "Отправить в чат", actual: options.SendButtonTooltip);
            Assert.AreEqual(expected: "Остановить ответ", actual: options.StopButtonTooltip);
            Assert.AreEqual(expected: "Очистить", actual: options.ClearButtonText);
            Assert.AreEqual(expected: "Очистить чат", actual: options.ClearButtonTooltip);
            Assert.AreEqual(expected: "Свернуть", actual: options.CollapseButtonText);
            Assert.AreEqual(expected: "Свернуть чат", actual: options.CollapseButtonTooltip);
            Assert.AreEqual(expected: "Свернуть чат (Esc)", actual: options.CollapseButtonWithEscTooltip);
            Assert.AreEqual(expected: "Открыть чат", actual: options.OpenChatTooltip);
            Assert.AreEqual(expected: "Открыть чат ({hotkey})", actual: options.OpenChatWithHotkeyTooltipFormat);
            Assert.AreEqual(expected: "Чат", actual: options.FabFallbackText);

            Object.DestroyImmediate(obj: config);
        }

        [Test]
        public void From_LegacyOptionsWithoutTextOverrides_UsesDefaultText()
        {
            CoreAiChatOptions options = CoreAiChatOptions.From(source: new LegacyChatOptions());

            Assert.AreEqual(expected: CoreAiChatOptions.DefaultSendButtonText, actual: options.SendButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultStopButtonText, actual: options.StopButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultClearButtonText, actual: options.ClearButtonText);
            Assert.AreEqual(expected: CoreAiChatOptions.DefaultOpenChatTooltip, actual: options.OpenChatTooltip);
        }

        private sealed class LegacyChatOptions : ICoreAiChatOptions
        {
            public string RoleId => CoreAiChatOptions.DefaultRoleId;
            public bool AllowAgentSwitching => false;
            public string HeaderTitle => CoreAiChatOptions.DefaultHeaderTitle;
            public string WelcomeMessage => CoreAiChatOptions.DefaultWelcomeMessage;
            public bool LoadPersistedChatOnStartup => true;
            public int MaxPersistedMessagesForUi => 0;
            public bool EnableStreaming => true;
            public bool EnableStopGeneration => true;
            public bool ShowToolCallsInChat => false;
            public bool ShowClearButton => true;
            public string TypingIndicatorText => string.Empty;
            public string StreamingToolProgressHint => CoreAiChatOptions.DefaultStreamingToolProgressHint;
            public string LongRequestHintFormat => CoreAiChatOptions.DefaultLongRequestHintFormat;
            public bool UseFullscreenChat => false;
            public int ChatWidth => 650;
            public int ChatHeight => 910;
            public bool SendOnShiftEnter => false;
            public int MaxMessageLength => 2000;
            public bool EnableOpenChatKeyboardShortcut => true;
            public bool EnableEscapeChatShortcuts => true;
            public bool ChatRequiresVisibleCursor => true;
            public bool EnableCameraTool => true;
            public string ErrorMessagePrefix => CoreAiChatOptions.DefaultErrorMessagePrefix;
            public string TimeoutMessage => CoreAiChatOptions.DefaultTimeoutMessage;
            public string NoResponseMessage => CoreAiChatOptions.DefaultNoResponseMessage;
        }
    }
}
