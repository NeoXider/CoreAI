using System;
using System.Collections.Generic;
using CoreAI.RuntimeUi;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using VContainer;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The runtime UI host and its typed C# API: screens from text, live USS and UXML replaces that keep
    /// state, queries, reads and writes, events, ordering and stacking, the theme, the text-focus
    /// signal, teardown without leftovers, the switched-off host and the DI registration.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiHostEditModeTests
    {
        private const string HotbarUxml =
            "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
            "  <ui:VisualElement name=\"hotbar\" class=\"hotbar\">\n" +
            "    <ui:Button name=\"slot0\" class=\"slot\" text=\"1\"/>\n" +
            "    <ui:Button name=\"slot1\" class=\"slot\" text=\"2\"/>\n" +
            "    <ui:Button name=\"slot2\" class=\"slot\" text=\"3\"/>\n" +
            "  </ui:VisualElement>\n" +
            "  <ui:Label name=\"counter\" class=\"counter\" text=\"0\"/>\n" +
            "  <ui:Slider name=\"volume\" low-value=\"0\" high-value=\"10\" value=\"2\"/>\n" +
            "  <ui:TextField name=\"chat\"/>\n" +
            "</ui:UXML>";

        private const string HotbarUss =
            ".hotbar { flex-direction: row; } .slot { width: 40px; border-color: rgb(80, 80, 80); } " +
            ".slot.is-selected { border-color: rgb(255, 200, 0); }";

        [Test]
        public void Touch_HidingAScreenMakesItsAttachedTextFieldIneligibleForTheBrowserOverlay()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            TextField field = (TextField)screen.GetElement(name: "chat").VisualElement;
            panel.Update();
            Assert.That(actual: CoreAiWebGlTextInput.IsActuallyVisible(field: field), expression: Is.True);
            screen.SetVisible(visible: false);
            Assert.That(actual: field.panel, expression: Is.Not.Null);
            Assert.That(actual: CoreAiWebGlTextInput.IsActuallyVisible(field: field), expression: Is.False);
        }

        [Test]
        public void Touch_ScrollingAFieldOutsideTheClipClosesItsBrowserEditor()
        {
            using RuntimeUiTestPanel panel = new();
            ScrollView scroll = new();
            scroll.style.height = 100f;
            scroll.style.width = 240f;
            scroll.contentViewport.style.overflow = Overflow.Hidden;
            TextField field = new();
            field.style.height = 44f;
            field.style.flexShrink = 0;
            scroll.Add(child: field);
            VisualElement spacer = new();
            spacer.style.height = 360f;
            spacer.style.flexShrink = 0;
            scroll.Add(child: spacer);
            panel.Root.Add(child: scroll);
            panel.Update();
            Assert.That(actual: CoreAiWebGlTextInput.TryGetVisibleBounds(field: field, bounds: out Rect before), expression: Is.True);
            scroll.scrollOffset = new Vector2(x: 0f, y: 20f);
            panel.Update();
            Assert.That(actual: CoreAiWebGlTextInput.TryGetVisibleBounds(field: field, bounds: out Rect clipped), expression: Is.True);
            Assert.That(actual: clipped.height, expression: Is.LessThan(expected: before.height));
            scroll.scrollOffset = new Vector2(x: 0f, y: 160f);
            panel.Update();
            Assert.That(actual: CoreAiWebGlTextInput.IsActuallyVisible(field: field), expression: Is.False);
        }

        [Test]
        public void Touch_BrowserEditsAreRejectedWhenAFieldBecomesReadOnlyOrDisabled()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            TextField field = (TextField)screen.GetElement(name: "chat").VisualElement;
            CoreAiWebGlTextInput.ApplyDomEdit(field: field, text: "accepted");
            screen.Root.SetEnabled(value: false);
            Assert.That(actual: CoreAiWebGlTextInput.CanEdit(field: field), expression: Is.False);
            CoreAiWebGlTextInput.ApplyDomEdit(field: field, text: "parent disabled");
            Assert.That(actual: field.value, expression: Is.EqualTo(expected: "accepted"));
            screen.Root.SetEnabled(value: true);
            field.isReadOnly = true;
            Assert.That(actual: CoreAiWebGlTextInput.CanEdit(field: field), expression: Is.False);
            CoreAiWebGlTextInput.ApplyDomEdit(field: field, text: "readonly");
            Assert.That(actual: field.value, expression: Is.EqualTo(expected: "accepted"));
            field.isReadOnly = false;
            Assert.That(actual: CoreAiWebGlTextInput.CanEdit(field: field), expression: Is.True);
            CoreAiWebGlTextInput.ApplyDomEdit(field: field, text: "editable again");
            Assert.That(actual: field.value, expression: Is.EqualTo(expected: "editable again"));
        }

        [Test]
        public void CreateScreen_BuildsStylesAndAnswersQueries()
        {
            using RuntimeUiTestPanel panel = new();

            RuntimeUiResult result = panel.Host.CreateScreen(id: "hud", uxml: HotbarUxml, uss: HotbarUss);

            Assert.IsTrue(condition: result.Success, message: result.ToString());
            Assert.AreEqual(expected: 0, actual: result.Diagnostics.Count,
                message: string.Join(separator: "\n", values: result.Diagnostics));
            RuntimeUiScreen screen = result.Screen;
            Assert.AreEqual(expected: 7, actual: screen.ElementCount);
            Assert.AreSame(expected: panel.Host.LayerRoot, actual: screen.Root.parent.parent);
            RuntimeUiElement first = screen.Query(selector: "#hotbar > .slot:enabled");
            Assert.AreEqual(expected: "slot0", actual: first.Name);
            List<RuntimeUiElement> slots = new();
            Assert.AreEqual(expected: 3, actual: screen.QueryAll(selector: ".slot", results: slots));
            Assert.AreEqual(expected: 40f, actual: slots[index: 2].VisualElement.style.width.value.value);
            Assert.AreEqual(expected: "2", actual: slots[index: 1].Text);
        }

        [Test]
        public void CachedResourcesIcons_SwitchWithoutAllocatingInUnityHost()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "icons", uxml: "<ui:Image name=\"slot\"/>", uss: null);
            RuntimeUiElement slot = screen.Query(selector: "#slot");
            Image image = (Image)slot.VisualElement;
            const string torch = "rbxasset://CoreAIMods/BlockWorld/Icons/Torch.png";
            const string coal = "rbxasset://CoreAIMods/BlockWorld/Icons/Coal.png";
            Assert.IsTrue(condition: slot.SetAttribute(name: "image", value: torch));
            Texture torchTexture = image.image;
            Assert.IsNotNull(anObject: torchTexture);
            Assert.IsTrue(condition: slot.SetAttribute(name: "image", value: coal));
            Texture coalTexture = image.image;
            Assert.IsNotNull(anObject: coalTexture);
            Assert.AreNotSame(expected: torchTexture, actual: coalTexture);

            for (int i = 0; i < 128; i++)
                slot.SetAttribute(name: "image", value: (i & 1) == 0 ? torch : coal);

            long start = GC.GetAllocatedBytesForCurrentThread();
            bool accepted = true;
            for (int i = 0; i < 2000; i++)
                accepted &= slot.SetAttribute(name: "image", value: (i & 1) == 0 ? torch : coal);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

            Assert.IsTrue(condition: accepted);
            Assert.AreSame(expected: coalTexture, actual: image.image);
            Assert.AreEqual(expected: 0L, actual: allocated, message: "2,000 warmed switches using the Unity host");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DottedResourcesKeys_KeepTheirResolutionInBothLoadOrders(bool dottedPathFirst)
        {
            const string torch = "CoreAIMods/BlockWorld/Icons/Torch";
            RuntimeUiAssetRegistry assets = new();
            string withBareSuffix = torch + ".Missing";
            string withExtension = withBareSuffix + ".png";

            bool first = assets.TryResolveBackground(reference: dottedPathFirst ? withExtension : withBareSuffix,
                isResource: true, background: out Background firstImage);
            bool second = assets.TryResolveBackground(reference: dottedPathFirst ? withBareSuffix : withExtension,
                isResource: true, background: out Background secondImage);

            Assert.IsTrue(condition: dottedPathFirst ? second : first);
            Assert.IsFalse(condition: dottedPathFirst ? first : second);
            Assert.AreSame(expected: Resources.Load<Texture2D>(path: torch),
                actual: (dottedPathFirst ? secondImage : firstImage).texture);
        }

        [Test]
        public void CreateScreen_DuplicateId_IsRefused()
        {
            using RuntimeUiTestPanel panel = new();
            panel.Create(id: "hud", uxml: "<ui:Label/>", uss: null);

            RuntimeUiResult duplicate = panel.Host.CreateScreen(id: "hud", uxml: "<ui:Label/>", uss: null);

            Assert.IsFalse(condition: duplicate.Success);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UiScreenExists, actual: duplicate.ErrorCode);
        }

        [Test]
        public void Api_ReadsAndWritesTextValueVisibilityClassesAndStyle()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            RuntimeUiElement counter = screen.GetElement(name: "counter");
            RuntimeUiElement volume = screen.GetElement(name: "volume");
            RuntimeUiElement slot = screen.GetElement(name: "slot1");

            Assert.IsTrue(condition: counter.SetText(text: "42"));
            Assert.IsTrue(condition: volume.SetNumber(value: 7.5f));
            Assert.IsTrue(condition: volume.TryGetValue(value: out string volumeText));
            Assert.IsTrue(condition: slot.AddClass(className: "is-selected"));
            Assert.IsTrue(condition: counter.SetStyle(property: "color", value: "rgb(255, 0, 0)"));
            Assert.IsTrue(condition: counter.SetStyle(property: UssPropertyId.FontSize,
                value: UssValue.FromLength(value: 30f)));
            counter.Visible = false;

            Assert.AreEqual(expected: "42", actual: ((Label)counter.VisualElement).text);
            Assert.AreEqual(expected: "7.5", actual: volumeText);
            Assert.AreEqual(expected: new Color(r: 1f, g: 200f / 255f, b: 0f, a: 1f),
                actual: slot.VisualElement.style.borderTopColor.value);
            Assert.AreEqual(expected: Color.red, actual: counter.VisualElement.style.color.value);
            Assert.AreEqual(expected: 30f, actual: counter.VisualElement.style.fontSize.value.value);
            Assert.AreEqual(expected: DisplayStyle.None, actual: counter.VisualElement.style.display.value);
            Assert.IsFalse(condition: counter.Visible);
            Assert.IsFalse(condition: counter.SetNumber(value: 1f), message: "A label has no numeric value.");
            Assert.IsFalse(condition: counter.SetStyle(property: "cursor", value: "link"),
                message: "An unsupported property is refused...");
            Assert.AreEqual(expected: 1,
                actual: CountOf(diagnostics: screen.Diagnostics, code: RuntimeUiDiagnosticCodes.UssUnsupportedProperty),
                message: "...and reported once.");
            Assert.IsTrue(condition: counter.TryGetResolvedStyle(property: UssPropertyId.Color,
                value: out UssValue resolved));
            Assert.AreEqual(expected: 1f, actual: resolved.A);
        }

        [Test]
        public void ReplaceUss_RestylesTheSameTree_AndKeepsTheSelectedSlot()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            RuntimeUiElement slot = screen.GetElement(name: "slot1");
            VisualElement before = slot.VisualElement;
            slot.AddClass(className: "is-selected");
            int buildVersion = screen.BuildVersion;

            RuntimeUiResult result = screen.ReplaceUss(
                uss: ".slot { width: 64px; } .slot.is-selected { border-color: rgb(0, 0, 255); }");

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: buildVersion, actual: screen.BuildVersion,
                message: "A USS replace must not rebuild the tree.");
            Assert.AreSame(expected: before, actual: slot.VisualElement);
            Assert.IsTrue(condition: slot.HasClass(className: "is-selected"));
            Assert.AreEqual(expected: 64f, actual: before.style.width.value.value);
            Assert.AreEqual(expected: Color.blue, actual: before.style.borderTopColor.value);
        }

        [Test]
        public void ReplaceUxml_KeepsValuesAndHandlesOfMatchingNames_AndDetachesTheRest()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            RuntimeUiElement volume = screen.GetElement(name: "volume");
            RuntimeUiElement slot = screen.GetElement(name: "slot1");
            RuntimeUiElement slot2 = screen.GetElement(name: "slot2");
            RuntimeUiElement chat = screen.GetElement(name: "chat");
            ((Slider)volume.VisualElement).SetValueWithoutNotify(newValue: 9f);
            ((TextField)chat.VisualElement).SetValueWithoutNotify(newValue: "hello");
            slot.AddClass(className: "is-selected");
            slot.SetText(text: "A");
            int clicks = 0;
            slot.Clicked += _ => clicks++;

            RuntimeUiResult result = screen.ReplaceUxml(
                uxml: "<ui:VisualElement name=\"hotbar\" class=\"hotbar\">" +
                      "<ui:Button name=\"slot0\" class=\"slot\"/><ui:Button name=\"slot1\" class=\"slot\"/>" +
                      "</ui:VisualElement><ui:Slider name=\"volume\" high-value=\"10\"/><ui:TextField name=\"chat\"/>");

            Assert.IsTrue(condition: result.Success, message: result.ToString());
            Assert.IsTrue(condition: volume.IsAlive);
            Assert.IsTrue(condition: volume.TryGetNumber(value: out float kept));
            Assert.AreEqual(expected: 9f, actual: kept, message: "The slider keeps the value the player set.");
            Assert.AreEqual(expected: "hello", actual: chat.Text);
            Assert.IsTrue(condition: slot.IsAlive);
            Assert.IsTrue(condition: slot.HasClass(className: "is-selected"),
                message: "Classes set through the handle are replayed.");
            Assert.AreEqual(expected: "A", actual: slot.Text, message: "Text set through the handle is replayed.");
            Assert.AreEqual(expected: 1, actual: slot.SubscriberCount, message: "Subscribers survive the rebuild.");
            Assert.IsTrue(condition: slot.HasRegisteredEvents, message: "...and are wired to the new element.");
            Assert.IsFalse(condition: slot2.IsAlive, message: "slot2 is gone from the markup.");
            Assert.IsFalse(condition: slot2.SetText(text: "x"));
        }

        [Test]
        public void ShowHideSortOrderAndStack_OrderTheScreenLayers()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen hud = panel.Create(id: "hud", uxml: "<ui:Label/>", uss: null);
            RuntimeUiScreen menu = panel.Create(id: "menu", uxml: "<ui:Label/>", uss: null);
            RuntimeUiScreen dialog = panel.Create(id: "dialog", uxml: "<ui:Label/>", uss: null);
            VisualElement layer = panel.Host.LayerRoot;

            hud.SetSortOrder(sortOrder: 10);
            Assert.AreSame(expected: hud.Root.parent, actual: layer[key: layer.childCount - 1],
                message: "Higher sort order draws on top.");

            hud.SetSortOrder(sortOrder: 0);
            panel.Host.PushScreen(screen: menu);
            panel.Host.PushScreen(screen: dialog, hidePrevious: true);
            Assert.IsFalse(condition: menu.IsVisible, message: "Pushing with hidePrevious hides the previous top.");
            Assert.AreSame(expected: dialog.Root.parent, actual: layer[key: layer.childCount - 1]);

            Assert.AreSame(expected: dialog, actual: panel.Host.PopScreen());
            Assert.IsFalse(condition: dialog.IsVisible);
            Assert.IsTrue(condition: menu.IsVisible, message: "Popping re-shows the screen the push hid.");

            hud.Hide();
            Assert.AreEqual(expected: DisplayStyle.None, actual: hud.Root.parent.style.display.value);
            hud.Show();
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: hud.Root.parent.style.display.value);
        }

        [Test]
        public void Destroy_LeavesNoElementsCallbacksOrSubscribers()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml,
                uss: HotbarUss + " .slot:hover { opacity: 1; }");
            RuntimeUiElement slot = screen.GetElement(name: "slot0");
            slot.Clicked += _ => { };
            slot.PointerEntered += _ => { };
            screen.GetElement(name: "volume").ValueChanged += _ => { };
            RuntimeUiScreen destroyed = null;
            panel.Host.ScreenDestroyed += s => destroyed = s;
            Assert.Greater(arg1: screen.LiveCallbackCount, arg2: 0);
            Assert.AreEqual(expected: 3, actual: screen.LiveSubscriberCount);

            Assert.IsTrue(condition: panel.Host.DestroyScreen(id: "hud"));

            Assert.IsTrue(condition: screen.IsDestroyed);
            Assert.AreSame(expected: screen, actual: destroyed);
            Assert.AreEqual(expected: 0, actual: screen.LiveCallbackCount, message: "Zero state callbacks remain.");
            Assert.AreEqual(expected: 0, actual: screen.LiveSubscriberCount, message: "Zero subscribers remain.");
            Assert.AreEqual(expected: 0, actual: screen.LiveHandleRegistrationCount,
                message: "Zero UI Toolkit registrations remain.");
            Assert.IsFalse(condition: slot.IsAlive);
            Assert.AreEqual(expected: 0, actual: slot.SubscriberCount, message: "The handle drops its subscribers.");
            Assert.IsFalse(condition: slot.HasRegisteredEvents);
            Assert.IsNull(anObject: screen.Root.parent?.parent, message: "The screen layer left the host layer.");
            Assert.AreEqual(expected: 0, actual: screen.Root.childCount);
            Assert.AreEqual(expected: 0, actual: panel.Host.Screens.Count);
            Assert.IsFalse(condition: screen.ReplaceUss(uss: ".a { color: red; }").Success);
        }

        [Test]
        public void DestroyScreensOwnedBy_RemovesOnlyThatOwnersScreens()
        {
            using RuntimeUiTestPanel panel = new();
            panel.Host.CreateScreen(id: "a", uxml: null, uss: null,
                options: new RuntimeUiScreenOptions { Owner = "mod.one" });
            panel.Host.CreateScreen(id: "b", uxml: null, uss: null,
                options: new RuntimeUiScreenOptions { Owner = "mod.one" });
            panel.Host.CreateScreen(id: "c", uxml: null, uss: null,
                options: new RuntimeUiScreenOptions { Owner = "mod.two" });

            Assert.AreEqual(expected: 2, actual: panel.Host.DestroyScreensOwnedBy(owner: "mod.one"));

            Assert.AreEqual(expected: 1, actual: panel.Host.Screens.Count);
            Assert.AreEqual(expected: "c", actual: panel.Host.Screens[index: 0].Id);
        }

        [Test]
        public void ThemeToken_ChangesRestyleEveryScreen_AndAScreenOverrideKeepsItsOwnValue()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen plain = panel.Create(id: "plain", uxml: "<ui:Label name=\"l\"/>",
                uss: "Label { color: var(--cai-color-accent); }");
            RuntimeUiScreen own = panel.Create(id: "own", uxml: "<ui:Label name=\"l\"/>",
                uss: ":root { --cai-color-accent: rgb(0, 255, 0); } Label { color: var(--cai-color-accent); }");

            panel.Host.Theme.SetToken(name: "--cai-color-accent", value: "rgb(0, 0, 255)");

            Assert.AreEqual(expected: Color.blue, actual: plain.GetElement(name: "l").VisualElement.style.color.value);
            Assert.AreEqual(expected: Color.green, actual: own.GetElement(name: "l").VisualElement.style.color.value);
        }

        [Test]
        public void TextFieldFocus_RaisesTheTextInputSignal_AndHidingTheScreenReleasesIt()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: HotbarUxml, uss: HotbarUss);
            List<bool> changes = new();
            panel.Host.TextInputFocusChanged += changes.Add;
            IRuntimeUiTextInputFocus signal = panel.Host;

            screen.GetElement(name: "chat").Focus();
            Assert.IsTrue(condition: signal.IsTextInputFocused,
                message: "Focusing the text field must raise the typing signal.");

            screen.GetElement(name: "slot0").Focus();
            Assert.IsFalse(condition: signal.IsTextInputFocused, message: "A focused button is not typing.");

            screen.GetElement(name: "chat").Focus();
            screen.Hide();
            Assert.IsFalse(condition: signal.IsTextInputFocused,
                message: "Hiding the screen releases the field it holds.");
            CollectionAssert.AreEqual(expected: new[] { true, false, true, false }, actual: changes);
        }

        [Test]
        public void Events_ClickedValueChangedSubmitted_ReachSubscribers_AndAThrowingHandlerIsContained()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud",
                uxml: "<ui:Button name=\"b\"/><ui:Toggle name=\"t\"/><ui:TextField name=\"f\"/>", uss: null);
            int clicked = 0;
            int changed = 0;
            int submitted = 0;
            RuntimeUiElement button = screen.GetElement(name: "b");
            button.Clicked += _ => throw new InvalidOperationException(message: "handler bug");
            button.Clicked += _ => clicked++;
            screen.GetElement(name: "t").ValueChanged += _ => changed++;
            screen.GetElement(name: "f").Submitted += _ => submitted++;

            using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button.VisualElement;
                button.VisualElement.SendEvent(e: submit);
            }

            ((Toggle)screen.GetElement(name: "t").VisualElement).value = true;
            using (KeyDownEvent enter =
                   KeyDownEvent.GetPooled(c: '\n', keyCode: KeyCode.Return, modifiers: EventModifiers.None))
            {
                enter.target = screen.GetElement(name: "f").VisualElement;
                screen.GetElement(name: "f").VisualElement.SendEvent(e: enter);
            }

            Assert.AreEqual(expected: 1, actual: clicked,
                message: "The second handler still runs after the first one threw.");
            Assert.AreEqual(expected: 1, actual: changed);
            Assert.AreEqual(expected: 1, actual: submitted);
        }

        [Test]
        public void ScrollView_ThePlayerScrollsAUxmlScrollView_AndItsHandleReportsThat_ButNotItsOwnWrites()
        {
            using RuntimeUiTestPanel panel = new(withTheme: true);
            RuntimeUiScreen screen = panel.Create(id: "log",
                uxml: "<ui:ScrollView name=\"s\" style=\"width: 100px; height: 100px;\">" +
                      "<ui:VisualElement style=\"height: 500px;\"/></ui:ScrollView><ui:Label name=\"l\"/>", uss: null);
            panel.Update();
            panel.Update();
            RuntimeUiElement handle = screen.GetElement(name: "s");
            ScrollView view = (ScrollView)handle.VisualElement;
            int reported = 0;
            handle.ScrollChanged += _ => reported++;

            Assert.Greater(arg1: view.verticalScroller.highValue, arg2: 0f,
                message: "content taller than the view gives the player a range");
            view.verticalScroller.value = 120f;
            Assert.AreEqual(expected: 120f, actual: handle.ScrollOffset.y, delta: 0.01f,
                message: "the player's scroll moves the view");
            Assert.AreEqual(expected: 1, actual: reported, message: "and is reported");

            Assert.IsTrue(condition: handle.SetScrollOffset(offset: new Vector2(x: 0f, y: 40f)));
            Assert.AreEqual(expected: 40f, actual: handle.ScrollOffset.y, delta: 0.01f);
            Assert.AreEqual(expected: 1, actual: reported, message: "twin: the API's own write is not reported");
            Assert.IsFalse(condition: handle.SetScrollOffset(offset: new Vector2(x: 0f, y: float.NaN)),
                message: "a non-finite offset is refused");

            RuntimeUiElement label = screen.GetElement(name: "l");
            Assert.IsFalse(condition: label.SetScrollOffset(offset: new Vector2(x: 0f, y: 10f)),
                message: "only a scroll view scrolls");
            Assert.AreEqual(expected: Vector2.zero, actual: label.ScrollOffset);
            Assert.Greater(arg1: screen.LiveHandleRegistrationCount, arg2: 0);
        }

        [Test]
        public void CreateElement_WithoutMarkup_BuildsAbsoluteAndFlexLayoutsAndZOrder()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen =
                panel.Create(id: "gui", uxml: null, uss: ".frame { background-color: rgb(10, 10, 10); }");
            RuntimeUiElement frame =
                screen.CreateElement(kind: RuntimeUiElementKind.VisualElement, parent: null, name: "frame");
            frame.AddClass(className: "frame");
            frame.SetStyle(property: UssPropertyId.Position, value: UssValue.FromKeyword(keyword: "absolute"));
            frame.SetStyle(property: UssPropertyId.Left, value: UssValue.FromLength(value: 50f, unit: UssUnit.Percent));
            frame.SetStyle(property: UssPropertyId.MarginLeft, value: UssValue.FromLength(value: -20f));
            frame.SetStyle(property: UssPropertyId.Translate,
                value: UssValue.FromPair(a: -50f, unitA: UssUnit.Percent, b: 0f, unitB: UssUnit.Pixel));
            RuntimeUiElement row = frame.CreateChild(kind: RuntimeUiElementKind.VisualElement, name: "row");
            row.SetStyle(property: "flex-direction", value: "row");
            RuntimeUiElement back = row.CreateChild(kind: RuntimeUiElementKind.Label, name: "back");
            RuntimeUiElement front = row.CreateChild(kind: RuntimeUiElementKind.Button, name: "front");

            back.SetZOrder(zOrder: 5);

            Assert.AreEqual(expected: 4, actual: screen.ElementCount);
            Assert.AreEqual(expected: new Color(r: 10f / 255f, g: 10f / 255f, b: 10f / 255f, a: 1f),
                actual: frame.VisualElement.style.backgroundColor.value,
                message: "API-created elements are styled by the screen's USS like markup elements.");
            Assert.AreEqual(expected: Position.Absolute, actual: frame.VisualElement.style.position.value);
            Assert.AreEqual(expected: FlexDirection.Row, actual: row.VisualElement.style.flexDirection.value);
            Assert.AreEqual(expected: 1, actual: row.VisualElement.IndexOf(element: back.VisualElement),
                message: "A higher z-order draws on top.");
            Assert.AreEqual(expected: 0, actual: row.VisualElement.IndexOf(element: front.VisualElement));
            Assert.AreSame(expected: frame, actual: row.Parent);
            Assert.IsTrue(condition: back.Remove());
            Assert.IsFalse(condition: back.IsAlive);
            Assert.AreEqual(expected: 3, actual: screen.ElementCount);
        }

        [Test]
        public void ListView_RowsAreCreatedStyledAndBoundToTheItems()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "inv",
                uxml: "<ui:ListView name=\"items\" fixed-item-height=\"20\"/>",
                uss: ".cai-list-item { color: rgb(0, 255, 0); }");
            RuntimeUiElement list = screen.GetElement(name: "items");

            Assert.IsTrue(condition: list.SetItems(items: new[] { "Sword", "Shield" }));
            ListView view = (ListView)list.VisualElement;
            VisualElement row = view.makeItem();
            view.bindItem(arg1: row, arg2: 1);

            Assert.AreEqual(expected: 2, actual: view.itemsSource.Count);
            Assert.IsTrue(condition: row.ClassListContains(cls: RuntimeUiScreen.ListItemClass));
            Assert.AreEqual(expected: "Shield", actual: ((Label)row).text);
            Assert.AreEqual(expected: Color.green, actual: row.style.color.value);
        }

        [Test]
        public void Limits_TooLargeTextAndTooManyElements_AreRefusedWithCodes()
        {
            using RuntimeUiTestPanel panel = new(options: new RuntimeUiHostOptions
            {
                MaxElementsPerScreen = 3,
                MaxScreens = 1,
                ParseLimits = new RuntimeUiParseLimits { MaxTextLength = 200 }
            });

            RuntimeUiResult tooLarge =
                panel.Host.CreateScreen(id: "a", uxml: new string(c: ' ', count: 201), uss: null);
            RuntimeUiResult tooMany =
                panel.Host.CreateScreen(id: "a", uxml: "<ui:Label/><ui:Label/><ui:Label/><ui:Label/>", uss: null);
            RuntimeUiScreen ok = panel.Create(id: "a", uxml: "<ui:Label/>", uss: null);
            RuntimeUiResult tooManyScreens = panel.Host.CreateScreen(id: "b", uxml: null, uss: null);

            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UiTextTooLarge, actual: tooLarge.ErrorCode);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UiElementLimit, actual: tooMany.ErrorCode);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UiScreenLimit, actual: tooManyScreens.ErrorCode);
            ok.CreateElement(kind: RuntimeUiElementKind.Label);
            ok.CreateElement(kind: RuntimeUiElementKind.Label);
            Assert.IsNull(anObject: ok.CreateElement(kind: RuntimeUiElementKind.Label),
                message: "The fourth element exceeds the limit.");
            Assert.AreEqual(expected: 1,
                actual: CountOf(diagnostics: ok.Diagnostics, code: RuntimeUiDiagnosticCodes.UiElementLimit));
        }

        [Test]
        public void UnsupportedRule_ReportsOnceWithItsLine_AndTheSupportedTwinReportsNothing()
        {
            using RuntimeUiTestPanel panel = new();

            RuntimeUiResult unsupported =
                panel.Host.CreateScreen(id: "a", uxml: HotbarUxml, uss: ".slot {\n  cursor: link;\n}");
            RuntimeUiResult supported =
                panel.Host.CreateScreen(id: "b", uxml: HotbarUxml, uss: ".slot {\n  opacity: 1;\n}");

            Assert.AreEqual(expected: 1, actual: unsupported.Diagnostics.Count,
                message: string.Join(separator: "\n", values: unsupported.Diagnostics));
            Assert.AreEqual(expected: 2, actual: unsupported.Diagnostics[index: 0].Line);
            Assert.AreEqual(expected: 0, actual: supported.Diagnostics.Count,
                message: string.Join(separator: "\n", values: supported.Diagnostics));
        }

        [UnityTest]
        public System.Collections.IEnumerator AutoCreatedSurface_IsBuiltOnFirstUse_AndDisposedWithTheHost()
        {
            yield return null;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                // WHY: the host's auto-created PanelRenderer gets its root through the UI reload callback,
                // which needs a graphics device; -nographics batch runs never build a panel to attach to.
                Assert.Ignore(message: "The auto-created panel needs a graphics device to build its root; run without -nographics.");

            RuntimeUiHost host = new(options: new RuntimeUiHostOptions { PersistAcrossScenes = false });
            try
            {
                Assert.IsNull(anObject: host.LayerRoot, message: "Nothing is created before the first screen.");

                host.CreateScreen(id: "hud", uxml: "<ui:Label/>", uss: null);
                // WHY: the PanelRenderer hands over its root after activation; the host attaches the layer on
                // RootChanged, so the panel is there within a few editor updates, not on the creating call.
                for (int frame = 0; frame < 30 && host.LayerRoot == null; frame++) yield return null;

                Assert.IsNotNull(anObject: host.LayerRoot, message: "A fresh world gets a panel without any setup.");
                Assert.IsNotNull(anObject: GameObject.Find(name: "CoreAI Runtime UI"));
            }
            finally
            {
                host.Dispose();
            }

            Assert.IsNull(anObject: GameObject.Find(name: "CoreAI Runtime UI"));
        }

        [Test]
        public void DisabledHost_RefusesWithUiDisabled()
        {
            IRuntimeUiHost host = new DisabledRuntimeUiHost();

            RuntimeUiResult result = host.CreateScreen(id: "hud", uxml: "<ui:Label/>", uss: null);

            Assert.IsFalse(condition: host.IsEnabled);
            Assert.IsFalse(condition: result.Success);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UiDisabled, actual: result.ErrorCode);
            Assert.IsFalse(condition: host.IsTextInputFocused);
        }

        [Test]
        public void Installer_RegistersOneHostForBothContracts()
        {
            ContainerBuilder builder = new();
            builder.RegisterRuntimeUi(options: new RuntimeUiHostOptions { AutoCreateSurface = false });
            IObjectResolver container = builder.Build();
            try
            {
                IRuntimeUiHost host = container.Resolve<IRuntimeUiHost>();
                Assert.IsInstanceOf<RuntimeUiHost>(actual: host);
                Assert.AreSame(expected: host, actual: container.Resolve<IRuntimeUiTextInputFocus>());
            }
            finally
            {
                container.Dispose();
            }
        }

        [Test]
        public void Installer_Disabled_RegistersTheSwitchedOffHost()
        {
            ContainerBuilder builder = new();
            builder.RegisterRuntimeUi(options: new RuntimeUiHostOptions { Enabled = false });
            IObjectResolver container = builder.Build();
            try
            {
                Assert.IsInstanceOf<DisabledRuntimeUiHost>(actual: container.Resolve<IRuntimeUiHost>());
            }
            finally
            {
                container.Dispose();
            }
        }

        [Test]
        public void HostGame_ReplacesTheHostWithItsOwn()
        {
            ContainerBuilder builder = new();
            builder.RegisterRuntimeUi(options: new RuntimeUiHostOptions { AutoCreateSurface = false });
            builder.Register<DisabledRuntimeUiHost>(lifetime: Lifetime.Singleton).As<IRuntimeUiHost>();
            IObjectResolver container = builder.Build();
            try
            {
                Assert.IsInstanceOf<DisabledRuntimeUiHost>(actual: container.Resolve<IRuntimeUiHost>(),
                    message: "The host game's registration, made after RegisterRuntimeUi, wins.");
            }
            finally
            {
                container.Dispose();
            }
        }

        private static int CountOf(IReadOnlyList<RuntimeUiDiagnostic> diagnostics, string code)
        {
            int count = 0;
            for (int i = 0; i < diagnostics.Count; i++)
                if (diagnostics[index: i].Code == code)
                    count++;

            return count;
        }
    }
}
