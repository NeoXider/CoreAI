using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Chat
{
    /// <summary>
    /// Side-aware chat bubble row. Implemented by <see cref="CoreAiChatMessageBubbleElement"/> and by any
    /// host-authored replacement so that <c>CoreAiChatPanel.CreateMessageBubbleRow</c> can hand the row its
    /// user/assistant side without knowing the concrete element type.
    /// </summary>
    public interface ICoreAiChatMessageBubble
    {
        /// <summary>Whether this row renders a user message (true) or an assistant message (false).</summary>
        bool IsUser { get; set; }
    }

    /// <summary>
    /// Authorable UI Toolkit chat bubble used by CoreAiChatPanel and editable in UI Builder.
    /// </summary>
    [UxmlElement]
    public sealed partial class CoreAiChatMessageBubbleElement : VisualElement, ICoreAiChatMessageBubble
    {
        private readonly VisualElement _avatar;
        private readonly VisualElement _contentSlot;
        private readonly Label _messageLabel;

        private bool _isUser;
        private Sprite _avatarSprite;
        private string _messageText = "Message text";

        [UxmlAttribute(name: "is-user")]
        public bool IsUser
        {
            get => _isUser;
            set
            {
                _isUser = value;
                ApplySide();
            }
        }

        [UxmlAttribute(name: "avatar-sprite")]
        public Sprite AvatarSprite
        {
            get => _avatarSprite;
            set
            {
                _avatarSprite = value;
                _avatar.style.backgroundImage = value != null ? Background.FromSprite(s: value) : default;
            }
        }

        [UxmlAttribute(name: "message-text")]
        public string MessageText
        {
            get => _messageText;
            set
            {
                _messageText = value ?? string.Empty;
                _messageLabel.text = _messageText;
            }
        }

        public VisualElement ContentSlot => _contentSlot;

        public CoreAiChatMessageBubbleElement()
        {
            name = "coreai-message-row";
            AddToClassList(className: "coreai-message-row");
            AddToClassList(className: "coreai-ai-row");

            _avatar = new VisualElement { name = "coreai-message-avatar" };
            _avatar.AddToClassList(className: "coreai-avatar");
            _avatar.AddToClassList(className: "coreai-ai-avatar");

            _contentSlot = new VisualElement { name = "coreai-message-content-slot" };
            _contentSlot.AddToClassList(className: "coreai-message-content-slot");

            _messageLabel = new Label(text: _messageText)
            {
                name = "coreai-message-text"
            };
            _messageLabel.AddToClassList(className: "coreai-chat-message");
            _messageLabel.AddToClassList(className: "coreai-ai-message");
            _contentSlot.Add(child: _messageLabel);

            Add(child: _avatar);
            Add(child: _contentSlot);
        }

        private void ApplySide()
        {
            RemoveFromClassList(className: "coreai-user-row");
            RemoveFromClassList(className: "coreai-ai-row");
            AddToClassList(className: _isUser ? "coreai-user-row" : "coreai-ai-row");

            _messageLabel.RemoveFromClassList(className: "coreai-user-message");
            _messageLabel.RemoveFromClassList(className: "coreai-ai-message");
            _messageLabel.AddToClassList(className: _isUser ? "coreai-user-message" : "coreai-ai-message");

            _avatar.style.display = _isUser ? DisplayStyle.None : DisplayStyle.Flex;
        }
    }
}
