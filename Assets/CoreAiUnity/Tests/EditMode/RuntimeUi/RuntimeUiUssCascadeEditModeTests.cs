using System.Collections.Generic;
using System.Diagnostics;
using CoreAI.RuntimeUi;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// The engine-free cascade: selector matching, specificity and order, theme-versus-screen tiers,
    /// inline and API layers, interaction states, custom properties and <c>var()</c>, and the reports it
    /// raises once per broken declaration. Runs in Unity EditMode and in the portable suite.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiUssCascadeEditModeTests
    {
        [Test]
        public void HigherSpecificity_Wins_RegardlessOfSourceOrder()
        {
            FakeCascade cascade = Cascade(uss: "#ok { width: 30px; } .btn { width: 20px; } Button { width: 10px; }");
            FakeUssElement button = new(typeName: "Button", name: "ok", "btn");

            UssResolvedStyle style = cascade.Resolve(element: button);

            Assert.AreEqual(expected: 30f, actual: style.Get(id: UssPropertyId.Width).A);
        }

        [Test]
        public void EqualSpecificity_LaterRuleWins()
        {
            FakeCascade cascade = Cascade(uss: ".a { color: red; } .b { color: blue; }");

            UssResolvedStyle style =
                cascade.Resolve(element: new FakeUssElement(typeName: "Label", name: null, "a", "b"));

            Assert.AreEqual(expected: 1f, actual: style.Get(id: UssPropertyId.Color).C,
                message: "Blue comes later, so blue wins.");
        }

        [Test]
        public void ThemeSheet_LosesToTheScreenSheet_EvenWithHigherSpecificity()
        {
            FakeCascade cascade = new();
            cascade.Sheets.Add(item: UssStyleSheet.Parse(text: "#title.big { font-size: 40px; }"));
            cascade.Sheets.Add(item: UssStyleSheet.Parse(text: "Label { font-size: 12px; }"));
            cascade.DefaultSheetCount = 1;

            UssResolvedStyle style =
                cascade.Resolve(element: new FakeUssElement(typeName: "Label", name: "title", "big"));

            Assert.AreEqual(expected: 12f, actual: style.Get(id: UssPropertyId.FontSize).A);
        }

        [Test]
        public void InlineStyle_BeatsRules_AndApiOverrides_BeatInlineStyle()
        {
            FakeCascade cascade = Cascade(uss: "#a { width: 10px; height: 10px; opacity: 0.1; }");
            UssDeclaration[] inline = UssParser.ParseInlineDeclarations(text: "width: 20px; height: 20px", baseLine: 1,
                source: RuntimeUiSource.InlineStyle, diagnostics: null);
            UssDeclaration[] overrides =
                { UssDeclaration.FromValue(id: UssPropertyId.Height, value: UssValue.FromLength(value: 30f)) };

            UssResolvedStyle style = cascade.Resolve(element: new FakeUssElement(typeName: "VisualElement", name: "a"),
                overrides: overrides, inline: inline);

            Assert.AreEqual(expected: 20f, actual: style.Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 30f, actual: style.Get(id: UssPropertyId.Height).A);
            Assert.AreEqual(expected: 0.1f, actual: style.Get(id: UssPropertyId.Opacity).A, delta: 1e-6f);
        }

        [Test]
        public void DescendantAndChildCombinators_MatchLikeUiToolkit()
        {
            FakeCascade cascade = Cascade(uss: ".bar > .icon { width: 1px; } .bar .count { width: 2px; }");
            FakeUssElement bar = new(typeName: "VisualElement", name: null, "bar");
            FakeUssElement slot = bar.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "slot"));
            FakeUssElement directIcon =
                bar.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "icon"));
            FakeUssElement nestedIcon =
                slot.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "icon"));
            FakeUssElement nestedCount = slot.Add(child: new FakeUssElement(typeName: "Label", name: null, "count"));

            Assert.AreEqual(expected: 1f, actual: cascade.Resolve(element: directIcon).Get(id: UssPropertyId.Width).A);
            Assert.IsFalse(condition: cascade.Resolve(element: nestedIcon).IsSet(id: UssPropertyId.Width),
                message: "'>' only matches the parent.");
            Assert.AreEqual(expected: 2f, actual: cascade.Resolve(element: nestedCount).Get(id: UssPropertyId.Width).A);
        }

        [Test]
        public void HoverRule_AppliesOnlyWhileTheStateIsSet()
        {
            FakeCascade cascade = Cascade(uss: ".slot { opacity: 0.5; } .slot:hover { opacity: 1; }");
            FakeUssElement slot = new(typeName: "VisualElement", name: null, "slot");

            Assert.AreEqual(expected: 0.5f, actual: cascade.Resolve(element: slot).Get(id: UssPropertyId.Opacity).A);
            slot.PseudoStates = UssPseudoState.Hover;
            Assert.AreEqual(expected: 1f, actual: cascade.Resolve(element: slot).Get(id: UssPropertyId.Opacity).A);
        }

        [Test]
        public void StateOnAnAncestor_RestylesTheDescendant()
        {
            FakeCascade cascade = Cascade(uss: ".slot:hover > .icon { scale: 1.2; }");
            FakeUssElement slot = new(typeName: "VisualElement", name: null, "slot");
            FakeUssElement icon = slot.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "icon"));

            Assert.IsFalse(condition: cascade.Resolve(element: icon).IsSet(id: UssPropertyId.Scale));
            slot.PseudoStates = UssPseudoState.Hover;
            Assert.AreEqual(expected: 1.2f, actual: cascade.Resolve(element: icon).Get(id: UssPropertyId.Scale).A,
                delta: 1e-6f);
        }

        [Test]
        public void ActiveFocusDisabledChecked_AndTheirNegations_Match()
        {
            FakeCascade cascade = Cascade(
                uss: "Button:active { width: 1px; } TextField:focus { width: 2px; } .x:disabled { width: 3px; } " +
                     "Toggle:checked { width: 4px; } .y:enabled { height: 5px; } .z:inactive { height: 6px; }");

            Assert.AreEqual(expected: 1f,
                actual: cascade.Resolve(element: WithState(type: "Button", state: UssPseudoState.Active))
                    .Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 2f,
                actual: cascade.Resolve(element: WithState(type: "TextField", state: UssPseudoState.Focus))
                    .Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 3f, actual: cascade
                .Resolve(element: WithState(type: "VisualElement", state: UssPseudoState.Disabled, "x"))
                .Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 4f,
                actual: cascade.Resolve(element: WithState(type: "Toggle", state: UssPseudoState.Checked))
                    .Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 5f, actual: cascade
                .Resolve(element: WithState(type: "VisualElement", state: UssPseudoState.None, "y"))
                .Get(id: UssPropertyId.Height).A);
            Assert.IsFalse(condition: cascade
                .Resolve(element: WithState(type: "VisualElement", state: UssPseudoState.Disabled, "y"))
                .IsSet(id: UssPropertyId.Height));
            Assert.AreEqual(expected: 6f, actual: cascade
                .Resolve(element: WithState(type: "VisualElement", state: UssPseudoState.None, "z"))
                .Get(id: UssPropertyId.Height).A);
        }

        [Test]
        public void TrackedStates_AreOnlyThoseSomeCompoundCanTest()
        {
            UssStyleSheet sheet =
                UssStyleSheet.Parse(text: ".slot:hover > .icon { width: 1px; } Button:active { width: 2px; }");

            Assert.AreEqual(expected: UssPseudoState.Hover,
                actual: sheet.TrackedStatesFor(element: new FakeUssElement(typeName: "VisualElement", name: null,
                    "slot")));
            Assert.AreEqual(expected: UssPseudoState.Active,
                actual: sheet.TrackedStatesFor(element: new FakeUssElement(typeName: "Button")));
            Assert.AreEqual(expected: UssPseudoState.None,
                actual: sheet.TrackedStatesFor(element: new FakeUssElement(typeName: "Label")));
        }

        [Test]
        public void Root_MatchesTheScreenRootOnly()
        {
            FakeCascade cascade = Cascade(uss: ":root { opacity: 0.7; }");
            FakeUssElement root = new(typeName: "VisualElement") { PseudoStates = UssPseudoState.Root };
            FakeUssElement child = root.Add(child: new FakeUssElement(typeName: "VisualElement"));

            Assert.AreEqual(expected: 0.7f, actual: cascade.Resolve(element: root).Get(id: UssPropertyId.Opacity).A,
                delta: 1e-6f);
            Assert.IsFalse(condition: cascade.Resolve(element: child).IsSet(id: UssPropertyId.Opacity));
        }

        [Test]
        public void Var_ResolvesFromAnAncestorsCustomProperty()
        {
            FakeCascade cascade = Cascade(uss: ".panel { --accent: #ff0000; } .label { color: var(--accent); }");
            FakeUssElement panel = new(typeName: "VisualElement", name: null, "panel");
            FakeUssElement label = panel.Add(child: new FakeUssElement(typeName: "Label", name: null, "label"));

            UssResolvedStyle style = cascade.Resolve(element: label);

            Assert.AreEqual(expected: 1f, actual: style.Get(id: UssPropertyId.Color).A);
            Assert.AreEqual(expected: 0, actual: cascade.Diagnostics.Count,
                message: string.Join(separator: "\n", values: cascade.Diagnostics.Items));
        }

        [Test]
        public void Var_FallbackIsUsedWhenTheCustomPropertyIsUndefined()
        {
            FakeCascade cascade = Cascade(uss: ".a { width: var(--missing, 12px); }");

            Assert.AreEqual(expected: 12f,
                actual: cascade.Resolve(element: new FakeUssElement(typeName: "VisualElement", name: null, "a"))
                    .Get(id: UssPropertyId.Width).A);
            Assert.AreEqual(expected: 0, actual: cascade.Diagnostics.Count);
        }

        [Test]
        public void Var_Unresolved_ReportsOnceAcrossManyElements_AndLeavesThePropertyUnset()
        {
            FakeCascade cascade = Cascade(uss: ".a {\n  width: var(--missing);\n}");
            FakeUssElement root = new(typeName: "VisualElement");
            for (int i = 0; i < 10; i++)
                root.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "a"));

            cascade.ResolveTree(root: root);

            Assert.AreEqual(expected: 1,
                actual: cascade.Diagnostics.CountOf(code: RuntimeUiDiagnosticCodes.UssUnresolvedVar));
            Assert.AreEqual(expected: 2, actual: cascade.Diagnostics.Items[index: 0].Line);
            Assert.IsFalse(condition: cascade.Resolve(element: root.Children[index: 0]).IsSet(id: UssPropertyId.Width));
        }

        [Test]
        public void Var_DefinedTwin_ReportsNothing()
        {
            FakeCascade cascade = Cascade(uss: ":root { --size: 8px; }\n.a {\n  width: var(--size);\n}");
            FakeUssElement root = new(typeName: "VisualElement") { PseudoStates = UssPseudoState.Root };
            FakeUssElement child = root.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "a"));

            cascade.ResolveTree(root: root);

            Assert.AreEqual(expected: 0, actual: cascade.Diagnostics.Count,
                message: string.Join(separator: "\n", values: cascade.Diagnostics.Items));
            Assert.AreEqual(expected: 8f, actual: cascade.Resolve(element: child).Get(id: UssPropertyId.Width).A);
        }

        [Test]
        public void Var_Cycle_IsReported()
        {
            FakeCascade cascade = Cascade(uss: ".a { --x: var(--y); --y: var(--x); width: var(--x); }");

            cascade.Resolve(element: new FakeUssElement(typeName: "VisualElement", name: null, "a"));

            Assert.GreaterOrEqual(arg1: cascade.Diagnostics.CountOf(code: RuntimeUiDiagnosticCodes.UssVarCycle),
                arg2: 1,
                message: string.Join(separator: "\n", values: cascade.Diagnostics.Items));
        }

        [Test]
        public void Var_InsideAShorthand_ResolvesPerScope()
        {
            FakeCascade cascade = Cascade(
                uss: ".small { --pad: 2px; } .big { --pad: 9px; } .box { padding: var(--pad) 1px; }");
            FakeUssElement small = new(typeName: "VisualElement", name: null, "small");
            FakeUssElement big = new(typeName: "VisualElement", name: null, "big");
            FakeUssElement first = small.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "box"));
            FakeUssElement second = big.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "box"));

            Assert.AreEqual(expected: 2f, actual: cascade.Resolve(element: first).Get(id: UssPropertyId.PaddingTop).A);
            Assert.AreEqual(expected: 9f, actual: cascade.Resolve(element: second).Get(id: UssPropertyId.PaddingTop).A);
            Assert.AreEqual(expected: 1f,
                actual: cascade.Resolve(element: second).Get(id: UssPropertyId.PaddingLeft).A);
        }

        [Test]
        public void Var_SubstitutedValueThatIsInvalid_IsReportedAsAnInvalidValue()
        {
            FakeCascade cascade = Cascade(uss: ":root { --w: tall; } .a { width: var(--w); }");
            FakeUssElement root = new(typeName: "VisualElement") { PseudoStates = UssPseudoState.Root };
            root.Add(child: new FakeUssElement(typeName: "VisualElement", name: null, "a"));

            cascade.ResolveTree(root: root);

            Assert.AreEqual(expected: 1,
                actual: cascade.Diagnostics.CountOf(code: RuntimeUiDiagnosticCodes.UssInvalidValue));
        }

        [Test]
        public void ThemeTokens_ReachEveryRoot_AndAScreenDeclarationShadowsThem()
        {
            RuntimeUiTheme theme = new(baseUss: string.Empty,
                tokens: new Dictionary<string, string> { { "--accent", "rgb(0, 0, 255)" } });
            FakeCascade plain = Cascade(uss: ".a { color: var(--accent); }");
            plain.RootScope = theme.Scope;
            FakeCascade shadowing = Cascade(uss: ":root { --accent: rgb(255, 0, 0); } .a { color: var(--accent); }");
            shadowing.RootScope = theme.Scope;

            FakeUssElement plainRoot = new(typeName: "VisualElement") { PseudoStates = UssPseudoState.Root };
            FakeUssElement plainLabel = plainRoot.Add(child: new FakeUssElement(typeName: "Label", name: null, "a"));
            FakeUssElement shadowRoot = new(typeName: "VisualElement") { PseudoStates = UssPseudoState.Root };
            FakeUssElement shadowLabel = shadowRoot.Add(child: new FakeUssElement(typeName: "Label", name: null, "a"));

            Assert.AreEqual(expected: 1f, actual: plain.Resolve(element: plainLabel).Get(id: UssPropertyId.Color).C,
                message: "The theme token applies.");
            Assert.AreEqual(expected: 1f,
                actual: shadowing.Resolve(element: shadowLabel).Get(id: UssPropertyId.Color).A,
                message: "The screen's own value wins.");
        }

        [Test]
        public void Theme_SetToken_RaisesChangedAndRebuildsTheScope()
        {
            RuntimeUiTheme theme = new();
            int changes = 0;
            theme.Changed += _ => changes++;
            UssCustomProperties before = theme.Scope;

            Assert.IsTrue(condition: theme.SetToken(name: "--cai-color-accent", value: "rgb(1, 2, 3)"));
            Assert.IsTrue(condition: theme.SetToken(name: "--cai-color-accent", value: "rgb(1, 2, 3)"),
                message: "Setting the same value is a no-op.");
            Assert.IsFalse(condition: theme.SetToken(name: "accent", value: "red"),
                message: "Token names start with --.");

            Assert.AreEqual(expected: 1, actual: changes);
            Assert.AreNotSame(expected: before, actual: theme.Scope);
            Assert.IsTrue(condition: theme.Scope.TryGet(name: "--cai-color-accent", value: out string value));
            Assert.AreEqual(expected: "rgb(1, 2, 3)", actual: value);
        }

        [Test]
        public void DefaultTheme_ParsesWithoutReports_AndItsClassesResolveAgainstItsTokens()
        {
            RuntimeUiTheme theme = new();
            FakeCascade cascade = new();
            cascade.Sheets.Add(item: theme.BaseSheet);
            cascade.DefaultSheetCount = 1;
            cascade.RootScope = theme.Scope;

            UssResolvedStyle style =
                cascade.Resolve(element: new FakeUssElement(typeName: "Button", name: null, "cai-btn",
                    "cai-btn-primary"));

            Assert.AreEqual(expected: 0, actual: theme.BaseSheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: theme.BaseSheet.Diagnostics));
            Assert.IsTrue(condition: style.IsSet(id: UssPropertyId.BackgroundColor));
            Assert.AreEqual(expected: 4f, actual: style.Get(id: UssPropertyId.PaddingTop).A);
            Assert.AreEqual(expected: 0, actual: cascade.Diagnostics.Count,
                message: string.Join(separator: "\n", values: cascade.Diagnostics.Items));
        }

        [Test]
        public void TwoHundredElementScreen_ParsesAndCascades_WithinTheBuildBudget()
        {
            string uxml = RuntimeUiFixtureTexts.TwoHundredElementUxml();
            RuntimeUiTheme theme = new();
            Run(uxml: uxml, theme: theme);
            Run(uxml: uxml, theme: theme);

            double[] samples = new double[9];
            for (int i = 0; i < samples.Length; i++)
            {
                Stopwatch watch = Stopwatch.StartNew();
                int styled = Run(uxml: uxml, theme: theme);
                watch.Stop();
                samples[i] = watch.Elapsed.TotalMilliseconds;
                Assert.AreEqual(expected: 201, actual: styled, message: "200 elements plus the screen root.");
            }

            System.Array.Sort(array: samples);
            double median = samples[samples.Length / 2];
            TestContext.WriteLine(value: "Runtime UI engine-free parse + cascade of a 200-element screen: median " +
                                         median.ToString(format: "0.000") + " ms (min " +
                                         samples[0].ToString(format: "0.000") + ", max " +
                                         samples[samples.Length - 1].ToString(format: "0.000") + ")");
            Assert.Less(arg1: median, arg2: 10.0,
                message: "The engine-free half alone must leave room in the 10 ms build budget.");
        }

        private static int Run(string uxml, RuntimeUiTheme theme)
        {
            UxmlDocument document = UxmlParser.Parse(text: uxml);
            UssStyleSheet sheet = UssStyleSheet.Parse(text: RuntimeUiFixtureTexts.HotbarUss);
            FakeCascade cascade = new();
            cascade.Sheets.Add(item: theme.BaseSheet);
            cascade.Sheets.Add(item: sheet);
            cascade.DefaultSheetCount = 1;
            cascade.RootScope = theme.Scope;
            FakeUssElement root = FakeUssElement.FromNode(node: document.Root, isRoot: true);
            int styled = cascade.ResolveTree(root: root);
            Assert.AreEqual(expected: 0, actual: cascade.Diagnostics.Count,
                message: string.Join(separator: "\n", values: cascade.Diagnostics.Items));
            return styled;
        }

        private static FakeCascade Cascade(string uss)
        {
            FakeCascade cascade = new();
            UssStyleSheet sheet = UssStyleSheet.Parse(text: uss);
            Assert.AreEqual(expected: 0, actual: sheet.Diagnostics.Count,
                message: string.Join(separator: "\n", values: sheet.Diagnostics));
            cascade.Sheets.Add(item: sheet);
            return cascade;
        }

        private static FakeUssElement WithState(string type, UssPseudoState state, params string[] classes)
        {
            return new FakeUssElement(typeName: type, name: null, classes: classes) { PseudoStates = state };
        }
    }
}
