using CoreAI.RuntimeUi;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The style applier and the screen's state tracking: cascade results land on UI Toolkit inline
    /// styles, properties that stop applying are reset, and hover/active/focus/disabled/checked rules
    /// follow the element's state as it changes.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiStyleApplierEditModeTests
    {
        [Test]
        public void Apply_TypedValues_LandOnInlineStyles()
        {
            RuntimeUiStyleApplier applier = new(assets: null);
            VisualElement element = new();

            Assert.IsTrue(condition: applier.Apply(style: element.style, id: UssPropertyId.Width,
                value: UssValue.FromLength(value: 50f, unit: UssUnit.Percent),
                error: out _));
            Assert.IsTrue(condition: applier.Apply(style: element.style, id: UssPropertyId.Position,
                value: UssValue.FromKeyword(keyword: "absolute"),
                error: out _));
            Assert.IsTrue(condition: applier.Apply(style: element.style, id: UssPropertyId.BackgroundColor,
                value: UssValue.FromColor(r: 1f, g: 0f, b: 0f, a: 0.5f), error: out _));
            Assert.IsTrue(condition: applier.Apply(style: element.style, id: UssPropertyId.Translate,
                value: UssValue.FromPair(a: -50f, unitA: UssUnit.Percent, b: 4f, unitB: UssUnit.Pixel), error: out _));
            Assert.IsTrue(condition: applier.Apply(style: element.style, id: UssPropertyId.Height,
                value: UssValue.FromKeyword(keyword: "auto"), error: out _));

            Assert.AreEqual(expected: new Length(value: 50f, unit: LengthUnit.Percent),
                actual: element.style.width.value);
            Assert.AreEqual(expected: Position.Absolute, actual: element.style.position.value);
            Assert.AreEqual(expected: new Color(r: 1f, g: 0f, b: 0f, a: 0.5f),
                actual: element.style.backgroundColor.value);
            Assert.AreEqual(expected: new Length(value: -50f, unit: LengthUnit.Percent),
                actual: element.style.translate.value.x);
            Assert.AreEqual(expected: StyleKeyword.Auto, actual: element.style.height.keyword);
        }

        [Test]
        public void Apply_UnknownImage_IsRefusedWithAReason()
        {
            RuntimeUiStyleApplier applier = new(assets: new RuntimeUiAssetRegistry(loadFromResources: false));
            VisualElement element = new();

            bool applied = applier.Apply(style: element.style, id: UssPropertyId.BackgroundImage,
                value: UssValue.FromAsset(path: "Icons/missing", isResource: true), error: out string error);

            Assert.IsFalse(condition: applied);
            StringAssert.Contains(expected: "Icons/missing", actual: error);
        }

        [Test]
        public void Screen_RuleThatStopsMatching_ResetsItsInlineProperty()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: "<ui:Label name=\"a\" class=\"big\"/>",
                uss: ".big { font-size: 40px; width: 10px; }");
            RuntimeUiElement label = screen.GetElement(name: "a");
            Assert.AreEqual(expected: 40f, actual: label.VisualElement.style.fontSize.value.value);

            label.RemoveClass(className: "big");

            Assert.AreEqual(expected: StyleKeyword.Null, actual: label.VisualElement.style.fontSize.keyword,
                message: "A property no rule sets any more must not linger as an inline value.");
            Assert.AreEqual(expected: StyleKeyword.Null, actual: label.VisualElement.style.width.keyword);
        }

        [Test]
        public void Hover_Active_Focus_RestyleAndRevert()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: "<ui:Button name=\"b\" class=\"slot\"/>",
                uss: ".slot { opacity: 0.5; } .slot:hover { opacity: 0.8; } .slot:active { opacity: 1; } " +
                     ".slot:focus { width: 33px; }");
            RuntimeUiElement button = screen.GetElement(name: "b");
            VisualElement element = button.VisualElement;

            Assert.AreEqual(expected: 0.5f, actual: element.style.opacity.value, delta: 1e-5f);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Hover, on: true);
            Assert.AreEqual(expected: 0.8f, actual: element.style.opacity.value, delta: 1e-5f);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Active, on: true);
            Assert.AreEqual(expected: 1f, actual: element.style.opacity.value, delta: 1e-5f);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Active, on: false);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Hover, on: false);
            Assert.AreEqual(expected: 0.5f, actual: element.style.opacity.value, delta: 1e-5f);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Focus, on: true);
            Assert.AreEqual(expected: 33f, actual: element.style.width.value.value);
            screen.SetPseudoStateForTesting(element: button, state: UssPseudoState.Focus, on: false);
            Assert.AreEqual(expected: StyleKeyword.Null, actual: element.style.width.keyword);
        }

        [Test]
        public void HoverOnAParent_RestylesTheChild()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud",
                uxml:
                "<ui:VisualElement name=\"slot\" class=\"slot\"><ui:VisualElement name=\"icon\" class=\"icon\"/></ui:VisualElement>",
                uss: ".slot:hover > .icon { scale: 1.2; }");
            RuntimeUiElement slot = screen.GetElement(name: "slot");
            VisualElement icon = screen.GetElement(name: "icon").VisualElement;

            screen.SetPseudoStateForTesting(element: slot, state: UssPseudoState.Hover, on: true);

            Assert.AreEqual(expected: new Vector3(x: 1.2f, y: 1.2f, z: 1f), actual: icon.style.scale.value.value);
        }

        [Test]
        public void Disabled_FollowsSetEnabled_ForTheWholeSubtree()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud",
                uxml: "<ui:VisualElement name=\"row\"><ui:Button name=\"b\"/></ui:VisualElement>",
                uss: "Button:disabled { opacity: 0.3; } Button:enabled { opacity: 1; }");
            RuntimeUiElement row = screen.GetElement(name: "row");
            VisualElement button = screen.GetElement(name: "b").VisualElement;
            Assert.AreEqual(expected: 1f, actual: button.style.opacity.value, delta: 1e-5f);

            row.SetEnabled(enabled: false);
            Assert.AreEqual(expected: 0.3f, actual: button.style.opacity.value, delta: 1e-5f);
            row.SetEnabled(enabled: true);
            Assert.AreEqual(expected: 1f, actual: button.style.opacity.value, delta: 1e-5f);
        }

        [Test]
        public void Checked_FollowsTheToggleValue()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen screen = panel.Create(id: "hud", uxml: "<ui:Toggle name=\"t\"/>",
                uss: "Toggle { opacity: 0.4; } Toggle:checked { opacity: 0.9; }");
            RuntimeUiElement toggle = screen.GetElement(name: "t");

            Assert.AreEqual(expected: 0.4f, actual: toggle.VisualElement.style.opacity.value, delta: 1e-5f);
            toggle.SetBool(value: true);
            Assert.AreEqual(expected: 0.9f, actual: toggle.VisualElement.style.opacity.value, delta: 1e-5f);
        }

        [Test]
        public void OnlyElementsSomeSelectorTestsForState_RegisterStateCallbacks()
        {
            using RuntimeUiTestPanel panel = new();
            RuntimeUiScreen tracked = panel.Create(id: "a", uxml: "<ui:Button class=\"slot\"/><ui:Label/>",
                uss: ".slot:hover { opacity: 1; }");
            RuntimeUiScreen untracked =
                panel.Create(id: "b", uxml: "<ui:Button class=\"slot\"/><ui:Label/>", uss: ".slot { opacity: 1; }");

            Assert.AreEqual(expected: 2, actual: tracked.LiveCallbackCount,
                message: "Pointer enter and leave on the one .slot element.");
            Assert.AreEqual(expected: 0, actual: untracked.LiveCallbackCount,
                message: "Without a state selector nothing listens.");
        }
    }
}
