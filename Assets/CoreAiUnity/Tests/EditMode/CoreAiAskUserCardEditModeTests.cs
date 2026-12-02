using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class CoreAiAskUserCardEditModeTests
    {
        [Test]
        public async Task AskUserCardShowsTheLengthErrorAndHighlightsTheCompletedChoice()
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\",\"description\":\"Play alone\"},{\"label\":\"Co-op\"}]}]}");
            AskUserBatch batch = session.Current;
            CoreAiAskUserCard card = new(session: session, batch: batch);
            List<Button> buttons = card.Query<Button>(className: "coreai-ask-user__option").ToList();
            Label tooltip = card.Q<Label>(className: "coreai-ask-user__tooltip");

            Assert.AreEqual(expected: "Play alone", actual: tooltip.text);
            Assert.IsTrue(condition: buttons[0].enabledSelf);
            Assert.IsFalse(condition: session.TrySubmitText(batch: batch,
                text: new string(c: 'a', count: AskUserSession.MaxTextLength + 1)));
            Label hint = card.Q<Label>(className: "coreai-ask-user__hint");
            StringAssert.Contains(expected: "2000", actual: hint.text);
            Assert.IsTrue(condition: buttons[0].enabledSelf);
            Assert.IsTrue(condition: session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Solo" }));
            await result;

            Assert.IsFalse(condition: buttons[0].enabledSelf);
            Assert.IsFalse(condition: buttons[1].enabledSelf);
            Assert.IsTrue(condition: buttons[0].ClassListContains(cls: "coreai-ask-user__option--selected"));
            Assert.IsFalse(condition: buttons[1].ClassListContains(cls: "coreai-ask-user__option--selected"));
        }
    }
}
