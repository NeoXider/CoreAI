using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The built-in commands /help, /agent, /model and /stop, run through the chat as the player types them,
    /// and the rule that a game's own command keeps its name.
    /// </summary>
    [TestFixture]
    public sealed class ChatOverlayBuiltInCommandsEditModeTests
    {
        [Test]
        public void Help_ListsEveryRegisteredCommand()
        {
            using ChatOverlayHarness harness = new();
            harness.Registry.Register(command: new ChatCommand(name: "fly", description: "Toggle flight.",
                _ => ChatCommandResult.Handled()));

            harness.Controller.Submit(text: "/help");

            ChatFeedLine reply = harness.LastLine;
            Assert.AreEqual(expected: ChatFeedLineKind.Command, actual: reply.Kind);
            StringAssert.Contains(expected: "/agent [role]", actual: reply.Text);
            StringAssert.Contains(expected: "/model", actual: reply.Text);
            StringAssert.Contains(expected: "/stop", actual: reply.Text);
            StringAssert.Contains(expected: "/fly - Toggle flight.", actual: reply.Text);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
        }

        [Test]
        public void Help_ForOneCommand_DescribesItWithAliases()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/? /help");

            StringAssert.Contains(expected: "/help [command]", actual: harness.LastLine.Text);
            StringAssert.Contains(expected: "Aliases: /?", actual: harness.LastLine.Text);
        }

        [Test]
        public void Help_ForUnknownCommand_Fails()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/help nope");

            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
        }

        [Test]
        public void Agent_SwitchesTheRoleOfTheNextMessage()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/agent agent");
            harness.Controller.Submit(text: "put a red block in front of me");

            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: harness.Agents.ActiveRoleId);
            Assert.AreEqual(expected: "Agent: Agent.", actual: harness.Controller.Feed.Lines[index: 0].Text);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the command itself sends nothing");
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: harness.Sender.Requests[index: 0].RoleId);
        }

        [Test]
        public void Agent_UnknownRole_FailsAndKeepsTheRole()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/agent Wizard");

            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: harness.Agents.ActiveRoleId);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            StringAssert.Contains(expected: "Agent", actual: harness.LastLine.Text,
                message: "the reply lists what is available");
        }

        [Test]
        public void Agent_WithoutArgument_ShowsTheCurrentRole()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/agent");

            StringAssert.StartsWith(expected: "Agent: SmartChat.", actual: harness.LastLine.Text);
        }

        [Test]
        public void Model_AssignsAProfileByIdOrName_ToTheActiveRole()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/model fast");
            Assert.AreEqual(expected: "fast", actual: harness.Models.Assigned[key: BuiltInAgentRoleIds.SmartChat]);

            harness.Controller.Submit(text: "/agent Agent");
            harness.Controller.Submit(text: "/model Cloud smart");
            Assert.AreEqual(expected: "smart", actual: harness.Models.Assigned[key: BuiltInAgentRoleIds.Agent]);
            Assert.AreEqual(expected: "Model for Agent: Cloud smart.", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
        }

        [Test]
        public void Model_Auto_ClearsTheAssignment()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "/model fast");

            harness.Controller.Submit(text: "/model auto");

            Assert.AreEqual(expected: "", actual: harness.Models.Assigned[key: BuiltInAgentRoleIds.SmartChat]);
            Assert.AreEqual(expected: "Model for SmartChat: automatic.", actual: harness.LastLine.Text);
        }

        [Test]
        public void Model_UnknownProfile_FailsAndAssignsNothing()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/model gpt-9");

            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            CollectionAssert.IsEmpty(collection: harness.Models.Assigned);
        }

        [Test]
        public void Model_WithoutRouting_SaysItIsUnavailable()
        {
            using ChatOverlayHarness harness = new();
            harness.Models.IsAvailable = false;

            harness.Controller.Submit(text: "/model fast");

            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            StringAssert.Contains(expected: "not available", actual: harness.LastLine.Text);
        }

        [Test]
        public void Model_WithoutArgument_ShowsTheCurrentProfileAndTheChoices()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/model");

            StringAssert.StartsWith(expected: "Model for SmartChat: automatic.", actual: harness.LastLine.Text);
            StringAssert.Contains(expected: "fast (Fast local, Ready)", actual: harness.LastLine.Text);
        }

        [Test]
        public void Stop_WhileAnswering_StopsTheTurn()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a castle");

            harness.Controller.Submit(text: "/stop");

            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls);
            Assert.AreEqual(expected: harness.Options.StoppedText, actual: harness.LastLine.Text);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
        }

        [Test]
        public void Stop_WhenIdle_SaysNothingToStop()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/stop");

            Assert.AreEqual(expected: "Nothing to stop.", actual: harness.LastLine.Text);
            CollectionAssert.IsEmpty(collection: harness.Sender.StoppedRoles);
        }

        [Test]
        public void Stop_CancelsThePendingCompactionCommand()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "/compact");

            harness.Controller.Submit(text: "/stop");

            Assert.IsTrue(condition: harness.Compactor.LastToken.IsCancellationRequested);
            harness.Compactor.Pending.TrySetCanceled();
            harness.Controller.Tick();
            StringAssert.StartsWith(expected: "Nothing was compacted:", actual: harness.LastLine.Text);
        }

        [Test]
        public void Compact_WithAnInstruction_CompactsTheActiveAgentAndPostsTheOutcome()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "/agent Agent");

            harness.Controller.Submit(text: "/compact keep the build plan");

            Assert.AreEqual(expected: 1, actual: harness.Compactor.Calls.Count);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: harness.Compactor.Calls[index: 0].RoleId);
            Assert.AreEqual(expected: "keep the build plan", actual: harness.Compactor.Calls[index: 0].Instruction);
            StringAssert.StartsWith(expected: "Compacting the conversation", actual: harness.LastLine.Text);
            CollectionAssert.IsEmpty(collection: harness.Sender.Requests, message: "/compact never reaches the model");

            harness.Compactor.Pending.SetResult(result: new CoreAI.Ai.ConversationCompactionResult
            {
                Outcome = CoreAI.Ai.ConversationCompactionOutcome.Compacted,
                CompactedMessages = 12,
                TokensBefore = 9000,
                TokensAfter = 700
            });
            harness.Controller.Tick();

            StringAssert.StartsWith(expected: "Compacted 12 messages", actual: harness.LastLine.Text);
        }

        [Test]
        public void Compact_WithoutAnInstruction_SendsAnEmptyOne()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/compact");

            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: harness.Compactor.Calls[index: 0].RoleId);
            Assert.AreEqual(expected: "", actual: harness.Compactor.Calls[index: 0].Instruction);
        }

        [Test]
        public void Compact_WhileAnswering_IsRefused()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a castle");

            harness.Controller.Submit(text: "/compact");

            CollectionAssert.IsEmpty(collection: harness.Compactor.Calls);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            Assert.IsTrue(condition: harness.Controller.IsTurnActive, message: "the answer keeps running");
        }

        [Test]
        public void Compact_AFailedCompaction_IsShownNotThrown()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/compact");
            harness.Compactor.Pending.SetException(exception: new System.InvalidOperationException(message: "boom"));
            harness.Controller.Tick();

            Assert.AreEqual(expected: "Nothing was compacted: boom", actual: harness.LastLine.Text);
        }

        [Test]
        public void RegisterAll_WithoutACompactor_LeavesCompactOut()
        {
            ChatCommandRegistry registry = new();
            ChatAgentSelector agents = new(initialRoleId: BuiltInAgentRoleIds.SmartChat);

            using (ChatOverlayBuiltInCommands.RegisterAll(registry: registry, agents: agents, models: null,
                       turns: null))
            {
                Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "compact", command: out _));
            }
        }

        [Test]
        public void RegisterAll_KeepsACommandTheGameRegisteredFirst()
        {
            ChatCommandRegistry registry = new();
            ChatCommand gameHelp = new(name: "help", description: "The game's help.",
                _ => ChatCommandResult.Handled(reply: "game help"));
            registry.Register(command: gameHelp);
            ChatAgentSelector agents = new(initialRoleId: BuiltInAgentRoleIds.SmartChat);

            using (ChatOverlayBuiltInCommands.RegisterAll(registry: registry, agents: agents, models: null,
                       turns: null))
            {
                Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "help", command: out IChatCommand help));
                Assert.AreSame(expected: gameHelp, actual: help);
                Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "agent", command: out _));
                Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "model", command: out _),
                    message: "no routing seam, no /model");
                Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "stop", command: out _),
                    message: "no turn control, no /stop");
            }

            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "agent", command: out _),
                message: "disposing removes the built-ins");
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "help", command: out _),
                message: "and leaves the game's command");
        }

        [Test]
        public void Game_CanRemoveABuiltIn_WhichThenAnswersAsUnknown()
        {
            using ChatOverlayHarness harness = new();

            harness.Registry.Unregister(nameOrAlias: "model");
            harness.Controller.Submit(text: "/model fast");

            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            StringAssert.StartsWith(expected: "Unknown command /model", actual: harness.LastLine.Text);
            CollectionAssert.IsEmpty(collection: harness.Models.Assigned);
        }

        [Test]
        public void LaterPackage_RegistersAndRemovesItsOwnCommand()
        {
            using ChatOverlayHarness harness = new();
            bool flying = false;
            System.IDisposable fly = harness.Registry.Register(command: new ChatCommand(name: "fly",
                description: "Toggle flight.", _ =>
                {
                    flying = !flying;
                    return ChatCommandResult.Handled(reply: flying ? "Flying." : "Walking.");
                }));

            harness.Controller.Submit(text: "/fly");
            Assert.IsTrue(condition: flying);
            Assert.AreEqual(expected: "Flying.", actual: harness.LastLine.Text);

            fly.Dispose();
            harness.Controller.Submit(text: "/fly");
            Assert.IsTrue(condition: flying, message: "a removed command no longer runs");
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
        }

        [Test]
        public void AsyncCommand_PostsItsLateReplyThroughTheContext()
        {
            using ChatOverlayHarness harness = new();
            IChatOverlayMessages captured = null;
            harness.Registry.Register(command: new ChatCommand(name: "undo", description: "Undo the last change.",
                ctx =>
                {
                    captured = ctx.Messages;
                    return ChatCommandResult.Handled(reply: "Undoing...");
                }));

            harness.Controller.Submit(text: "/undo");
            captured.PostSystemMessage(text: "Restored the world from before the last AI change.");

            Assert.AreEqual(expected: "Restored the world from before the last AI change.",
                actual: harness.LastLine.Text);
        }
    }
}
