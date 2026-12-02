using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubWorldStatePageEditModeTests
    {
        [Test]
        public void WorldStatePage_WithoutManager_StillRendersItsContent()
        {
            WorldStateHubPage page = new(manager: null);

            VisualElement content = page.CreatePageContent() as VisualElement;

            Assert.IsNotNull(anObject: content, message: "A null world-state manager must not break the World tab.");
            Label status = content.Q<Label>(name: "coreai-hub-worldstate-status");
            Assert.IsNotNull(anObject: status);
            StringAssert.Contains(expected: "AI object storage is unavailable", actual: status.text);
        }

        [Test]
        public void WorldStatePage_WithoutManager_ActionButtonsAreNoOps()
        {
            WorldStateHubPage page = new(manager: null);
            VisualElement content = (VisualElement)page.CreatePageContent();

            Assert.IsNotNull(anObject: content.Q<Button>(name: "coreai-hub-worldstate-reset"));
            Assert.IsNotNull(anObject: content.Q<Button>(name: "coreai-hub-worldstate-save"));
            Assert.DoesNotThrow(() =>
            {
                Invoke(target: page, method: "OnResetClicked");
                Invoke(target: page, method: "OnSaveClicked");
                page.OnDestroyed();
            });
        }

        private static void Invoke(object target, string method)
        {
            target.GetType()
                .GetMethod(name: method,
                    bindingAttr: System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(obj: target, parameters: null);
        }
    }
}
