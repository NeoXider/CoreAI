using System.Collections.Generic;
using CoreAI.RuntimeUi;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The engine-free UXML reader: the tree it builds, what it reports, and that broken markup degrades
    /// instead of throwing into the game loop. Runs in Unity EditMode and in the portable suite.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiUxmlParserEditModeTests
    {
        [Test]
        public void Parse_WellFormedScreen_BuildsNamesClassesAttributesAndNoReports()
        {
            const string uxml =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "  <ui:VisualElement name=\"hud\" class=\"cai-panel  row\">\n" +
                "    <ui:Label name=\"title\" text=\"Hello &amp; welcome\"/>\n" +
                "    <ui:Button name=\"ok\" class=\"cai-btn\" text=\"OK\"/>\n" +
                "    <ui:Slider name=\"volume\" low-value=\"0\" high-value=\"10\" value=\"5\" direction=\"vertical\"/>\n" +
                "  </ui:VisualElement>\n" +
                "</ui:UXML>";

            UxmlDocument document = UxmlParser.Parse(text: uxml);

            Assert.AreEqual(expected: 0, actual: document.Diagnostics.Count,
                message: string.Join(separator: "\n", values: document.Diagnostics));
            Assert.AreEqual(expected: 4, actual: document.ElementCount);
            UxmlNode hud = document.Root.Children[index: 0];
            Assert.AreEqual(expected: RuntimeUiElementKind.VisualElement, actual: hud.Kind);
            Assert.AreEqual(expected: "hud", actual: hud.Name);
            CollectionAssert.AreEqual(expected: new[] { "cai-panel", "row" }, actual: hud.Classes);
            Assert.AreEqual(expected: "Hello & welcome", actual: hud.Children[index: 0].GetAttribute(name: "text"));
            Assert.AreEqual(expected: RuntimeUiElementKind.Button, actual: hud.Children[index: 1].Kind);
            UxmlNode slider = hud.Children[index: 2];
            Assert.AreEqual(expected: RuntimeUiElementKind.Slider, actual: slider.Kind);
            Assert.AreEqual(expected: "Vertical", actual: slider.GetAttribute(name: "direction"),
                message: "Enum attributes are case-insensitive.");
            Assert.AreEqual(expected: 5, actual: slider.Line);
            Assert.AreSame(expected: hud, actual: slider.Parent);
        }

        [Test]
        public void Parse_ElementsWithoutNamespaceDeclarations_StillResolveToEngineElements()
        {
            UxmlDocument document =
                UxmlParser.Parse(text: "<Button text=\"a\"/><ui:Label text=\"b\"/><engine:Toggle/>");

            Assert.AreEqual(expected: 0, actual: document.Diagnostics.Count,
                message: string.Join(separator: "\n", values: document.Diagnostics));
            Assert.AreEqual(expected: RuntimeUiElementKind.Button, actual: document.Root.Children[index: 0].Kind);
            Assert.AreEqual(expected: RuntimeUiElementKind.Label, actual: document.Root.Children[index: 1].Kind);
            Assert.AreEqual(expected: RuntimeUiElementKind.Toggle, actual: document.Root.Children[index: 2].Kind);
        }

        [Test]
        public void Parse_FullyQualifiedTypeName_Resolves()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<UnityEngine.UIElements.ProgressBar value=\"3\"/>");

            Assert.AreEqual(expected: RuntimeUiElementKind.ProgressBar, actual: document.Root.Children[index: 0].Kind);
            Assert.AreEqual(expected: 0, actual: document.Diagnostics.Count);
        }

        [Test]
        public void Parse_UnknownElement_BecomesPlaceholderKeepsChildrenAndReportsItsLineOnce()
        {
            const string uxml =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "  <ui:VisualElement>\n" +
                "    <ui:Foldout name=\"inventory\">\n" +
                "      <ui:Label name=\"inside\" text=\"kept\"/>\n" +
                "    </ui:Foldout>\n" +
                "  </ui:VisualElement>\n" +
                "</ui:UXML>";

            UxmlDocument document = UxmlParser.Parse(text: uxml);

            UxmlNode placeholder = document.Root.Children[index: 0].Children[index: 0];
            Assert.IsTrue(condition: placeholder.IsPlaceholder);
            Assert.AreEqual(expected: "Foldout", actual: placeholder.ElementType);
            Assert.AreEqual(expected: "inventory", actual: placeholder.Name,
                message: "The placeholder keeps the name so queries still find it.");
            Assert.AreEqual(expected: "inside", actual: placeholder.Children[index: 0].Name);
            Assert.AreEqual(expected: 1, actual: document.Diagnostics.Count,
                message: string.Join(separator: "\n", values: document.Diagnostics));
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UxmlUnknownElement,
                actual: document.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: 3, actual: document.Diagnostics[index: 0].Line);
        }

        [Test]
        public void Parse_EditorOnlyElement_IsReportedAsEditorOnly()
        {
            UxmlDocument document = UxmlParser.Parse(
                text:
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:uie=\"UnityEditor.UIElements\"><uie:ObjectField/></ui:UXML>");

            Assert.IsTrue(condition: document.Root.Children[index: 0].IsPlaceholder);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UxmlEditorOnlyElement,
                actual: document.Diagnostics[index: 0].Code);
        }

        [Test]
        public void Parse_CustomNamespaceElement_IsAPlaceholder()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:UXML xmlns:my=\"MyGame.Ui\"><my:HealthBar/></ui:UXML>");

            Assert.IsTrue(condition: document.Root.Children[index: 0].IsPlaceholder);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UxmlUnknownElement,
                actual: document.Diagnostics[index: 0].Code);
        }

        [Test]
        public void Parse_UnclosedElement_KeepsItsChildrenAndReports()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:VisualElement name=\"a\">\n<ui:Label name=\"b\"/>");

            Assert.AreEqual(expected: "a", actual: document.Root.Children[index: 0].Name);
            Assert.AreEqual(expected: "b", actual: document.Root.Children[index: 0].Children[index: 0].Name);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlUnclosedElement));
            Assert.AreEqual(expected: 1, actual: document.Diagnostics[index: 0].Line);
        }

        [Test]
        public void Parse_StrayClosingTag_IsIgnoredAndReported()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Label name=\"a\"/></ui:Button><ui:Label name=\"b\"/>");

            Assert.AreEqual(expected: 2, actual: document.Root.Children.Count);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlMismatchedCloseTag));
        }

        [Test]
        public void Parse_ClosingAnOuterElement_ClosesTheInnerOneAndReportsIt()
        {
            UxmlDocument document = UxmlParser.Parse(
                text:
                "<ui:VisualElement name=\"outer\"><ui:Label name=\"inner\"></ui:VisualElement><ui:Label name=\"after\"/>");

            Assert.AreEqual(expected: "outer", actual: document.Root.Children[index: 0].Name);
            Assert.AreEqual(expected: "inner", actual: document.Root.Children[index: 0].Children[index: 0].Name);
            Assert.AreEqual(expected: "after", actual: document.Root.Children[index: 1].Name);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlUnclosedElement));
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "<<<>>>&&&")]
        [TestCase(arg: "<ui:Button text=")]
        [TestCase(arg: "<ui:Button text=\"never closed")]
        [TestCase(arg: "<!-- comment that never ends")]
        [TestCase(arg: "</>")]
        [TestCase(arg: "<ui:VisualElement><ui:VisualElement><ui:Label")]
        [TestCase(arg: "<![CDATA[ unterminated")]
        [TestCase(arg: "<?xml version=\"1.0\"?><ui:UXML><ui:Label text=\"&#99999999;\"/></ui:UXML>")]
        [TestCase(arg: "<a b c d e f g/><1 2 3>")]
        public void Parse_MalformedMarkup_NeverThrows(string uxml)
        {
            UxmlDocument document = null;

            Assert.DoesNotThrow(() => document = UxmlParser.Parse(text: uxml));

            Assert.IsNotNull(anObject: document);
            Assert.IsNotNull(anObject: document.Root);
        }

        [Test]
        public void Parse_UnquotedAttribute_IsReadWithAWarning()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Label name=title text=\"x\"/>");

            Assert.AreEqual(expected: "title", actual: document.Root.Children[index: 0].Name);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlMalformed));
        }

        [Test]
        public void Parse_UnsupportedAttribute_ReportsOnce_AndASupportedOneReportsNothing()
        {
            UxmlDocument unsupported = UxmlParser.Parse(text: "<ui:Button text=\"a\" icon-image=\"x.png\"/>");
            UxmlDocument supported = UxmlParser.Parse(text: "<ui:Button text=\"a\" tooltip=\"b\"/>");

            Assert.AreEqual(expected: 1, actual: unsupported.Diagnostics.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UxmlUnsupportedAttribute,
                actual: unsupported.Diagnostics[index: 0].Code);
            Assert.IsNull(anObject: unsupported.Root.Children[index: 0].GetAttribute(name: "icon-image"));
            Assert.AreEqual(expected: 0, actual: supported.Diagnostics.Count,
                message: string.Join(separator: "\n", values: supported.Diagnostics));
        }

        [Test]
        public void Parse_InvalidAttributeValue_IsReportedAndDropped()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Slider low-value=\"lots\" high-value=\"10\"/>");

            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlInvalidAttributeValue));
            Assert.IsNull(anObject: document.Root.Children[index: 0].GetAttribute(name: "low-value"));
            Assert.AreEqual(expected: "10", actual: document.Root.Children[index: 0].GetAttribute(name: "high-value"));
        }

        [Test]
        public void Parse_TextContentOfALabel_BecomesItsTextWithAnInfo()
        {
            UxmlDocument document =
                UxmlParser.Parse(text: "<ui:Label>\n   Score\n</ui:Label><ui:VisualElement>lost</ui:VisualElement>");

            Assert.AreEqual(expected: "Score", actual: document.Root.Children[index: 0].GetAttribute(name: "text"));
            Assert.AreEqual(expected: 2,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlTextContent));
            Assert.AreEqual(expected: RuntimeUiDiagnosticSeverity.Info,
                actual: document.Diagnostics[index: 0].Severity);
            Assert.AreEqual(expected: RuntimeUiDiagnosticSeverity.Warning,
                actual: document.Diagnostics[index: 1].Severity);
        }

        [Test]
        public void Parse_StyleAttribute_BecomesDeclarations_AndUnsupportedOnesAreReported()
        {
            UxmlDocument document =
                UxmlParser.Parse(text: "<ui:Label style=\"width: 10px; cursor: link; color: red\"/>");

            UxmlNode label = document.Root.Children[index: 0];
            Assert.AreEqual(expected: 2, actual: label.InlineStyle.Count);
            Assert.AreEqual(expected: "width", actual: label.InlineStyle[index: 0].Property);
            Assert.AreEqual(expected: 1, actual: document.Diagnostics.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedProperty,
                actual: document.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: RuntimeUiSource.InlineStyle, actual: document.Diagnostics[index: 0].Source);
        }

        [Test]
        public void Parse_StyleReference_IsReportedAsIgnored()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:UXML><Style src=\"hud.uss\"/><ui:Label/></ui:UXML>");

            Assert.AreEqual(expected: 1, actual: document.Root.Children.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UxmlStyleReferenceIgnored,
                actual: document.Diagnostics[index: 0].Code);
        }

        [Test]
        public void Parse_TemplateInstance_ExpandsWithAttributeOverrides()
        {
            UxmlTemplateRegistry registry = new();
            registry.Register(name: "Slot",
                uxmlText:
                "<ui:UXML><ui:VisualElement class=\"slot\"><ui:Label name=\"count\" text=\"0\"/></ui:VisualElement></ui:UXML>");
            const string uxml =
                "<ui:UXML>\n" +
                "  <ui:Template name=\"SlotTemplate\" src=\"UI/Slot.uxml\"/>\n" +
                "  <ui:Instance template=\"SlotTemplate\" name=\"slot1\" class=\"first\">\n" +
                "    <ui:AttributeOverrides element-name=\"count\" text=\"5\"/>\n" +
                "  </ui:Instance>\n" +
                "  <ui:Instance template=\"SlotTemplate\" name=\"slot2\"/>\n" +
                "</ui:UXML>";

            UxmlDocument document =
                UxmlParser.Parse(text: uxml, options: new UxmlParseOptions { TemplateResolver = registry });

            Assert.AreEqual(expected: 0, actual: document.Diagnostics.Count,
                message: string.Join(separator: "\n", values: document.Diagnostics));
            UxmlNode first = document.Root.Children[index: 0];
            Assert.AreEqual(expected: RuntimeUiElementKind.TemplateContainer, actual: first.Kind);
            Assert.AreEqual(expected: "slot1", actual: first.Name);
            CollectionAssert.Contains(collection: first.Classes, actual: "first");
            Assert.AreEqual(expected: "5",
                actual: first.Children[index: 0].Children[index: 0].GetAttribute(name: "text"));
            Assert.AreEqual(expected: "0",
                actual: document.Root.Children[index: 1].Children[index: 0].Children[index: 0]
                    .GetAttribute(name: "text"),
                message: "Overrides apply to their own instance only.");
            Assert.AreEqual(expected: 6, actual: document.ElementCount,
                message: "Two containers with two elements each, counted once.");
        }

        [Test]
        public void Parse_MissingTemplate_IsReported()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Instance template=\"Nope\"/>",
                options: new UxmlParseOptions { TemplateResolver = new UxmlTemplateRegistry() });

            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlTemplateNotFound));
        }

        [Test]
        public void Parse_RecursiveTemplate_IsReportedInsteadOfLoopingForever()
        {
            UxmlTemplateRegistry registry = new();
            registry.Register(name: "Loop", uxmlText: "<ui:Instance template=\"Loop\"/>");

            UxmlDocument document = UxmlParser.Parse(text: "<ui:Instance template=\"Loop\"/>",
                options: new UxmlParseOptions { TemplateResolver = registry });

            Assert.GreaterOrEqual(
                arg1: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlTemplateRecursion), arg2: 1);
        }

        [Test]
        public void Parse_ListViewItemTemplate_IsResolved()
        {
            UxmlTemplateRegistry registry = new();
            registry.Register(name: "Row", uxmlText: "<ui:Label class=\"row\"/>");

            UxmlDocument document = UxmlParser.Parse(
                text: "<ui:ListView item-template=\"Row\" fixed-item-height=\"24\"/>",
                options: new UxmlParseOptions { TemplateResolver = registry });

            UxmlNode list = document.Root.Children[index: 0];
            Assert.IsNotNull(anObject: list.ItemTemplate);
            Assert.AreEqual(expected: RuntimeUiElementKind.Label, actual: list.ItemTemplate.Children[index: 0].Kind);
        }

        [Test]
        public void Parse_MoreElementsThanTheLimit_StopsAndReportsOnce()
        {
            System.Text.StringBuilder builder = new();
            for (int i = 0; i < 50; i++) builder.Append(value: "<ui:Label/>");

            UxmlDocument document = UxmlParser.Parse(text: builder.ToString(),
                options: new UxmlParseOptions { Limits = new RuntimeUiParseLimits { MaxElements = 10 } });

            Assert.AreEqual(expected: 10, actual: document.Root.Children.Count);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlLimitExceeded));
        }

        [Test]
        public void Parse_DeeperThanTheLimit_StopsDescendingAndReportsOnce()
        {
            System.Text.StringBuilder builder = new();
            for (int i = 0; i < 20; i++) builder.Append(value: "<ui:VisualElement>");

            UxmlDocument document = UxmlParser.Parse(text: builder.ToString(),
                options: new UxmlParseOptions { Limits = new RuntimeUiParseLimits { MaxDepth = 5 } });

            Assert.AreEqual(expected: 5, actual: document.ElementCount);
            Assert.AreEqual(expected: 1,
                actual: CountOf(document: document, code: RuntimeUiDiagnosticCodes.UxmlLimitExceeded));
        }

        [Test]
        public void Parse_NumericEntities_AreDecoded()
        {
            UxmlDocument document = UxmlParser.Parse(text: "<ui:Label text=\"&#65;&#x42;&lt;\"/>");

            Assert.AreEqual(expected: "AB<", actual: document.Root.Children[index: 0].GetAttribute(name: "text"));
        }

        [Test]
        public void Parse_TwoHundredElementFixture_HasTwoHundredElements()
        {
            UxmlDocument document = UxmlParser.Parse(text: RuntimeUiFixtureTexts.TwoHundredElementUxml());

            Assert.AreEqual(expected: 200, actual: document.ElementCount);
            Assert.AreEqual(expected: 0, actual: document.Diagnostics.Count,
                message: string.Join(separator: "\n", values: document.Diagnostics));
        }

        private static int CountOf(UxmlDocument document, string code)
        {
            int count = 0;
            IReadOnlyList<RuntimeUiDiagnostic> diagnostics = document.Diagnostics;
            for (int i = 0; i < diagnostics.Count; i++)
                if (diagnostics[index: i].Code == code)
                    count++;

            return count;
        }
    }
}
