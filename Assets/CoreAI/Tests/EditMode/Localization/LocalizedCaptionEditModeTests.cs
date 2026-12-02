using System.Collections.Generic;
using CoreAI.Localization;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.Localization
{
    /// <summary>
    /// A live caption follows both a locale switch and a replacement of the shared localizer, and stops
    /// listening when disposed.
    /// </summary>
    [TestFixture]
    public sealed class LocalizedCaptionEditModeTests
    {
        private CoreAiLocalization _savedLocalization;
        private CoreAiLocalization _localization;

        [SetUp]
        public void SetUp()
        {
            _savedLocalization = CoreAiLocalization.Current;
            _localization = new CoreAiLocalization();
            CoreAiLocalization.Current = _localization;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiLocalization.Current = _savedLocalization;
        }

        [Test]
        public void Caption_FollowsLocaleChangesAndCurrentReplacement()
        {
            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
            {
                [CoreAiStringKeys.HubPageWorld] = "Мир"
            });
            List<string> seen = new();
            using LocalizedCaption caption = new(key: CoreAiStringKeys.HubPageWorld, fallback: "World",
                apply: text => seen.Add(item: text));

            Assert.AreEqual(expected: "World", actual: caption.Value);
            _localization.SetActiveLocale(localeId: "ru-ru");
            Assert.AreEqual(expected: "Мир", actual: seen[seen.Count - 1]);

            CoreAiLocalization replacement = new();
            CoreAiLocalization.Current = replacement;
            Assert.AreEqual(expected: "World", actual: seen[seen.Count - 1]);

            _localization.SetActiveLocale(localeId: "en-us");
            Assert.AreEqual(expected: "World", actual: seen[seen.Count - 1]);
        }

        [Test]
        public void Dispose_StopsCaptionUpdates()
        {
            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
            {
                [CoreAiStringKeys.HubPageWorld] = "Мир"
            });
            List<string> seen = new();
            LocalizedCaption caption = new(key: CoreAiStringKeys.HubPageWorld, fallback: "World",
                apply: text => seen.Add(item: text));
            caption.Dispose();

            _localization.SetActiveLocale(localeId: "ru-ru");
            CoreAiLocalization.Current = new CoreAiLocalization();

            Assert.AreEqual(expected: 1, actual: seen.Count);
        }
    }
}
