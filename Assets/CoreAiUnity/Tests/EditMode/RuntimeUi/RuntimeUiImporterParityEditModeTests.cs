using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CoreAI.RuntimeUi;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode.RuntimeUi
{
    /// <summary>
    /// Parity of the runtime interpreter with the editor importer: the same UXML and USS text is
    /// imported as real assets and also interpreted at runtime, both trees are laid out in the same
    /// panel, and every supported property must resolve to the same value on every named element.
    /// This is what pins the interpreter's selector matching, specificity, <c>var()</c>, shorthands and
    /// value conversion to UI Toolkit's own behaviour.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeUiImporterParityEditModeTests
    {
        private const string Folder = "Assets/__CoreAiRuntimeUiParity";

        private const string ParityUxml =
            "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
            "  <ui:VisualElement name=\"panel\" class=\"panel themed\">\n" +
            "    <ui:Label name=\"title\" class=\"title\" text=\"Inventory\"/>\n" +
            "    <ui:VisualElement name=\"row\" class=\"row\">\n" +
            "      <ui:Button name=\"slot-a\" class=\"slot\" text=\"A\"/>\n" +
            "      <ui:Button name=\"slot-b\" class=\"slot selected\" text=\"B\"/>\n" +
            "      <ui:VisualElement name=\"wrap\">\n" +
            "        <ui:Label name=\"deep\" class=\"count\" text=\"3\"/>\n" +
            "      </ui:VisualElement>\n" +
            "    </ui:VisualElement>\n" +
            "    <ui:Label name=\"hidden\" class=\"gone\" text=\"x\"/>\n" +
            "    <ui:Label name=\"ghost\" class=\"ghost\" text=\"y\"/>\n" +
            "    <ui:ProgressBar name=\"hp\" low-value=\"0\" high-value=\"100\" value=\"40\" title=\"HP\"/>\n" +
            "    <ui:Slider name=\"vol\" low-value=\"0\" high-value=\"10\" value=\"3\"/>\n" +
            "    <ui:Toggle name=\"mute\" value=\"true\"/>\n" +
            "    <ui:TextField name=\"nick\" value=\"Steve\"/>\n" +
            "  </ui:VisualElement>\n" +
            "</ui:UXML>\n";

        private const string ParityUss =
            ".themed { --accent: #ffcc00; --gap: 6px; --size: 48px; }\n" +
            ".panel { position: absolute; left: 10px; top: 20px; width: 400px; padding: 8px 12px; " +
            "background-color: rgba(10, 20, 30, 0.8); border-width: 1px 2px 3px 4px; " +
            "border-color: red green blue #fff; border-radius: 4px 8px; flex-direction: column; }\n" +
            ".title { font-size: 22px; color: var(--accent); -unity-font-style: bold; -unity-text-align: middle-center; " +
            "letter-spacing: 1px; margin-bottom: var(--gap); white-space: nowrap; }\n" +
            ".row { flex-direction: row; justify-content: space-between; align-items: center; height: 60px; }\n" +
            ".slot { width: var(--size); height: var(--size); margin: 0 2px; border-width: 2px; " +
            "border-color: #888; opacity: 0.75; transition: opacity 0.2s ease-out, scale 100ms linear 0.05s; }\n" +
            ".slot.selected { border-color: var(--accent); scale: 1.1; opacity: 1; }\n" +
            "#slot-a { rotate: 15deg; translate: 2px -3px; transform-origin: left top; }\n" +
            ".row > .slot { flex-shrink: 0; }\n" +
            ".row .count { font-size: 12px; color: rgb(0, 200, 0); }\n" +
            "#wrap > Label { -unity-text-outline-width: 1px; -unity-text-outline-color: black; }\n" +
            "Label { color: rgb(240, 240, 240); }\n" +
            ".gone { display: none; }\n" +
            ".ghost { visibility: hidden; flex-grow: 1; flex-basis: 30%; max-width: 50%; min-height: 10px; }\n" +
            "ProgressBar { flex: 1; margin: 1px 2px 3px 4px; }\n" +
            "Slider { align-self: flex-end; padding: 3px; }\n";

        private string _uxmlPath;
        private string _ussPath;

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(path: Folder))
                AssetDatabase.CreateFolder(parentFolder: "Assets", newFolderName: "__CoreAiRuntimeUiParity");

            _uxmlPath = Folder + "/Parity.uxml";
            _ussPath = Folder + "/Parity.uss";
            string projectRoot = Directory.GetParent(path: Application.dataPath).FullName;
            File.WriteAllText(path: Path.Combine(path1: projectRoot, path2: _ussPath), contents: ParityUss,
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.WriteAllText(path: Path.Combine(path1: projectRoot, path2: _uxmlPath), contents: ParityUxml,
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            AssetDatabase.ImportAsset(path: _ussPath,
                options: ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(path: _uxmlPath,
                options: ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(path: Folder);
        }

        [Test]
        public void SupportedSubset_ResolvesExactlyAsTheEditorImporterDoes()
        {
            StyleSheet importedSheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: _ussPath);
            VisualTreeAsset importedTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: _uxmlPath);
            Assert.IsNotNull(anObject: importedSheet, message: "The editor importer produced no StyleSheet.");
            Assert.IsNotNull(anObject: importedTree, message: "The editor importer produced no VisualTreeAsset.");
            Assert.IsFalse(condition: importedSheet.importedWithErrors,
                message: "The fixture USS must be valid for the importer.");

            using RuntimeUiTestPanel panel = new();
            RuntimeUiResult result = panel.Host.CreateScreen(id: "parity", uxml: ParityUxml, uss: ParityUss);
            Assert.IsTrue(condition: result.Success, message: result.ToString());
            Assert.AreEqual(expected: 0, actual: result.Diagnostics.Count,
                message: "The fixture is inside the supported subset:\n" +
                         string.Join(separator: "\n", values: result.Diagnostics));

            VisualElement importerLayer = Fill(element: new VisualElement
                { name = "importer-layer", pickingMode = PickingMode.Ignore });
            TemplateContainer importerRoot = importedTree.CloneTree();
            Fill(element: importerRoot);
            importerRoot.styleSheets.Add(styleSheet: importedSheet);
            importerLayer.Add(child: importerRoot);
            panel.Root.Add(child: importerLayer);
            panel.Update();
            panel.Update();

            List<string> mismatches = new();
            List<string> names = new()
            {
                "panel", "title", "row", "slot-a", "slot-b", "wrap", "deep", "hidden", "ghost", "hp", "vol", "mute",
                "nick"
            };
            for (int i = 0; i < names.Count; i++)
            {
                VisualElement interpreted = result.Screen.GetElement(name: names[index: i]).VisualElement;
                VisualElement imported = importerRoot.Q(name: names[index: i]);
                Assert.IsNotNull(anObject: imported, message: names[index: i] + " is missing from the imported tree.");
                Compare(name: names[index: i], a: interpreted, b: imported, mismatches: mismatches);
            }

            CompareAttributes(screen: result.Screen, imported: importerRoot, mismatches: mismatches);
            Assert.IsEmpty(collection: mismatches,
                message: "Interpreter vs editor importer:\n" + string.Join(separator: "\n", values: mismatches));
        }

        private static VisualElement Fill(VisualElement element)
        {
            element.style.position = Position.Absolute;
            element.style.left = 0f;
            element.style.top = 0f;
            element.style.right = 0f;
            element.style.bottom = 0f;
            return element;
        }

        private static void Compare(string name, VisualElement a, VisualElement b, List<string> mismatches)
        {
            IResolvedStyle x = a.resolvedStyle;
            IResolvedStyle y = b.resolvedStyle;
            Float(name: name, property: "width", interpreted: x.width, imported: y.width, mismatches: mismatches);
            Float(name: name, property: "height", interpreted: x.height, imported: y.height, mismatches: mismatches);
            Float(name: name, property: "left", interpreted: x.left, imported: y.left, mismatches: mismatches);
            Float(name: name, property: "top", interpreted: x.top, imported: y.top, mismatches: mismatches);
            Float(name: name, property: "margin-left", interpreted: x.marginLeft, imported: y.marginLeft,
                mismatches: mismatches);
            Float(name: name, property: "margin-top", interpreted: x.marginTop, imported: y.marginTop,
                mismatches: mismatches);
            Float(name: name, property: "margin-right", interpreted: x.marginRight, imported: y.marginRight,
                mismatches: mismatches);
            Float(name: name, property: "margin-bottom", interpreted: x.marginBottom, imported: y.marginBottom,
                mismatches: mismatches);
            Float(name: name, property: "padding-left", interpreted: x.paddingLeft, imported: y.paddingLeft,
                mismatches: mismatches);
            Float(name: name, property: "padding-top", interpreted: x.paddingTop, imported: y.paddingTop,
                mismatches: mismatches);
            Float(name: name, property: "padding-right", interpreted: x.paddingRight, imported: y.paddingRight,
                mismatches: mismatches);
            Float(name: name, property: "padding-bottom", interpreted: x.paddingBottom, imported: y.paddingBottom,
                mismatches: mismatches);
            Float(name: name, property: "border-left-width", interpreted: x.borderLeftWidth,
                imported: y.borderLeftWidth, mismatches: mismatches);
            Float(name: name, property: "border-top-width", interpreted: x.borderTopWidth, imported: y.borderTopWidth,
                mismatches: mismatches);
            Float(name: name, property: "border-right-width", interpreted: x.borderRightWidth,
                imported: y.borderRightWidth, mismatches: mismatches);
            Float(name: name, property: "border-bottom-width", interpreted: x.borderBottomWidth,
                imported: y.borderBottomWidth, mismatches: mismatches);
            Colour(name: name, property: "border-left-color", interpreted: x.borderLeftColor,
                imported: y.borderLeftColor, mismatches: mismatches);
            Colour(name: name, property: "border-top-color", interpreted: x.borderTopColor, imported: y.borderTopColor,
                mismatches: mismatches);
            Colour(name: name, property: "border-right-color", interpreted: x.borderRightColor,
                imported: y.borderRightColor, mismatches: mismatches);
            Colour(name: name, property: "border-bottom-color", interpreted: x.borderBottomColor,
                imported: y.borderBottomColor, mismatches: mismatches);
            Float(name: name, property: "border-top-left-radius", interpreted: x.borderTopLeftRadius,
                imported: y.borderTopLeftRadius, mismatches: mismatches);
            Float(name: name, property: "border-top-right-radius", interpreted: x.borderTopRightRadius,
                imported: y.borderTopRightRadius, mismatches: mismatches);
            Float(name: name, property: "border-bottom-right-radius", interpreted: x.borderBottomRightRadius,
                imported: y.borderBottomRightRadius, mismatches: mismatches);
            Float(name: name, property: "border-bottom-left-radius", interpreted: x.borderBottomLeftRadius,
                imported: y.borderBottomLeftRadius, mismatches: mismatches);
            Colour(name: name, property: "background-color", interpreted: x.backgroundColor,
                imported: y.backgroundColor, mismatches: mismatches);
            Colour(name: name, property: "color", interpreted: x.color, imported: y.color, mismatches: mismatches);
            Float(name: name, property: "font-size", interpreted: x.fontSize, imported: y.fontSize,
                mismatches: mismatches);
            Float(name: name, property: "opacity", interpreted: x.opacity, imported: y.opacity, mismatches: mismatches);
            Same(name: name, property: "display", interpreted: x.display, imported: y.display, mismatches: mismatches);
            Same(name: name, property: "visibility", interpreted: x.visibility, imported: y.visibility,
                mismatches: mismatches);
            Same(name: name, property: "position", interpreted: x.position, imported: y.position,
                mismatches: mismatches);
            Same(name: name, property: "flex-direction", interpreted: x.flexDirection, imported: y.flexDirection,
                mismatches: mismatches);
            Same(name: name, property: "flex-wrap", interpreted: x.flexWrap, imported: y.flexWrap,
                mismatches: mismatches);
            Float(name: name, property: "flex-grow", interpreted: x.flexGrow, imported: y.flexGrow,
                mismatches: mismatches);
            Float(name: name, property: "flex-shrink", interpreted: x.flexShrink, imported: y.flexShrink,
                mismatches: mismatches);
            Same(name: name, property: "flex-basis", interpreted: x.flexBasis.ToString(),
                imported: y.flexBasis.ToString(), mismatches: mismatches);
            Same(name: name, property: "max-width", interpreted: x.maxWidth.ToString(), imported: y.maxWidth.ToString(),
                mismatches: mismatches);
            Same(name: name, property: "min-height", interpreted: x.minHeight.ToString(),
                imported: y.minHeight.ToString(), mismatches: mismatches);
            Same(name: name, property: "align-items", interpreted: x.alignItems, imported: y.alignItems,
                mismatches: mismatches);
            Same(name: name, property: "align-self", interpreted: x.alignSelf, imported: y.alignSelf,
                mismatches: mismatches);
            Same(name: name, property: "justify-content", interpreted: x.justifyContent, imported: y.justifyContent,
                mismatches: mismatches);
            Same(name: name, property: "-unity-font-style", interpreted: x.unityFontStyleAndWeight,
                imported: y.unityFontStyleAndWeight, mismatches: mismatches);
            Same(name: name, property: "-unity-text-align", interpreted: x.unityTextAlign, imported: y.unityTextAlign,
                mismatches: mismatches);
            Same(name: name, property: "white-space", interpreted: x.whiteSpace, imported: y.whiteSpace,
                mismatches: mismatches);
            Float(name: name, property: "letter-spacing", interpreted: x.letterSpacing, imported: y.letterSpacing,
                mismatches: mismatches);
            Float(name: name, property: "-unity-text-outline-width", interpreted: x.unityTextOutlineWidth,
                imported: y.unityTextOutlineWidth, mismatches: mismatches);
            Colour(name: name, property: "-unity-text-outline-color", interpreted: x.unityTextOutlineColor,
                imported: y.unityTextOutlineColor, mismatches: mismatches);
            Vector(name: name, property: "translate", interpreted: x.translate, imported: y.translate,
                mismatches: mismatches);
            Vector(name: name, property: "scale", interpreted: x.scale.value, imported: y.scale.value,
                mismatches: mismatches);
            Float(name: name, property: "rotate", interpreted: x.rotate.angle.ToDegrees(),
                imported: y.rotate.angle.ToDegrees(), mismatches: mismatches);
            Vector(name: name, property: "transform-origin", interpreted: x.transformOrigin,
                imported: y.transformOrigin, mismatches: mismatches);
            Same(name: name, property: "transition-property", interpreted: Join(items: x.transitionProperty),
                imported: Join(items: y.transitionProperty), mismatches: mismatches);
            Same(name: name, property: "transition-duration", interpreted: Seconds(items: x.transitionDuration),
                imported: Seconds(items: y.transitionDuration), mismatches: mismatches);
            Same(name: name, property: "transition-timing-function",
                interpreted: Join(items: x.transitionTimingFunction),
                imported: Join(items: y.transitionTimingFunction), mismatches: mismatches);
            Same(name: name, property: "transition-delay", interpreted: Seconds(items: x.transitionDelay),
                imported: Seconds(items: y.transitionDelay), mismatches: mismatches);
        }

        private static void CompareAttributes(RuntimeUiScreen screen, VisualElement imported, List<string> mismatches)
        {
            ProgressBar hp = imported.Q<ProgressBar>(name: "hp");
            ProgressBar hpRuntime = (ProgressBar)screen.GetElement(name: "hp").VisualElement;
            Float(name: "hp", property: "value", interpreted: hpRuntime.value, imported: hp.value,
                mismatches: mismatches);
            Same(name: "hp", property: "title", interpreted: hpRuntime.title, imported: hp.title,
                mismatches: mismatches);
            Slider vol = imported.Q<Slider>(name: "vol");
            Slider volRuntime = (Slider)screen.GetElement(name: "vol").VisualElement;
            Float(name: "vol", property: "value", interpreted: volRuntime.value, imported: vol.value,
                mismatches: mismatches);
            Float(name: "vol", property: "high-value", interpreted: volRuntime.highValue, imported: vol.highValue,
                mismatches: mismatches);
            Same(name: "mute", property: "value",
                interpreted: ((Toggle)screen.GetElement(name: "mute").VisualElement).value,
                imported: imported.Q<Toggle>(name: "mute").value, mismatches: mismatches);
            Same(name: "nick", property: "value",
                interpreted: ((TextField)screen.GetElement(name: "nick").VisualElement).value,
                imported: imported.Q<TextField>(name: "nick").value, mismatches: mismatches);
            Same(name: "title", property: "text",
                interpreted: ((Label)screen.GetElement(name: "title").VisualElement).text,
                imported: imported.Q<Label>(name: "title").text, mismatches: mismatches);
        }

        private static void Float(string name, string property, float interpreted, float imported,
            List<string> mismatches)
        {
            bool bothNaN = float.IsNaN(f: interpreted) && float.IsNaN(f: imported);
            if (!bothNaN && Math.Abs(value: interpreted - imported) > 0.01f)
                mismatches.Add(item: name + " " + property + ": " + interpreted + " vs " + imported);
        }

        private static void Colour(string name, string property, Color interpreted, Color imported,
            List<string> mismatches)
        {
            if (Math.Abs(value: interpreted.r - imported.r) > 0.003f || Math.Abs(value: interpreted.g - imported.g) >
                                                                     0.003f
                                                                     || Math.Abs(value: interpreted.b - imported.b) >
                                                                     0.003f ||
                                                                     Math.Abs(value: interpreted.a - imported.a) >
                                                                     0.003f)
                mismatches.Add(item: name + " " + property + ": " + interpreted + " vs " + imported);
        }

        private static void Vector(string name, string property, Vector3 interpreted, Vector3 imported,
            List<string> mismatches)
        {
            if ((interpreted - imported).sqrMagnitude > 0.0001f)
                mismatches.Add(item: name + " " + property + ": " + interpreted + " vs " + imported);
        }

        private static void Same<T>(string name, string property, T interpreted, T imported, List<string> mismatches)
        {
            if (!EqualityComparer<T>.Default.Equals(x: interpreted, y: imported))
                mismatches.Add(item: name + " " + property + ": " + interpreted + " vs " + imported);
        }

        /// <summary>Durations in seconds: the interpreter stores <c>100ms</c> as 0.1 s, which UI Toolkit treats identically.</summary>
        private static string Seconds(IEnumerable<TimeValue> items)
        {
            StringBuilder builder = new();
            foreach (TimeValue item in items)
            {
                if (builder.Length > 0) builder.Append(value: ", ");

                float seconds = item.unit == TimeUnit.Millisecond ? item.value / 1000f : item.value;
                builder.Append(value: seconds.ToString(format: "0.###",
                    provider: System.Globalization.CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static string Join<T>(IEnumerable<T> items)
        {
            StringBuilder builder = new();
            foreach (T item in items)
            {
                if (builder.Length > 0) builder.Append(value: ", ");

                builder.Append(value: item);
            }

            return builder.ToString();
        }
    }
}
