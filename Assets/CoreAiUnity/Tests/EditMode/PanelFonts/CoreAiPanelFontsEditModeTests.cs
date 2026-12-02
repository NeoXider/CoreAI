using CoreAI.PanelFonts;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TextCore.Text;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The font CoreAI's panels fall back to. A WebGL page has no system fonts, so what a panel can draw there is
    /// exactly what this font holds: the Russian alphabet and the punctuation a model writes must be in it.
    /// </summary>
    public sealed class CoreAiPanelFontsEditModeTests
    {
        [Test]
        public void Font_IsBundled_AndHoldsTheRussianAlphabet()
        {
            FontAsset fontAsset = CoreAiPanelFonts.FontAsset;

            Assert.IsNotNull(anObject: CoreAiPanelFonts.Font, message: "the font is in the package's Resources");
            Assert.IsNotNull(anObject: fontAsset);
            for (char letter = 'А'; letter <= 'я'; letter++)
                Assert.IsTrue(
                    condition: fontAsset.HasCharacter(character: letter, searchFallbacks: false, tryAddCharacter: true),
                    message: "U+" + ((int)letter).ToString(format: "X4"));

            Assert.IsTrue(
                condition: fontAsset.HasCharacter(character: 'Ё', searchFallbacks: false, tryAddCharacter: true),
                message: "capital yo");
            Assert.IsTrue(
                condition: fontAsset.HasCharacter(character: 'ё', searchFallbacks: false, tryAddCharacter: true),
                message: "small yo");
            Assert.IsTrue(
                condition: fontAsset.HasCharacter(character: '—', searchFallbacks: false, tryAddCharacter: true),
                message: "the long dash");
            Assert.IsTrue(
                condition: fontAsset.HasCharacter(character: '«', searchFallbacks: false, tryAddCharacter: true),
                message: "an opening angle quote");
        }

        [Test]
        public void TextSettings_FallBackToTheBundledFont()
        {
            PanelTextSettings settings = CoreAiPanelFonts.TextSettings;

            Assert.IsNotNull(anObject: settings);
            Assert.AreSame(expected: CoreAiPanelFonts.FontAsset, actual: settings.defaultFontAsset);
            CollectionAssert.Contains(collection: settings.fallbackFontAssets, actual: CoreAiPanelFonts.FontAsset);
            Assert.AreSame(expected: settings, actual: CoreAiPanelFonts.TextSettings,
                message: "one instance is shared by every panel");
        }

        [Test]
        public void ApplyTo_GivesAPanelTheTextSettings_AndKeepsAGamesOwn()
        {
            PanelSettings panel = ScriptableObject.CreateInstance<PanelSettings>();
            PanelSettings own = ScriptableObject.CreateInstance<PanelSettings>();
            PanelTextSettings gamesOwn = ScriptableObject.CreateInstance<PanelTextSettings>();
            try
            {
                own.textSettings = gamesOwn;

                Assert.IsTrue(condition: CoreAiPanelFonts.ApplyTo(panel: panel));
                Assert.AreSame(expected: CoreAiPanelFonts.TextSettings, actual: panel.textSettings);
                Assert.IsFalse(condition: CoreAiPanelFonts.ApplyTo(panel: panel),
                    message: "a second call changes nothing");
                Assert.IsFalse(condition: CoreAiPanelFonts.ApplyTo(panel: own));
                Assert.AreSame(expected: gamesOwn, actual: own.textSettings);
                Assert.IsFalse(condition: CoreAiPanelFonts.ApplyTo(panel: null));
            }
            finally
            {
                Object.DestroyImmediate(obj: panel);
                Object.DestroyImmediate(obj: own);
                Object.DestroyImmediate(obj: gamesOwn);
            }
        }
    }
}
