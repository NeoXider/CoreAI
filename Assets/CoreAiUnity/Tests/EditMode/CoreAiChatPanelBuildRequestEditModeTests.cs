using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Documents and guards that <see cref="CoreAiChatPanel"/> routing is driven by RoleId /
    /// <see cref="BuildAiTaskRequest"/> — custom roles and tool policy injections are host concerns.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelBuildRequestEditModeTests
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

        [Test]
        public void BuildAiTaskRequest_ZeroConfiguration_UsesCompositionDefaultAndMapsRequest()
        {
            GameObject go = new(name: "ChatPanel_BuildRequest_Default");
            try
            {
                PanelForTesting panel = go.AddComponent<PanelForTesting>();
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
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void BuildAiTaskRequest_SubclassInjected_AllowedToolNames_Preserved()
        {
            GameObject go = new(name: "ChatPanel_BuildRequest_Override");
            try
            {
                PanelWithAllowedTools panel = go.AddComponent<PanelWithAllowedTools>();
                panel.SetActorIdentityProvider(
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "allowed-tools-test"));
                AiTaskRequest req = panel.InvokeBuildAiTaskRequest(userText: "go", roleId: "BlueprintBot");

                Assert.AreEqual(expected: "BlueprintBot", actual: req.RoleId);
                Assert.AreEqual(expected: "go", actual: req.Hint);
                Assert.IsNotNull(anObject: req.AllowedToolNames);
                Assert.AreEqual(expected: 1, actual: req.AllowedToolNames!.Length);
                Assert.AreEqual(expected: "custom_tool_a", actual: req.AllowedToolNames[0]);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }
    }
}
