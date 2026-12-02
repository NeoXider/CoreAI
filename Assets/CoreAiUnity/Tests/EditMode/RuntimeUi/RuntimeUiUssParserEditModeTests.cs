using CoreAI.RuntimeUi;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The engine-free USS subset parser: value grammar, shorthands, selectors and specificity, and the
    /// rule that nothing is dropped without a report naming its line. Runs in Unity EditMode and in the
    /// portable suite.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiUssParserEditModeTests
    {
        [Test]
        public void Parse_SupportedSheet_ProducesRulesAndNoReports()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: RuntimeUiFixtureTexts.HotbarUss);

            Assert.AreEqual(expected: 0, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
            Assert.AreEqual(expected: 11, actual: sheet.Rules.Count);
        }

        [Test]
        public void Parse_UnsupportedProperty_ReportsOnceWithItsLine_AndTheRestOfTheRuleApplies()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a {\n  width: 10px;\n  cursor: link;\n  color: red;\n}");

            Assert.AreEqual(expected: 1, actual: sheet.Diagnostics.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedProperty,
                actual: sheet.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: 3, actual: sheet.Diagnostics[index: 0].Line);
            Assert.AreEqual(expected: 2, actual: sheet.Rules[index: 0].Declarations.Count);
        }

        [Test]
        public void Parse_SupportedTwinOfTheUnsupportedProperty_ReportsNothing()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a {\n  width: 10px;\n  opacity: 0.5;\n  color: red;\n}");

            Assert.AreEqual(expected: 0, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
            Assert.AreEqual(expected: 3, actual: sheet.Rules[index: 0].Declarations.Count);
        }

        [Test]
        public void Parse_NotAProperty_IsReported()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a { colour: red; }");

            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedProperty,
                actual: sheet.Diagnostics[index: 0].Code);
            StringAssert.Contains(expected: "not a USS property", actual: sheet.Diagnostics[index: 0].Message);
        }

        [TestCase(arg: "width: 10em")]
        [TestCase(arg: "width: -4px")]
        [TestCase(arg: "display: grid")]
        [TestCase(arg: "color: rgb(1, 2)")]
        [TestCase(arg: "opacity: half")]
        [TestCase(arg: "transition-timing-function: bouncy")]
        public void Parse_InvalidValue_IsReportedAndDropped(string declaration)
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a { " + declaration + "; }");

            Assert.AreEqual(expected: 1, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssInvalidValue,
                actual: sheet.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: 0, actual: sheet.Rules[index: 0].Declarations.Count);
        }

        [Test]
        public void Parse_UnsupportedSelectorInAGroup_DropsOnlyThatSelector()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a, .b + .c, .d:first-child, .e[x] { color: red; }");

            Assert.AreEqual(expected: 1, actual: sheet.Rules.Count);
            Assert.AreEqual(expected: 1, actual: sheet.Rules[index: 0].Selectors.Count);
            Assert.AreEqual(expected: ".a", actual: sheet.Rules[index: 0].Selectors[index: 0].Text);
            Assert.AreEqual(expected: 3, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
            for (int i = 0; i < sheet.Diagnostics.Count; i++)
                Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedSelector,
                    actual: sheet.Diagnostics[index: i].Code);
        }

        [Test]
        public void Parse_AtRules_AreReportedAndSkipped()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(
                text: "@import url(\"theme.uss\");\n@media screen { .a { color: red; } }\n.b { color: blue; }");

            Assert.AreEqual(expected: 1, actual: sheet.Rules.Count);
            Assert.AreEqual(expected: ".b", actual: sheet.Rules[index: 0].Selectors[index: 0].Text);
            Assert.AreEqual(expected: 2, actual: sheet.Diagnostics.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedAtRule,
                actual: sheet.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: 1, actual: sheet.Diagnostics[index: 0].Line);
            Assert.AreEqual(expected: 2, actual: sheet.Diagnostics[index: 1].Line);
        }

        [Test]
        public void Parse_Important_IsReportedAndTheValueStillApplies()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a { color: red !important; }");

            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssUnsupportedImportant,
                actual: sheet.Diagnostics[index: 0].Code);
            Assert.AreEqual(expected: "red", actual: sheet.Rules[index: 0].Declarations[index: 0].RawValue);
        }

        [Test]
        public void Parse_MissingBrace_RecoversAtTheNextRule()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a color: red; }\n.b { color: blue; }");

            Assert.AreEqual(expected: 1, actual: sheet.Rules.Count);
            Assert.AreEqual(expected: ".b", actual: sheet.Rules[index: 0].Selectors[index: 0].Text);
            Assert.GreaterOrEqual(arg1: sheet.Diagnostics.Count, arg2: 1);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssSyntax, actual: sheet.Diagnostics[index: 0].Code);
        }

        [Test]
        public void Parse_UnterminatedComment_IsReported()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a { color: red; } /* never closed");

            Assert.AreEqual(expected: 1, actual: sheet.Rules.Count);
            Assert.AreEqual(expected: RuntimeUiDiagnosticCodes.UssSyntax, actual: sheet.Diagnostics[index: 0].Code);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "{{{{")]
        [TestCase(arg: "}}}}")]
        [TestCase(arg: ".a { color: ")]
        [TestCase(arg: ".a { color: var(--x; }")]
        [TestCase(arg: "@media { ")]
        [TestCase(arg: "::::: { :;:;: }")]
        [TestCase(arg: ".a { b { c { d: e } } }")]
        [TestCase(arg: "\"unterminated { color: red }")]
        public void Parse_MalformedSheet_NeverThrows(string uss)
        {
            UssStyleSheet sheet = null;

            Assert.DoesNotThrow(() => sheet = UssStyleSheet.Parse(text: uss));

            Assert.IsNotNull(anObject: sheet);
        }

        [Test]
        public void Parse_CommentsAndStrings_DoNotBreakLineNumbers()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: "/* a\nmultiline\ncomment */\n.a {\n  bogus: 1;\n}");

            Assert.AreEqual(expected: 5, actual: sheet.Diagnostics[index: 0].Line);
        }

        [TestCase(arg1: "#a", arg2: 100)]
        [TestCase(arg1: ".b.c", arg2: 20)]
        [TestCase(arg1: "Button", arg2: 1)]
        [TestCase(arg1: "Button.c:hover", arg2: 21)]
        [TestCase(arg1: "*", arg2: 0)]
        [TestCase(arg1: "#hud > .slot .icon", arg2: 120)]
        public void Selector_Specificity_UsesUiToolkitWeights(string text, int expected)
        {
            Assert.IsTrue(
                condition: UssComplexSelector.TryParse(text: text, line: 1, column: 1,
                    selector: out UssComplexSelector selector, error: out string error),
                message: error);

            Assert.AreEqual(expected: expected, actual: selector.Specificity);
        }

        [TestCase(arg1: "#hotbar > .slot:hover", arg2: 2)]
        [TestCase(arg1: "VisualElement .a.b", arg2: 2)]
        [TestCase(arg1: "*:root", arg2: 1)]
        public void Selector_Parse_SplitsCompounds(string text, int compounds)
        {
            Assert.IsTrue(
                condition: UssComplexSelector.TryParse(text: text, line: 1, column: 1,
                    selector: out UssComplexSelector selector, error: out string error),
                message: error);

            Assert.AreEqual(expected: compounds, actual: selector.Compounds.Length);
        }

        [Test]
        public void Shorthand_Margin_ExpandsTopRightBottomLeft()
        {
            UssValue[] values = Expand(shorthand: "margin", text: "1px 2px 3px");

            Assert.AreEqual(expected: 1f, actual: values[0].A);
            Assert.AreEqual(expected: 2f, actual: values[1].A);
            Assert.AreEqual(expected: 3f, actual: values[2].A);
            Assert.AreEqual(expected: 2f, actual: values[3].A);
        }

        [Test]
        public void Shorthand_FlexOne_IsGrowOneShrinkOneBasisZeroPercent()
        {
            UssValue[] values = Expand(shorthand: "flex", text: "1");

            Assert.AreEqual(expected: 1f, actual: values[0].A);
            Assert.AreEqual(expected: 1f, actual: values[1].A);
            Assert.AreEqual(expected: UssValueType.Length, actual: values[2].Type);
            Assert.AreEqual(expected: UssUnit.Percent, actual: values[2].UnitA);
            Assert.AreEqual(expected: 0f, actual: values[2].A);
        }

        [Test]
        public void Shorthand_Transition_SplitsIntoFourLists()
        {
            UssValue[] values = Expand(shorthand: "transition", text: "opacity 0.3s ease-in, scale 200ms linear 0.1s");

            Assert.AreEqual(expected: 2, actual: values[0].ListItems.Length);
            Assert.AreEqual(expected: "opacity", actual: values[0].ListItems[0].Keyword);
            Assert.AreEqual(expected: 0.2f, actual: values[1].ListItems[1].A, delta: 1e-5f);
            Assert.AreEqual(expected: "linear", actual: values[2].ListItems[1].Keyword);
            Assert.AreEqual(expected: 0.1f, actual: values[3].ListItems[1].A, delta: 1e-5f);
        }

        [Test]
        public void Shorthand_BorderRadius_FourCorners()
        {
            UssValue[] values = Expand(shorthand: "border-radius", text: "1px 2px 3px 4px");

            Assert.AreEqual(expected: 4f, actual: values[3].A);
        }

        [TestCase("#fff", 1f, 1f, 1f, 1f)]
        [TestCase("#ff000080", 1f, 0f, 0f, 0.50196f)]
        [TestCase("rgba(255, 0, 0, 0.5)", 1f, 0f, 0f, 0.5f)]
        [TestCase("rgb(0 255 0)", 0f, 1f, 0f, 1f)]
        [TestCase("gold", 1f, 0.84314f, 0f, 1f)]
        [TestCase("transparent", 0f, 0f, 0f, 0f)]
        public void Value_Colors_Parse(string text, float r, float g, float b, float a)
        {
            Assert.IsTrue(condition: UssValueParser.TryParseColor(text: text, value: out UssValue value));

            Assert.AreEqual(expected: r, actual: value.A, delta: 1e-4f);
            Assert.AreEqual(expected: g, actual: value.B, delta: 1e-4f);
            Assert.AreEqual(expected: b, actual: value.C, delta: 1e-4f);
            Assert.AreEqual(expected: a, actual: value.D, delta: 1e-4f);
        }

        [TestCase("width", "10", 10f, UssUnit.Pixel)]
        [TestCase("width", "10px", 10f, UssUnit.Pixel)]
        [TestCase("width", "50%", 50f, UssUnit.Percent)]
        [TestCase("left", "-4px", -4f, UssUnit.Pixel)]
        public void Value_Lengths_Parse(string property, string text, float expected, UssUnit unit)
        {
            Assert.IsTrue(condition: UssPropertyCatalog.TryGetLonghand(name: property, spec: out UssPropertySpec spec));
            Assert.IsTrue(
                condition: UssValueParser.TryParseLonghand(spec: spec, text: text, value: out UssValue value,
                    error: out string error), message: error);

            Assert.AreEqual(expected: expected, actual: value.A);
            Assert.AreEqual(expected: unit, actual: value.UnitA);
        }

        [Test]
        public void Value_Initial_IsAcceptedForAnyProperty()
        {
            UssStyleSheet sheet = UssStyleSheet.Parse(text: ".a { width: initial; color: initial; margin: initial; }");

            Assert.AreEqual(expected: 0, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
        }

        [Test]
        public void InlineDeclarations_ReportWithTheirLineInsideTheDocument()
        {
            RuntimeUiDiagnosticList diagnostics = new();

            UssDeclaration[] declarations = UssParser.ParseInlineDeclarations(text: "width: 4px;\nbogus: 1",
                baseLine: 7,
                source: RuntimeUiSource.InlineStyle, diagnostics: diagnostics);

            Assert.AreEqual(expected: 1, actual: declarations.Length);
            Assert.AreEqual(expected: 8, actual: diagnostics.Items[index: 0].Line);
        }

        private static UssValue[] Expand(string shorthand, string text)
        {
            Assert.IsTrue(
                condition: UssPropertyCatalog.TryGetShorthand(name: shorthand, spec: out UssShorthandSpec spec));
            UssValue[] values = new UssValue[spec.Longhands.Length];
            Assert.IsTrue(
                condition: UssValueParser.TryExpandShorthand(spec: spec, text: text, output: values,
                    error: out string error), message: error);
            return values;
        }
    }
}
