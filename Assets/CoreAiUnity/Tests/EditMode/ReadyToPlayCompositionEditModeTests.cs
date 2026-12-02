using System.Collections.Generic;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.ChatOverlay;
using CoreAI.Composition;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Logging;
using CoreAI.RuntimeUi;
using CoreAI.Tests.EditMode.ChatOverlay;
using CoreAI.UiFocus;
using CoreAI.Unity;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// M0 "ready to play", the CoreAI scope side: the UI focus gate in front of the chat overlay's open keys, the
    /// overlay reporting its typing into the focus, the scope registering runtime UI, the overlay and role
    /// definitions, the prompts manifest's roles becoming known roles, and the agent-vision blocks.
    /// </summary>
    [TestFixture]
    public sealed class ReadyToPlayCompositionEditModeTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void DestroyCreated()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        // ==================== Focus gate and overlay reporter ====================

        [Test]
        public void Gate_AllowsTheOverlayKeys_OnlyWhileNoCoreAiTextFieldHasFocus()
        {
            CoreAiUiFocus focus = new();
            UiFocusChatOverlayOpenGate gate = new(focus: focus);

            Assert.IsTrue(condition: gate.IsOpenAllowed(), message: "nothing types: T opens the chat");
            focus.Report(surfaceId: "coreai.hub.page", textFocused: true, pointerOver: false);
            Assert.IsFalse(condition: gate.IsOpenAllowed(), message: "a Hub text field has the keyboard");
            focus.Report(surfaceId: "coreai.hub.page", textFocused: false, pointerOver: true);
            Assert.IsTrue(condition: gate.IsOpenAllowed(), message: "hovering a panel is not typing");
        }

        [Test]
        public void Reporter_OverlayOpen_HoldsTheTextFocus_AndClosingOrDisposingReleasesIt()
        {
            CoreAiUiFocus focus = new();
            FakeOverlayInput input = new();
            ChatOverlayUiFocusReporter reporter = new(input: input, focus: focus,
                surfaceId: CoreAiUiFocusInstaller.ChatOverlaySurfaceId);

            Assert.IsTrue(condition: reporter.IsActive);
            Assert.IsFalse(condition: focus.HasTextFocus);
            input.Set(open: true);
            Assert.IsTrue(condition: focus.HasTextFocus, message: "typing in the overlay is a CoreAI text focus");
            Assert.IsFalse(condition: focus.IsPointerOverUi);
            input.Set(open: false);
            Assert.IsFalse(condition: focus.HasTextFocus);

            input.Set(open: true);
            reporter.Dispose();
            Assert.IsFalse(condition: focus.HasTextFocus, message: "a disposed scope releases the overlay's claim");
            input.Set(open: true);
            Assert.IsFalse(condition: focus.HasTextFocus, message: "and stops listening");
            Assert.AreEqual(expected: 0, actual: input.Subscribers);
        }

        [Test]
        public void Reporter_WithoutAnOverlay_IsInert()
        {
            CoreAiUiFocus focus = new();
            ChatOverlayUiFocusReporter reporter = new(input: null, focus: focus,
                surfaceId: CoreAiUiFocusInstaller.ChatOverlaySurfaceId);

            Assert.IsFalse(condition: reporter.IsActive);
            Assert.DoesNotThrow(code: reporter.Dispose);
        }

        [Test]
        public void Composed_WhileTheChatPanelTypes_TheOverlayKeyDoesNothing_AndOpensOnceItStops()
        {
            using IObjectResolver container = BuildOverlayContainer(keyboard: out FakeKeyboard keyboard);
            ChatOverlayController controller = container.Resolve<ChatOverlayController>();
            ICoreAiUiFocus focus = container.Resolve<ICoreAiUiFocus>();
            CoreAiChatOverlayEntryPoint entryPoint = CreateEntryPoint(container: container, keyboard: keyboard);
            Assert.IsInstanceOf<UiFocusChatOverlayOpenGate>(actual: container.Resolve<IChatOverlayOpenGate>());

            focus.Report(surfaceId: "coreai.chat.panel", textFocused: true, pointerOver: false);
            keyboard.Pressed.Add(item: KeyCode.T);
            entryPoint.PollKeys(frame: 1);
            Assert.IsFalse(condition: controller.IsInputOpen,
                message: "the gate is closed: the T typed into the panel stays there");

            focus.Report(surfaceId: "coreai.chat.panel", textFocused: false, pointerOver: false);
            entryPoint.PollKeys(frame: 2);
            Assert.IsTrue(condition: controller.IsInputOpen,
                message: "with the panel idle the same key opens the overlay");

            entryPoint.Dispose();
        }

        [Test]
        public void Composed_TypingInTheOverlay_HoldsTheUiFocus_UntilTheFrameAfterItCloses()
        {
            using IObjectResolver container = BuildOverlayContainer(keyboard: out FakeKeyboard keyboard);
            ChatOverlayController controller = container.Resolve<ChatOverlayController>();
            ICoreAiUiFocus focus = container.Resolve<ICoreAiUiFocus>();
            CoreAiChatOverlayEntryPoint entryPoint = CreateEntryPoint(container: container, keyboard: keyboard);

            keyboard.Pressed.Add(item: KeyCode.Return);
            entryPoint.PollKeys(frame: 1);
            Assert.IsTrue(condition: focus.HasTextFocus,
                message: "the world sees the keyboard as taken while the player types");

            keyboard.Pressed.Clear();
            keyboard.Pressed.Add(item: KeyCode.Escape);
            entryPoint.PollKeys(frame: 2);
            Assert.IsTrue(condition: focus.HasTextFocus,
                message: "the Escape that closed the input does not reach the game this frame");
            controller.Tick();
            Assert.IsFalse(condition: focus.HasTextFocus, message: "released on the next chat tick");

            entryPoint.Dispose();
        }

        [Test]
        public void Composed_TheEnterThatClosedTheOverlay_StaysTheChatsThroughTheFramesWorldInputStep()
        {
            using IObjectResolver container = BuildOverlayContainer(keyboard: out FakeKeyboard keyboard);
            ICoreAiUiFocus focus = container.Resolve<ICoreAiUiFocus>();
            FakeChatOverlayView view = (FakeChatOverlayView)container.Resolve<IChatOverlayView>();
            CoreAiChatOverlayEntryPoint entryPoint = CreateEntryPoint(container: container, keyboard: keyboard);
            keyboard.Pressed.Add(item: KeyCode.Return);
            entryPoint.Tick();
            keyboard.Pressed.Clear();
            Assert.IsTrue(condition: focus.HasTextFocus);

            view.RaiseSubmitted(text: "");
            entryPoint.Tick();
            Assert.IsTrue(condition: focus.HasTextFocus,
                message:
                "the overlay ticks ahead of the world's Update: the closing Enter is still the chat's this frame");

            entryPoint.Tick();
            Assert.IsFalse(condition: focus.HasTextFocus, message: "released on the next frame's tick");

            keyboard.Pressed.Add(item: KeyCode.Return);
            entryPoint.Tick();
            keyboard.Pressed.Clear();
            keyboard.Pressed.Add(item: KeyCode.Escape);
            entryPoint.Tick();
            Assert.IsTrue(condition: focus.HasTextFocus,
                message: "twin: an Escape read by the same tick is held the same way");
            keyboard.Pressed.Clear();
            entryPoint.Tick();
            Assert.IsFalse(condition: focus.HasTextFocus);

            entryPoint.Dispose();
        }

        [Test]
        public void Installer_KeepsAFocusServiceAndAGateRegisteredBeforeIt()
        {
            CoreAiUiFocus ownFocus = new();
            OwnGate ownGate = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<ICoreAiUiFocus>(instance: ownFocus);
            builder.RegisterInstance<IChatOverlayOpenGate>(instance: ownGate);

            builder.RegisterCoreAiUiFocus();

            using IObjectResolver container = builder.Build();
            Assert.AreSame(expected: ownFocus, actual: container.Resolve<ICoreAiUiFocus>());
            Assert.AreSame(expected: ownGate, actual: container.Resolve<IChatOverlayOpenGate>());
        }

        [Test]
        public void ChatPanelHotkeys_AreIgnored_WhileAnotherCoreAiSurfaceTypes()
        {
            Assert.IsTrue(
                condition: Chat.CoreAiChatPanel.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: true,
                    ownInputHasFocus: false),
                message: "typing C into the overlay must not open the chat panel");
            Assert.IsFalse(
                condition: Chat.CoreAiChatPanel.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: true,
                    ownInputHasFocus: true),
                message: "the panel's own focused input is handled by its own field");
            Assert.IsFalse(
                condition: Chat.CoreAiChatPanel.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: false,
                    ownInputHasFocus: false), message: "nobody types: keys work");
        }

        [Test]
        public void HubHotkeys_AreIgnored_WhileAnotherCoreAiSurfaceTypes()
        {
            Assert.IsTrue(
                condition: Hub.UI.CoreAiHubWindow.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: true,
                    hubTextFocused: false),
                message: "Escape typed into the overlay must not collapse the Hub");
            Assert.IsFalse(
                condition: Hub.UI.CoreAiHubWindow.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: true,
                    hubTextFocused: true));
            Assert.IsFalse(condition: Hub.UI.CoreAiHubWindow.IsAnotherSurfaceTyping(anySurfaceHasTextFocus: false,
                hubTextFocused: false));
        }

        [Test]
        public void EnableLuaOnWebGl_IsObsoleteEverywhere_AndSaysHowToShipWithoutLua()
        {
            MemberInfo[] members =
            {
                typeof(ICoreAISettings).GetProperty(name: "EnableLuaOnWebGl"),
                typeof(CoreAISettingsOptions).GetProperty(name: "EnableLuaOnWebGl"),
                typeof(CoreAISettings).GetProperty(name: "EnableLuaOnWebGl"),
                typeof(CoreAISettingsAsset).GetProperty(name: "EnableLuaOnWebGl")
            };

            foreach (MemberInfo member in members)
            {
                System.ObsoleteAttribute obsolete = member.GetCustomAttribute<System.ObsoleteAttribute>();
                Assert.IsNotNull(anObject: obsolete,
                    message: member.DeclaringType + "." + member.Name + " reads as a live switch");
                StringAssert.Contains(expected: "CoreAiModsLifetimeScope", actual: obsolete.Message,
                    message: "the reason names the real way off");
                Assert.IsFalse(condition: obsolete.IsError, message: "existing callers keep compiling");
            }

            Assert.IsNotNull(anObject: typeof(CoreAISettingsAsset)
                    .GetField(name: "enableLuaOnWebGl", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetCustomAttribute<HideInInspector>(),
                message: "the inspector no longer shows a switch that does nothing");
        }

        // ==================== Runtime UI focus (core scope) ====================

        [Test]
        public void RuntimeUiFocus_TheCoreScopeReportsAFocusedField_WithoutTheModsPackage()
        {
            using RuntimeUi.RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud",
                uxml: "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:TextField name=\"name\"/>" +
                      "<ui:Button name=\"ok\" text=\"OK\"/></ui:UXML>", uss: "");
            CoreAiUiFocus focus = new();
            using RuntimeUiHostFocusReporter reporter = new(host: panel.Host, focus: focus,
                surfaceId: CoreAiUiFocusInstaller.RuntimeUiSurfaceId);

            Assert.IsTrue(condition: reporter.IsActive);
            screen.GetElement(name: "name").Focus();
            Assert.IsTrue(condition: focus.HasTextFocus,
                message: "typing in a runtime UI field is a CoreAI text focus");
            screen.GetElement(name: "ok").Focus();
            Assert.IsFalse(condition: focus.HasTextFocus, message: "a focused button is not typing");
            screen.GetElement(name: "name").Focus();
            reporter.Dispose();
            Assert.IsFalse(condition: focus.HasTextFocus, message: "a disposed scope releases the surface");
        }

        [Test]
        public void RuntimeUiFocus_TheScopeRegistersTheReporterNextToTheHost()
        {
            ContainerBuilder builder = new();
            builder.RegisterRuntimeUi(options: new RuntimeUiHostOptions { AutoCreateSurface = false });
            builder.RegisterCoreAiUiFocus();

            using IObjectResolver container = builder.Build();
            Assert.IsTrue(condition: container.Resolve<RuntimeUiHostFocusReporter>().IsActive);
        }

        [Test]
        public void RuntimeUiFocus_WithRuntimeUiSwitchedOff_TheReporterIsInert()
        {
            ContainerBuilder builder = new();
            builder.RegisterCoreAiUiFocus();

            using IObjectResolver container = builder.Build();
            Assert.IsFalse(condition: container.Resolve<RuntimeUiHostFocusReporter>().IsActive);
        }

        // ==================== CoreAILifetimeScope ====================

        [Test]
        public void LifetimeScope_RegistersRuntimeUiTheOverlayAndItsGate_ByDefault()
        {
            ContainerBuilder builder = ConfigureScope(scope => { });

            Assert.IsTrue(condition: builder.Exists(type: typeof(IRuntimeUiHost), includeInterfaceTypes: true),
                message: "runtime UI screens work in a fresh scene");
            Assert.IsTrue(condition: builder.Exists(type: typeof(CoreAiChatOverlayEntryPoint)),
                message: "the overlay is on by default");
            Assert.IsTrue(condition: builder.Exists(type: typeof(IChatOverlayOpenGate), includeInterfaceTypes: true),
                message: "behind the UI focus gate");
            Assert.IsTrue(condition: builder.Exists(type: typeof(ICoreAiUiFocus), includeInterfaceTypes: true));
            Assert.IsTrue(
                condition: builder.Exists(type: typeof(Decisions.IDecisionClientProvider), includeInterfaceTypes: true),
                message: "decision models are registered and, with no routes, refuse with no_route");
        }

        [Test]
        public void LifetimeScope_Decisions_DefaultToNoRoutesAndNoLocalServer()
        {
            GameObject root = Track(created: new GameObject(name: "ReadyToPlay scope"));
            root.SetActive(value: false);
            CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();

            Assert.IsEmpty(collection: scope.Decisions.Endpoints,
                message: "a local decision server is a scene's own choice");
            scope.Decisions = Decisions.CoreAiDecisionSettings.LocalLlamaServer();
            Assert.AreEqual(expected: Decisions.CoreAiDecisionSettings.LocalEndpointId,
                actual: scope.Decisions.Endpoints[index: 0].EndpointId);
        }

        [Test]
        public void LifetimeScope_HostGameSwitchesTheOverlayAndRuntimeUiOff()
        {
            ContainerBuilder builder = ConfigureScope(scope =>
            {
                scope.ChatOverlay.Enabled = false;
                scope.RuntimeUiOptions = new RuntimeUiHostOptions { Enabled = false };
            });

            Assert.IsFalse(condition: builder.Exists(type: typeof(CoreAiChatOverlayEntryPoint)));
            Assert.IsFalse(condition: builder.Exists(type: typeof(ChatOverlayController)));
            Assert.IsTrue(condition: builder.Exists(type: typeof(DisabledRuntimeUiHost)),
                message: "every screen call then says UI_DISABLED");
            Assert.IsFalse(condition: builder.Exists(type: typeof(RuntimeUiHost)));
        }

        [Test]
        public void RoleDefinitions_AppliedAfterTheManifest_ClearItsUniversalPrefixOptOut()
        {
            AgentPromptsManifest manifest = Track(created: ScriptableObject.CreateInstance<AgentPromptsManifest>());
            manifest.customAgents.Add(item: new AgentPromptsManifest.Entry
            {
                roleId = "Blacksmith",
                overrideUniversalPrefix = true
            });
            AgentRoleDefinitionAsset
                asset = Track(created: ScriptableObject.CreateInstance<AgentRoleDefinitionAsset>());
            asset.CopyFrom(definition: new RoleDefinition(id: "Blacksmith") { OverrideUniversalPrefix = false });
            AgentMemoryPolicy policy = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance(instance: policy);

            // WHY this order: it is the order CoreAILifetimeScope.Configure uses.
            builder.RegisterAgentPrompts(manifest: manifest);
            builder.RegisterAgentRoleDefinitions(definitions: new[] { asset });
            using IObjectResolver container = builder.Build();

            Assert.IsFalse(condition: policy.IsUniversalPrefixOverridden(roleId: "Blacksmith"),
                message: "the definition, applied second, decides the prefix");
        }

        [Test]
        public void LifetimeScope_RoleDefinitions_CannotBeReplacedAfterTheContainerBuilt_ButCanBefore()
        {
            GameObject root = Track(created: new GameObject(name: "ReadyToPlay scope"));
            root.SetActive(value: false);
            CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
            AgentRoleDefinitionAsset
                asset = Track(created: ScriptableObject.CreateInstance<AgentRoleDefinitionAsset>());

            scope.SetRoleDefinitions(definitions: new[] { asset });

            Assert.AreEqual(expected: 1, actual: scope.RoleDefinitions.Count);
            Assert.AreSame(expected: asset, actual: scope.RoleDefinitions[index: 0]);
        }

        // ==================== NPCs hear the chat first ====================

        [Test]
        public void NpcLine_AddressedToARegisteredVillager_NeverReachesThePlayersAgent_AndOtherLinesDo()
        {
            ScriptedTurnSender sender = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<IChatOverlayView>(instance: new FakeChatOverlayView());
            builder.RegisterInstance<IChatOverlayTurnSender>(instance: sender);
            builder.RegisterCoreAiUiFocus();
            builder.RegisterCoreAiChatOverlayServices(settings: new CoreAiChatOverlaySettings
                { RegisterBuiltInCommands = false });
            Ai.Npc.CoreAiNpcInstaller.RegisterCoreAiNpcs(builder: builder,
                settings: new CoreAI.Ai.Npc.CoreAiNpcSettings());

            using IObjectResolver container = builder.Build();
            foreach (VContainer.Unity.IStartable startable in container
                         .Resolve<IReadOnlyList<VContainer.Unity.IStartable>>())
                if (startable is CoreAI.Ai.Npc.CoreAiNpcEntryPoint npcs)
                    npcs.Start();

            container.Resolve<CoreAI.Ai.Npc.INpcDirector>().Add(definition: new CoreAI.Ai.Npc.NpcAgentDefinition
            {
                Persona = new CoreAI.Ai.Npc.NpcPersona { Id = "bob", DisplayName = "Bob", PromptFragment = "A baker." }
            });
            ChatOverlayController controller = container.Resolve<ChatOverlayController>();
            CoreAI.Ai.Npc.INpcListenerPosition listener = container.Resolve<CoreAI.Ai.Npc.INpcListenerPosition>();
            Assert.IsTrue(condition: listener is Ai.Npc.NpcListenerPositionRelay,
                message: "the scope registers the relay the mods scope attaches the local character to");
            Assert.IsNull(anObject: listener.Current,
                message: "with no world attached the relay knows no position, so no line is near a villager");

            // WHY this order: a villager that answered keeps the player's next lines for its follow-up window
            // (NpcAddressingRules.FollowUpSeconds), so a line for nobody is checked before Bob is addressed.
            controller.Submit(text: "build me a house");
            Assert.AreEqual(expected: 1, actual: sender.Requests.Count,
                message: "a line for nobody in particular still goes to the agent");
            sender.Complete();

            controller.Submit(text: "Bob, any bread?");
            Assert.AreEqual(expected: 1, actual: sender.Requests.Count,
                message: "the villager answers; the building agent never sees the line");

            controller.Submit(text: "@ai build a tower");
            Assert.AreEqual(expected: 2, actual: sender.Requests.Count,
                message: "a line addressed to the AI skips Bob's follow-up window");
            Assert.AreEqual(expected: "AI", actual: Ai.Npc.CoreAiNpcEntryPoint.AssistantName(overlay: controller));
        }

        // ==================== Orchestrator mode ====================

        [Test]
        public void ReadyToPlay_TurnsOrchestratorModeOnByDefault_TheBareCoreKeepsItOff()
        {
            CoreAISettingsAsset fresh = Track(created: ScriptableObject.CreateInstance<CoreAISettingsAsset>());
            Assert.IsTrue(condition: fresh.EnableOrchestratorMode, message: "a ready-to-play scope delegates");
            Assert.IsFalse(condition: new Ai.SubAgents.OrchestratorModeOptions().Enabled,
                message: "the bare core registers no orchestrator mode by itself");

            ContainerBuilder builder = ConfigureScope(_ => { }, enableOrchestratorMode: null);

            Assert.IsTrue(condition: builder.Exists(type: typeof(Ai.SubAgents.OrchestratorChatDriver)));
            Assert.IsTrue(condition: builder.Exists(type: typeof(CoreAiDefaultSubAgents)));
        }

        [Test]
        public void OrchestratorModeOff_CanBeEnabledForTheNextTurnAndDisabledAgain()
        {
            ContainerBuilder builder = NewCoreContainer(settings: out _);
            Ai.SubAgents.OrchestratorModeOptions options = new() { Enabled = false };
            builder.RegisterOrchestratorMode(options: options, definitions: System.Array.Empty<Ai.SubAgents.SubAgentDefinition>());
            using IObjectResolver container = builder.Build();
            Ai.SubAgents.OrchestratorChatDriver driver = container.Resolve<Ai.SubAgents.OrchestratorChatDriver>();
            Ai.AiTaskRequest turn = new() { SourceTag = "Chat", Hint = "build" };

            Assert.IsFalse(condition: driver.Applies(request: turn));
            driver.IsActive = true;
            Assert.IsTrue(condition: driver.Applies(request: turn));
            driver.IsActive = false;
            Assert.IsFalse(condition: driver.Applies(request: turn));
        }

        [Test]
        public void OrchestratorModeOn_TheScopeRegistersTheDriverRegistryAndDefaultSubAgents()
        {
            ContainerBuilder builder = ConfigureScope(_ => { }, enableOrchestratorMode: true);

            Assert.IsTrue(condition: builder.Exists(type: typeof(Ai.SubAgents.OrchestratorChatDriver)));
            Assert.IsTrue(condition: builder.Exists(type: typeof(Ai.SubAgents.ISubAgentRegistry),
                includeInterfaceTypes: true));
            Assert.IsTrue(condition: builder.Exists(type: typeof(CoreAiDefaultSubAgents)));
        }

        [Test]
        public void OrchestratorModeOn_AHostsOwnSubAgents_ReplaceTheDefaults()
        {
            ContainerBuilder builder = ConfigureScope(
                scope => scope.SubAgents = new[]
                {
                    new Ai.SubAgents.SubAgentDefinition(id: "smith", roleId: "Shopkeeper",
                        description: "Sells swords.",
                        allowedToolNames: null)
                },
                enableOrchestratorMode: true);

            Assert.IsTrue(condition: builder.Exists(type: typeof(Ai.SubAgents.ISubAgentRegistry),
                includeInterfaceTypes: true));
            Assert.IsFalse(condition: builder.Exists(type: typeof(CoreAiDefaultSubAgents)));
        }

        [Test]
        public void OrchestratorModeOn_DriverRegistryAndPresenterResolve_AndNoLuaMeansNoDefaultSubAgent()
        {
            ContainerBuilder builder = NewCoreContainer(settings: out CoreAISettingsAsset settings);
            builder.RegisterWorldCommands(worldPrefabRegistry: null);
            builder.RegisterOrchestratorMode(
                options: new Ai.SubAgents.OrchestratorModeOptions { Enabled = true },
                definitions: System.Array.Empty<Ai.SubAgents.SubAgentDefinition>());
            builder.RegisterCoreAiDefaultSubAgents(defaults: null);

            using IObjectResolver container = builder.Build();
            Ai.SubAgents.ISubAgentRegistry registry = container.Resolve<Ai.SubAgents.ISubAgentRegistry>();

            Assert.IsNotNull(anObject: container.Resolve<Ai.SubAgents.OrchestratorChatDriver>());
            Assert.IsEmpty(collection: registry.Definitions,
                message: "the default sub-agent works through the Lua tools; a scope without them registers none");
            bool presenterFound = false;
            foreach (VContainer.Unity.IStartable startable in container
                         .Resolve<IReadOnlyList<VContainer.Unity.IStartable>>())
                presenterFound |= startable is Chat.OrchestratorModeChatPresenter;

            Assert.IsTrue(condition: presenterFound, message: "the chat presenter is an entry point of the scope");
        }

        [Test]
        public void WorldCommands_AScopeDisposedInEditMode_DestroysItsOwnPrefabRegistry_WithoutAnErrorLog()
        {
            ContainerBuilder builder = NewCoreContainer(settings: out CoreAISettingsAsset _);
            builder.RegisterWorldCommands(worldPrefabRegistry: null);
            IObjectResolver container = builder.Build();
            Infrastructure.World.CoreAiPrefabRegistryAsset registry =
                (Infrastructure.World.CoreAiPrefabRegistryAsset)container
                    .Resolve<Infrastructure.World.ICoreAiPrefabRegistry>();
            Assert.IsTrue(condition: registry != null, message: "a scope without an assigned registry creates its own");

            container.Dispose();

            Assert.IsTrue(condition: registry == null, message: "the scope destroys the registry it created");
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void WorldCommands_AnAssignedRegistry_OutlivesTheScope_NegativeTwin()
        {
            Infrastructure.World.CoreAiPrefabRegistryAsset assigned =
                Track(created: ScriptableObject.CreateInstance<Infrastructure.World.CoreAiPrefabRegistryAsset>());
            ContainerBuilder builder = NewCoreContainer(settings: out CoreAISettingsAsset _);
            builder.RegisterWorldCommands(worldPrefabRegistry: assigned);
            IObjectResolver container = builder.Build();
            Assert.AreSame(expected: assigned, actual: container.Resolve<Infrastructure.World.ICoreAiPrefabRegistry>());

            container.Dispose();

            Assert.IsTrue(condition: assigned != null,
                message: "a registry the host assigned is the host's to destroy");
        }

        [Test]
        public void DefaultSubAgents_WaitForTheirProfile_ThenRegisterOnce()
        {
            AgentMemoryPolicy policy = new();
            Ai.SubAgents.SubAgentRegistry registry = new();
            CoreAiDefaultSubAgents defaults = CoreAiDefaultSubAgents.CreateBuiltIn();

            Assert.IsEmpty(collection: defaults.RegisterAvailable(registry: registry, policy: policy),
                message: "empty profiles register nothing");
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                tool: new NamedTool(name: "execute_lua"));
            policy.AddSkillToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                skill: SkillSet.FromTextContent(name: "Rbx API", description: "Roblox API.",
                    instructionsContent: "Use Instance.new."));

            CollectionAssert.AreEqual(expected: new[] { CoreAiDefaultSubAgents.AgentId },
                actual: defaults.RegisterAvailable(registry: registry, policy: policy));
            Assert.IsEmpty(collection: defaults.RegisterAvailable(registry: registry, policy: policy),
                message: "a registered id is never added twice");
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId,
                definition: out Ai.SubAgents.SubAgentDefinition scripter);
            Assert.IsTrue(condition: scripter.AllowsTool(toolName: "execute_lua"));
            Assert.IsTrue(condition: scripter.AllowsTool(toolName: "read_skill"),
                message: "a profile with skills lets the sub-agent open them");
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: scripter.RoleId);
        }

        // ==================== Prompts manifest roles ====================

        [Test]
        public void ManifestOnlyRole_RaisesNoUnconfiguredRoleWarning()
        {
            AgentMemoryPolicy policy = new();
            RecordingLog log = new();
            policy.DiagnosticsLog = log;
            AgentPromptsDefinition definition = new();
            definition.CustomAgents.Add(item: new AgentPromptEntryDefinition
                { RoleId = " Blacksmith ", SystemPrompt = "Forge." });

            AgentPromptsInstaller.ApplyManifestRoles(policy: policy, definition: definition);
            policy.GetToolsForRole(roleId: "Blacksmith");

            Assert.IsTrue(condition: policy.HasRole(roleId: "Blacksmith"),
                message: "the manifest's role is a known role");
            Assert.IsEmpty(collection: log.Warnings, message: string.Join(separator: "\n", values: log.Warnings));
        }

        [Test]
        public void MisspelledRole_StillWarns_WithTheManifestSpellingAsTheSuggestion()
        {
            AgentMemoryPolicy policy = new();
            RecordingLog log = new();
            policy.DiagnosticsLog = log;
            AgentPromptsDefinition definition = new();
            definition.CustomAgents.Add(item: new AgentPromptEntryDefinition
                { RoleId = "Blacksmith", SystemPrompt = "Forge." });
            AgentPromptsInstaller.ApplyManifestRoles(policy: policy, definition: definition);

            policy.GetToolsForRole(roleId: "blacksmith");

            Assert.AreEqual(expected: 1, actual: log.Warnings.Count,
                message: string.Join(separator: "\n", values: log.Warnings));
            StringAssert.Contains(expected: "did you mean 'Blacksmith'", actual: log.Warnings[index: 0]);
        }

        [Test]
        public void ManifestEntryForABuiltInRole_KeepsTheBuiltInConfiguration()
        {
            AgentMemoryPolicy policy = new();
            AgentMemoryPolicy.RoleMemoryConfig before = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent);
            AgentPromptsDefinition definition = new();
            definition.RoleOverrides.Add(item: new AgentPromptEntryDefinition
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                SystemPrompt = "Write Lua.",
                OverrideUniversalPrefix = true
            });

            AgentPromptsInstaller.ApplyManifestRoles(policy: policy, definition: definition);

            AgentMemoryPolicy.RoleMemoryConfig after = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent);
            Assert.AreEqual(expected: before.UseLlmContextCompaction, actual: after.UseLlmContextCompaction);
            Assert.AreEqual(expected: before.MaxChatHistoryMessages, actual: after.MaxChatHistoryMessages);
            Assert.IsTrue(condition: policy.IsUniversalPrefixOverridden(roleId: BuiltInAgentRoleIds.Agent),
                message: "the manifest's prefix opt-out still applies");
        }

        // ==================== Agent vision ====================

        [Test]
        public void Vision_RegistersOptionsReadbackAndRig_AndTheServiceIsBuiltFromThem()
        {
            ContainerBuilder builder = new();
            WorldCommandsInstaller.RegisterAgentVision(builder: builder);

            using IObjectResolver container = builder.Build();
            AgentCameraOptions options = container.Resolve<AgentCameraOptions>();
            IAgentCameraService service = container.Resolve<IAgentCameraService>();

            Assert.IsNotNull(anObject: container.Resolve<ICameraFrameReadback>());
            Assert.IsInstanceOf<AgentCameraRig>(actual: container.Resolve<IAgentCameraRig>());
            Assert.IsInstanceOf<AgentCameraService>(actual: service);
            Assert.AreSame(expected: options, actual: ((AgentCameraService)service).Options,
                message: "one set of rules for the service and the rig");
        }

        [Test]
        public void Vision_KeepsABlockAGameRegisteredFirst()
        {
            AgentCameraOptions own = AgentCameraOptions.CreateDefault();
            own.AllowFreeCamera = false;
            ContainerBuilder builder = new();
            builder.RegisterInstance(instance: own);

            WorldCommandsInstaller.RegisterAgentVision(builder: builder);

            using IObjectResolver container = builder.Build();
            Assert.AreSame(expected: own,
                actual: ((AgentCameraService)container.Resolve<IAgentCameraService>()).Options);
            Assert.IsFalse(condition: ((AgentCameraService)container.Resolve<IAgentCameraService>()).Options
                .AllowFreeCamera);
        }

        // ==================== Helpers ====================

        private T Track<T>(T created) where T : Object
        {
            _created.Add(item: created);
            return created;
        }

        private ContainerBuilder ConfigureScope(System.Action<CoreAILifetimeScope> configure,
            bool? enableOrchestratorMode = false)
        {
            CoreAISettingsAsset settings = Track(created: ScriptableObject.CreateInstance<CoreAISettingsAsset>());
            if (enableOrchestratorMode.HasValue)
                typeof(CoreAISettingsAsset)
                    .GetField(name: "enableOrchestratorMode",
                        bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                    .SetValue(obj: settings, value: enableOrchestratorMode.Value);
            GameObject root = Track(created: new GameObject(name: "ReadyToPlay scope"));
            root.SetActive(value: false);
            CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
            typeof(CoreAILifetimeScope)
                .GetField(name: "coreAiSettings", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(obj: scope, value: settings);
            configure(obj: scope);
            ContainerBuilder builder = new();
            typeof(CoreAILifetimeScope)
                .GetMethod(name: "Configure", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(obj: scope, parameters: new object[] { builder });
            return builder;
        }

        /// <summary>The services a CoreAI scope registers before its optional blocks, offline and in memory.</summary>
        private ContainerBuilder NewCoreContainer(out CoreAISettingsAsset settings)
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            settings = Track(created: ScriptableObject.CreateInstance<CoreAISettingsAsset>());
            settings.ConfigureOffline();
            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.RegisterAgentPrompts(manifest: null);
            builder.RegisterLlmPipeline(settings: settings, routingManifest: null);
            builder.Register<DefaultSoloNetworkPeer>(lifetime: Lifetime.Singleton).As<IAiNetworkPeer>();
            builder.Register<IAuthorityHost>(c =>
                    new NetworkedAuthorityHost(peer: c.Resolve<IAiNetworkPeer>(),
                        policy: AiNetworkExecutionPolicy.AllPeers),
                lifetime: Lifetime.Singleton);
            CoreAILifetimeScope.RegisterConversationSummaryForCoreAiLifetimeScope(builder: builder,
                mode: AgentMemoryPersistenceMode.SessionOnly);
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder,
                mode: AgentMemoryPersistenceMode.SessionOnly);
            return builder;
        }

        private static IObjectResolver BuildOverlayContainer(out FakeKeyboard keyboard)
        {
            keyboard = new FakeKeyboard();
            ContainerBuilder builder = new();
            builder.RegisterInstance<IChatOverlayView>(instance: new FakeChatOverlayView());
            builder.RegisterInstance<IChatOverlayTurnSender>(instance: new ScriptedTurnSender());
            builder.RegisterInstance<IChatOverlayKeyboard>(instance: keyboard);
            builder.RegisterCoreAiUiFocus();
            builder.RegisterCoreAiChatOverlayServices(settings: new CoreAiChatOverlaySettings
                { RegisterBuiltInCommands = false });
            return builder.Build();
        }

        private static CoreAiChatOverlayEntryPoint CreateEntryPoint(IObjectResolver container, FakeKeyboard keyboard)
        {
            CoreAiChatOverlayEntryPoint entryPoint = new(
                controller: container.Resolve<ChatOverlayController>(),
                view: container.Resolve<IChatOverlayView>(),
                keyboard: keyboard,
                settings: container.Resolve<CoreAiChatOverlaySettings>(),
                agents: container.Resolve<IChatAgentSelector>(),
                models: null,
                gate: container.Resolve<IChatOverlayOpenGate>());
            entryPoint.Start();
            return entryPoint;
        }

        private sealed class FakeOverlayInput : IChatOverlayInputState
        {
            private System.Action<bool> _changed;

            public bool IsInputOpen { get; private set; }

            public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

            public event System.Action<bool> InputOpenChanged
            {
                add => _changed += value;
                remove => _changed -= value;
            }

            public void Set(bool open)
            {
                IsInputOpen = open;
                _changed?.Invoke(obj: open);
            }
        }

        private sealed class FakeKeyboard : IChatOverlayKeyboard
        {
            public readonly HashSet<KeyCode> Pressed = new();

            public bool IsModifierHeld => false;

            public bool WasPressedThisFrame(KeyCode key)
            {
                return Pressed.Contains(item: key);
            }
        }

        private sealed class NamedTool : ILlmTool
        {
            public NamedTool(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public string Description => "A test tool.";

            public string ParametersSchema => "{\"type\":\"object\",\"properties\":{}}";

            public bool AllowDuplicates => true;
        }

        private sealed class OwnGate : IChatOverlayOpenGate
        {
            public bool IsOpenAllowed()
            {
                return true;
            }
        }

        private sealed class RecordingLog : ILog
        {
            public readonly List<string> Warnings = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
            }
        }
    }
}
