using System;
using System.IO;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class CoreAiChatMessageBubbleElementEditModeTests
    {
        [Test]
        public void Defaults_RepresentAiBubble_WithAvatarVisible()
        {
            CoreAiChatMessageBubbleElement bubble = new();

            Assert.IsTrue(condition: bubble.ClassListContains(cls: "coreai-message-row"));
            Assert.IsTrue(condition: bubble.ClassListContains(cls: "coreai-ai-row"));
            Assert.IsFalse(condition: bubble.ClassListContains(cls: "coreai-user-row"));
            Assert.AreEqual(expected: "Message text", actual: bubble.MessageText);

            VisualElement avatar = bubble.Q<VisualElement>(name: "coreai-message-avatar");
            Assert.IsNotNull(anObject: avatar);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: avatar.style.display.value);
        }

        [Test]
        public void UserMessage_HidesAvatar_AndChangesMessageStyle()
        {
            CoreAiChatMessageBubbleElement bubble = new();
            bubble.IsUser = true;

            Assert.IsTrue(condition: bubble.ClassListContains(cls: "coreai-user-row"));
            Assert.IsFalse(condition: bubble.ClassListContains(cls: "coreai-ai-row"));

            Label message = bubble.Q<Label>(name: "coreai-message-text");
            Assert.IsNotNull(anObject: message);
            Assert.IsTrue(condition: message.ClassListContains(cls: "coreai-user-message"));
            Assert.IsFalse(condition: message.ClassListContains(cls: "coreai-ai-message"));

            VisualElement avatar = bubble.Q<VisualElement>(name: "coreai-message-avatar");
            Assert.IsNotNull(anObject: avatar);
            Assert.AreEqual(expected: DisplayStyle.None, actual: avatar.style.display.value);
        }

        [Test]
        public void ToggleUserState_ReturnsToAiStyle()
        {
            CoreAiChatMessageBubbleElement bubble = new();
            bubble.IsUser = true;
            bubble.IsUser = false;

            Assert.IsTrue(condition: bubble.ClassListContains(cls: "coreai-ai-row"));
            Assert.IsFalse(condition: bubble.ClassListContains(cls: "coreai-user-row"));

            Label message = bubble.Q<Label>(name: "coreai-message-text");
            Assert.IsNotNull(anObject: message);
            Assert.IsTrue(condition: message.ClassListContains(cls: "coreai-ai-message"));
            Assert.IsFalse(condition: message.ClassListContains(cls: "coreai-user-message"));

            VisualElement avatar = bubble.Q<VisualElement>(name: "coreai-message-avatar");
            Assert.IsNotNull(anObject: avatar);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: avatar.style.display.value);
        }

        [Test]
        public void MessageText_NullValue_NormalizesToEmpty()
        {
            CoreAiChatMessageBubbleElement bubble = new();
            Label label = bubble.Q<Label>(name: "coreai-message-text");
            bubble.MessageText = null;

            Assert.AreEqual(expected: string.Empty, actual: bubble.MessageText);
            Assert.AreEqual(expected: string.Empty, actual: label.text);
        }

        [Test]
        public void UxmlTemplate_UsesStableTypeAndAttributeNames()
        {
            string path = FindShippedBubbleTemplatePath();

            // WHY: the authored values happen to equal the C# defaults, so a cloned tree alone cannot
            // tell "attribute applied" from "attribute silently ignored". Pin the authored NAMES on the
            // raw UXML text; a renamed attribute or type breaks every consumer template.
            // Path.GetFullPath resolves both "Assets/..." and virtual "Packages/..." asset paths.
            string uxml = File.ReadAllText(path: Path.GetFullPath(path: path));
            StringAssert.Contains(expected: "CoreAI.Chat.CoreAiChatMessageBubbleElement", actual: uxml);
            StringAssert.Contains(expected: "is-user=", actual: uxml);
            StringAssert.Contains(expected: "message-text=", actual: uxml);

            VisualTreeAsset asset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: path);
            Assert.IsNotNull(anObject: asset);

            TemplateContainer tree = asset.CloneTree();
            CoreAiChatMessageBubbleElement bubble = tree.Q<CoreAiChatMessageBubbleElement>();

            Assert.IsNotNull(anObject: bubble,
                message: "The custom element type in the shipped UXML no longer resolves.");
            Assert.IsFalse(condition: bubble.IsUser);
            Assert.AreEqual(expected: "Message text", actual: bubble.MessageText);
            Assert.IsNull(anObject: bubble.AvatarSprite);
        }

        /// <summary>The shipped chat-bubble template, wherever the package is mounted (Assets or Packages).</summary>
        private static string FindShippedBubbleTemplatePath()
        {
            string[] guids = AssetDatabase.FindAssets(filter: "CoreAiChatMessageBubble t:VisualTreeAsset");
            Assert.IsNotEmpty(
                collection: guids,
                message: "CoreAiChatMessageBubble.uxml must ship with the package — it is the authored contract " +
                         "for the custom element's UXML type and attribute names.");

            foreach (string guid in guids)
            {
                string candidate = AssetDatabase.GUIDToAssetPath(guid: guid);
                if (candidate.EndsWith(value: "/CoreAiChatMessageBubble.uxml",
                        comparisonType: StringComparison.Ordinal)) return candidate;
            }

            Assert.Fail(message: "CoreAiChatMessageBubble.uxml was not found among the matching VisualTreeAssets.");
            return null;
        }
    }
}
