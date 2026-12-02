using System.Collections.Generic;
using CoreAI.RuntimeUi;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The Unity element factory: every supported UXML element becomes the right UI Toolkit control with
    /// its attributes applied, unknown elements become labelled placeholders, and the same kinds and
    /// attributes are reachable without markup.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiElementFactoryEditModeTests
    {
        private const string EveryElementUxml =
            "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
            "  <ui:VisualElement name=\"box\" class=\"a b\" tooltip=\"tip\" picking-mode=\"Ignore\"/>\n" +
            "  <ui:Label name=\"label\" text=\"Score\" enable-rich-text=\"false\"/>\n" +
            "  <ui:Button name=\"button\" text=\"Go\"/>\n" +
            "  <ui:Toggle name=\"toggle\" label=\"Sound\" value=\"true\" text=\"on\"/>\n" +
            "  <ui:Slider name=\"slider\" low-value=\"0\" high-value=\"20\" value=\"5\" direction=\"Vertical\" inverted=\"true\"/>\n" +
            "  <ui:TextField name=\"field\" label=\"Name\" value=\"Steve\" max-length=\"12\" placeholder-text=\"type\"/>\n" +
            "  <ui:ProgressBar name=\"progress\" low-value=\"0\" high-value=\"10\" value=\"7\" title=\"HP\"/>\n" +
            "  <ui:Image name=\"image\" scale-mode=\"ScaleToFit\" tint-color=\"#ff0000\"/>\n" +
            "  <ui:ScrollView name=\"scroll\" mode=\"Horizontal\" vertical-scroller-visibility=\"Hidden\">\n" +
            "    <ui:Label name=\"inside\"/>\n" +
            "  </ui:ScrollView>\n" +
            "  <ui:ListView name=\"list\" fixed-item-height=\"24\" selection-type=\"Multiple\" show-border=\"true\"/>\n" +
            "</ui:UXML>";

        [Test]
        public void Build_EverySupportedElement_CreatesTheRightControlWithItsAttributes()
        {
            RuntimeUiElementFactory factory = new(assets: new RuntimeUiAssetRegistry(loadFromResources: false));
            UxmlDocument document = UxmlParser.Parse(text: EveryElementUxml);
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new();
            RuntimeUiDiagnosticList diagnostics = new();
            VisualElement root = new();

            for (int i = 0; i < document.Root.Children.Count; i++)
                root.Add(child: factory.Build(node: document.Root.Children[index: i], authored: authored,
                    diagnostics: diagnostics));

            Assert.AreEqual(expected: 0, actual: diagnostics.Count,
                message: string.Join(separator: "\n", values: diagnostics.Items));
            VisualElement box = root.Q<VisualElement>(name: "box");
            Assert.AreEqual(expected: typeof(VisualElement), actual: box.GetType());
            Assert.IsTrue(condition: box.ClassListContains(cls: "a") && box.ClassListContains(cls: "b"));
            Assert.AreEqual(expected: "tip", actual: box.tooltip);
            Assert.AreEqual(expected: PickingMode.Ignore, actual: box.pickingMode);
            Assert.AreEqual(expected: "Score", actual: root.Q<Label>(name: "label").text);
            Assert.IsFalse(condition: root.Q<Label>(name: "label").enableRichText);
            Assert.AreEqual(expected: "Go", actual: root.Q<Button>(name: "button").text);
            Toggle toggle = root.Q<Toggle>(name: "toggle");
            Assert.IsTrue(condition: toggle.value);
            Assert.AreEqual(expected: "Sound", actual: toggle.label);
            Assert.AreEqual(expected: "on", actual: toggle.text);
            Slider slider = root.Q<Slider>(name: "slider");
            Assert.AreEqual(expected: 20f, actual: slider.highValue);
            Assert.AreEqual(expected: 5f, actual: slider.value);
            Assert.AreEqual(expected: SliderDirection.Vertical, actual: slider.direction);
            Assert.IsTrue(condition: slider.inverted);
            TextField field = root.Q<TextField>(name: "field");
            Assert.AreEqual(expected: "Steve", actual: field.value);
            Assert.AreEqual(expected: 12, actual: field.maxLength);
            Assert.AreEqual(expected: "type", actual: field.textEdition.placeholder);
            ProgressBar progress = root.Q<ProgressBar>(name: "progress");
            Assert.AreEqual(expected: 7f, actual: progress.value);
            Assert.AreEqual(expected: "HP", actual: progress.title);
            Image image = root.Q<Image>(name: "image");
            Assert.AreEqual(expected: UnityEngine.ScaleMode.ScaleToFit, actual: image.scaleMode);
            Assert.AreEqual(expected: 1f, actual: image.tintColor.r);
            ScrollView scroll = root.Q<ScrollView>(name: "scroll");
            Assert.AreEqual(expected: ScrollViewMode.Horizontal, actual: scroll.mode);
            Assert.AreEqual(expected: ScrollerVisibility.Hidden, actual: scroll.verticalScrollerVisibility);
            Assert.AreSame(expected: scroll.contentContainer, actual: root.Q<Label>(name: "inside").hierarchy.parent,
                message: "ScrollView children go into its content container, as with the editor importer.");
            ListView list = root.Q<ListView>(name: "list");
            Assert.AreEqual(expected: 24f, actual: list.fixedItemHeight);
            Assert.AreEqual(expected: SelectionType.Multiple, actual: list.selectionType);
            Assert.IsTrue(condition: list.showBorder);
            Assert.AreEqual(expected: 11, actual: authored.Count, message: "Every authored element is recorded.");
        }

        [Test]
        public void Build_UnknownElement_IsAPlaceholderNamingWhatItReplaces_AndKeepsItsChildren()
        {
            RuntimeUiElementFactory factory = new(assets: null);
            UxmlDocument document =
                UxmlParser.Parse(text: "<ui:Foldout name=\"inv\"><ui:Label name=\"kept\"/></ui:Foldout>");
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new();

            VisualElement placeholder = factory.Build(node: document.Root.Children[index: 0], authored: authored,
                diagnostics: null);

            Assert.IsTrue(condition: placeholder.ClassListContains(cls: RuntimeUiElementFactory.PlaceholderClass));
            Assert.AreEqual(expected: "inv", actual: placeholder.name);
            Label label = placeholder.Q<Label>(className: RuntimeUiElementFactory.PlaceholderLabelClass);
            StringAssert.Contains(expected: "Foldout", actual: label.text);
            Assert.IsNotNull(anObject: placeholder.Q<Label>(name: "kept"));
            Assert.AreEqual(expected: RuntimeUiElementKind.Placeholder, actual: authored[key: placeholder].Kind);
        }

        [TestCase(arg1: RuntimeUiElementKind.VisualElement, arg2: typeof(VisualElement))]
        [TestCase(arg1: RuntimeUiElementKind.Label, arg2: typeof(Label))]
        [TestCase(arg1: RuntimeUiElementKind.Button, arg2: typeof(Button))]
        [TestCase(arg1: RuntimeUiElementKind.Toggle, arg2: typeof(Toggle))]
        [TestCase(arg1: RuntimeUiElementKind.Slider, arg2: typeof(Slider))]
        [TestCase(arg1: RuntimeUiElementKind.TextField, arg2: typeof(TextField))]
        [TestCase(arg1: RuntimeUiElementKind.ProgressBar, arg2: typeof(ProgressBar))]
        [TestCase(arg1: RuntimeUiElementKind.Image, arg2: typeof(Image))]
        [TestCase(arg1: RuntimeUiElementKind.ScrollView, arg2: typeof(ScrollView))]
        [TestCase(arg1: RuntimeUiElementKind.ListView, arg2: typeof(ListView))]
        public void Create_EveryKind_WithoutMarkup(RuntimeUiElementKind kind, System.Type expected)
        {
            RuntimeUiElementFactory factory = new(assets: null);

            VisualElement element = factory.Create(kind: kind);

            Assert.AreEqual(expected: expected, actual: element.GetType());
            Assert.AreEqual(expected: expected.Name, actual: UxmlElementCatalog.TypeNameOf(kind: kind));
        }

        [Test]
        public void ApplyAttribute_UsesTheUxmlNamesWithoutMarkup_AndRefusesUnknownOnes()
        {
            RuntimeUiElementFactory factory = new(assets: null);
            Slider slider = (Slider)factory.Create(kind: RuntimeUiElementKind.Slider);

            Assert.IsTrue(condition: factory.ApplyAttribute(element: slider, kind: RuntimeUiElementKind.Slider,
                name: "high-value", value: "50", error: out _));
            Assert.IsFalse(condition: factory.ApplyAttribute(element: slider, kind: RuntimeUiElementKind.Slider,
                name: "high-value", value: "lots",
                error: out string invalid));
            Assert.IsFalse(condition: factory.ApplyAttribute(element: slider, kind: RuntimeUiElementKind.Slider,
                name: "text", value: "x",
                error: out string unknown));

            Assert.AreEqual(expected: 50f, actual: slider.highValue);
            StringAssert.Contains(expected: "not a number", actual: invalid);
            StringAssert.Contains(expected: "not an attribute", actual: unknown);
        }

        [Test]
        public void ImageAttribute_ResolvesThroughTheAssetRegistry_AndAnUnknownImageIsReported()
        {
            RuntimeUiAssetRegistry assets = new(loadFromResources: false);
            UnityEngine.Texture2D texture = new(width: 2, height: 2);
            assets.Register(key: "sword", texture: texture);
            RuntimeUiElementFactory factory = new(assets: assets);
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Image image=\"sword\"/><ui:Image image=\"shield\"/>");
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new();
            RuntimeUiDiagnosticList diagnostics = new();

            Image known = (Image)factory.Build(node: document.Root.Children[index: 0], authored: authored,
                diagnostics: diagnostics);
            factory.Build(node: document.Root.Children[index: 1], authored: authored, diagnostics: diagnostics);

            Assert.AreSame(expected: texture, actual: known.image);
            Assert.AreEqual(expected: 1, actual: diagnostics.Count, message: "The unknown image is reported once.");
            Assert.IsTrue(condition: factory.ApplyAttribute(element: known, kind: RuntimeUiElementKind.Image,
                name: "image", value: "", error: out _));
            Assert.IsNull(anObject: known.image, message: "clearing an unresolved replacement removes the stale image");
            UnityEngine.Object.DestroyImmediate(obj: texture);
        }
    }
}
