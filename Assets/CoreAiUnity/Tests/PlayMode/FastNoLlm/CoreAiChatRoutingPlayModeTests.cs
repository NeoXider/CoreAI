using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.PlayMode
{
    public sealed class CoreAiChatRoutingPlayModeTests
    {
        [UnityTest]
        public IEnumerator AdvancedApiSelector_DefaultsCollapsed_AndRoutesNextRequest()
        {
            FakeController controller = new();
            CoreAiRoutingUi.Controller = controller;
            GameObject gameObject = new(name: "CoreAiChatRoutingPlayModeTest");
            gameObject.SetActive(value: false);
            try
            {
                PanelHarness panel = gameObject.AddComponent<PanelHarness>();
                VisualElement header = new();
                Label title = new(text: "Chat");
                header.Add(child: title);
                panel.InitializeRoutingHeader(title: title);

                yield return null;

                Assert.IsNotNull(anObject: header.Q<Button>(className: "coreai-chat-api-toggle"));
                Assert.IsNull(anObject: header.Q(name: "coreai-anchored-menu"));

                AiTaskRequest request = panel.CreateRequest(text: "hello", roleId: "SmartChat");
                Assert.AreEqual(expected: "profile-fast", actual: request.RoutingProfileId);
                Assert.AreEqual(expected: "SmartChat", actual: request.RoleId);
            }
            finally
            {
                CoreAiRoutingUi.Controller = null;
                UnityEngine.Object.Destroy(obj: gameObject);
            }
        }

        private sealed class PanelHarness : CoreAiChatPanel
        {
            public void InitializeRoutingHeader(Label title)
            {
                HeaderTitle = title;
                EnableApiSwitching();
            }

            public AiTaskRequest CreateRequest(string text, string roleId)
            {
                return BuildAiTaskRequest(userText: text, roleId: roleId);
            }
        }

        private sealed class FakeController : ICoreAiRoutingUiController
        {
            public event Action Changed;

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                return Array.Empty<LlmEndpointSnapshot>();
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                return new[]
                {
                    new LlmRuntimeProfile
                    {
                        ProfileId = "profile-fast",
                        DisplayName = "Fast API",
                        EndpointId = "fast"
                    }
                };
            }

            public string GetProfileForRole(string roleId)
            {
                return "profile-fast";
            }

            public CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId)
            {
                Changed?.Invoke();
                return new CoreAiRoutingUiResult(ok: true);
            }

            public Task<CoreAiRoutingUiResult> SaveEndpointAsync(
                LlmEndpointDescriptor endpoint,
                string sessionApiKey,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }

            public Task<CoreAiRoutingUiResult> RemoveEndpointAsync(
                string endpointId,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }
        }
    }
}
