using System.Collections;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// PlayMode companions to <c>CoreAiChatPanelBuildRequestEditModeTests</c> (EditMode assembly) —
    /// verifies <see cref="CoreAiChatPanel.BuildAiTaskRequest"/> under a Unity player tick
    /// (lifecycle differs from EditMode; no LLM required).
    /// </summary>
    public sealed class CoreAiChatPanelBuildRequestPlayModeTests
    {
        private sealed class PanelForTesting : CoreAiChatPanel
        {
            public AiTaskRequest InvokeBuildAiTaskRequest(string userText, string roleId)
            {
                return BuildAiTaskRequest(userText: userText, roleId: roleId);
            }
        }

        private sealed class PanelWithAllowedTools : CoreAiChatPanel
        {
            protected override AiTaskRequest BuildAiTaskRequest(string userText, string roleId)
            {
                AiTaskRequest r = base.BuildAiTaskRequest(userText: userText, roleId: roleId);
                r.AllowedToolNames = new[] { "custom_tool_a" };
                return r;
            }

            public AiTaskRequest InvokeBuildAiTaskRequest(string userText, string roleId)
            {
                return BuildAiTaskRequest(userText: userText, roleId: roleId);
            }
        }

        [UnityTest]
        [Timeout(timeout: 60000)]
        public IEnumerator BuildAiTaskRequest_ZeroConfiguration_InPlayMode_UsesCompositionDefaultAndMapsRequest()
        {
            GameObject go = new(name: "ChatPanel_PlayMode_BuildRequest_Default");
            go.SetActive(value: false);

            PanelForTesting panel = go.AddComponent<PanelForTesting>();
            yield return null;

            // WHY: keeping the object inactive avoids UI bindings; request construction has no UI dependency.

            AiTaskRequest req = panel.InvokeBuildAiTaskRequest(userText: " hello ", roleId: "Merchant");
            AiTaskRequest nextReq = panel.InvokeBuildAiTaskRequest(userText: "again", roleId: "BlueprintBot");

            Assert.AreEqual(expected: "Merchant", actual: req.RoleId);
            Assert.AreEqual(expected: " hello ", actual: req.Hint);
            Assert.AreEqual(expected: "Chat", actual: req.SourceTag);
            Assert.AreEqual(expected: LlmToolChoiceMode.Auto, actual: req.ForcedToolMode);
            Assert.IsNull(anObject: req.AllowedToolNames);
            Assert.IsTrue(condition: req.ActorContext.HasValue);
            Assert.IsTrue(condition: nextReq.ActorContext.HasValue);
            ActorContext actor = req.ActorContext.Value;
            ActorContext nextActor = nextReq.ActorContext.Value;
            Assert.AreEqual(expected: LocalActorIdentityProvider.DefaultActorId, actual: actor.ActorId);
            Assert.IsTrue(condition: actor.Grants.IsUnrestricted);
            Assert.AreEqual(expected: actor.SessionId, actual: req.CancellationScope);
            Assert.AreEqual(expected: actor.SessionId, actual: nextActor.SessionId);

            Object.DestroyImmediate(obj: go);
        }

        [UnityTest]
        [Timeout(timeout: 60000)]
        public IEnumerator BuildAiTaskRequest_SubclassInPlayMode_PreservesAllowedToolNames()
        {
            GameObject go = new(name: "ChatPanel_PlayMode_BuildRequest_Override");
            go.SetActive(value: false);

            PanelWithAllowedTools panel = go.AddComponent<PanelWithAllowedTools>();
            yield return null;

            AiTaskRequest req = panel.InvokeBuildAiTaskRequest(userText: "go", roleId: "BlueprintBot");

            Assert.AreEqual(expected: "BlueprintBot", actual: req.RoleId);
            Assert.AreEqual(expected: "go", actual: req.Hint);
            Assert.IsNotNull(anObject: req.AllowedToolNames);
            Assert.AreEqual(expected: 1, actual: req.AllowedToolNames!.Length);
            Assert.AreEqual(expected: "custom_tool_a", actual: req.AllowedToolNames[0]);

            Object.DestroyImmediate(obj: go);
        }
    }
}
