using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

namespace CoreAI.Presentation.PlayerChat
{
    /// <summary>
    /// Unity UI panel for in-game player chat.
    /// </summary>
    public sealed class InGameChatPanel : MonoBehaviour
    {
        [Tooltip(tooltip: "Player message input field (TextMeshPro).")]
        [SerializeField]
        private TMP_InputField inputField;

        [Tooltip(tooltip: "Conversation output text area (TextMeshPro).")]
        [SerializeField]
        private TMP_Text outputText;

        [Tooltip(tooltip: "Sends the current text to the LLM.")]
        [SerializeField]
        private Button sendButton;

        [Tooltip(tooltip: "Clears chat history on the chat service side.")]
        [SerializeField]
        private Button clearHistoryButton;

        private IInGameLlmChatService _chat;
        private ActorContext _chatActor;
        private IInGameLlmChatServiceFactory _chatFactory;
        private bool _hasChatActor;
        private CoreAILifetimeScope _scope;

        private void Awake()
        {
            _scope = FindAnyObjectByType<CoreAILifetimeScope>();
        }

        private void OnEnable()
        {
            if (sendButton != null) sendButton.onClick.AddListener(call: OnSendClicked);

            if (clearHistoryButton != null) clearHistoryButton.onClick.AddListener(call: OnClearClicked);
        }

        private void OnDisable()
        {
            if (sendButton != null) sendButton.onClick.RemoveListener(call: OnSendClicked);

            if (clearHistoryButton != null) clearHistoryButton.onClick.RemoveListener(call: OnClearClicked);
        }

        private void Start()
        {
            if (_scope != null) ResolveCurrentActorChat(resolver: _scope.Container);
        }

        private void OnDestroy()
        {
            ReleaseCurrentActorChat();
        }

        /// <summary>Releases this panel's actor session from the retained chat factory.</summary>
        internal void ReleaseCurrentActorChat()
        {
            if (!_hasChatActor || _chatFactory == null) return;

            try
            {
                _chatFactory.ReleaseActor(actorContext: _chatActor);
            }
            catch (System.ObjectDisposedException)
            {
            }

            _chat = null;
            _chatFactory = null;
            _hasChatActor = false;
        }

        /// <summary>Resolves the chat service for the actor currently admitted by the host.</summary>
        internal void ResolveCurrentActorChat(IObjectResolver resolver)
        {
            ReleaseCurrentActorChat();
            _chat = ResolveCurrentActorChatService(resolver: resolver, actor: out _chatActor,
                factory: out _chatFactory);
            _hasChatActor = true;
        }

        /// <summary>Resolves the actor-owned service through the same boundary used by a live panel.</summary>
        internal static IInGameLlmChatService ResolveCurrentActorChatService(
            IObjectResolver resolver,
            out ActorContext actor,
            out IInGameLlmChatServiceFactory factory)
        {
            IActorIdentityProvider identityProvider = resolver.Resolve<IActorIdentityProvider>();
            actor = identityProvider.GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
            factory = resolver.Resolve<IInGameLlmChatServiceFactory>();
            return factory.Resolve(actorContext: actor);
        }

        /// <summary>Currently bound actor-owned service.</summary>
        internal IInGameLlmChatService BoundChatService => _chat;

        private async void OnSendClicked()
        {
            try
            {
                if (_chat == null)
                {
                    AppendLine(line: "[CoreAI] Chat service is not ready (missing CoreAILifetimeScope?).");
                    return;
                }

                string msg = inputField != null ? inputField.text.Trim() : string.Empty;
                if (string.IsNullOrEmpty(value: msg)) return;

                AppendLine(line: "You: " + msg);
                if (inputField != null) inputField.text = string.Empty;

                LlmCompletionResult result = await _chat.SendPlayerMessageAsync(message: msg);
                if (result.Ok)
                    AppendLine(line: "Assistant: " + result.Content);
                else
                    AppendLine(line: "[error] " + result.Error);
            }
            catch (System.Exception ex)
            {
                AppendLine(line: "[error] " + ex.Message);
                GameLoggerUnscopedFallback.Instance.LogError(feature: GameLogFeature.Core,
                    message: $"[InGameChatPanel] Exception in OnSendClicked: {ex}");
            }
        }

        private void OnClearClicked()
        {
            _chat?.ClearHistory();
            if (outputText != null) outputText.text = string.Empty;
        }

        private void AppendLine(string line)
        {
            if (outputText == null) return;

            outputText.text += line + "\n";
        }
    }
}
