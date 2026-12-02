using System.Collections.Generic;
using CoreAI.Localization;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.Localization
{
    /// <summary>
    /// The host-filled string tables: English defaults, a registered locale, per-key fallback when a
    /// translation is incomplete, and runtime switching in both directions.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiLocalizationEditModeTests
    {
        private CoreAiLocalization _localization;

        [SetUp]
        public void SetUp()
        {
            _localization = new CoreAiLocalization();
        }

        [Test]
        public void English_IsTheDefaultLocaleAndAnswersEveryBuiltInKey()
        {
            Assert.AreEqual(expected: "en-us", actual: _localization.ActiveLocaleId);
            Assert.AreEqual(expected: "en-us", actual: _localization.RobloxLocaleId);
            Assert.AreEqual(expected: "en-us", actual: _localization.SystemLocaleId);
            Assert.AreEqual(expected: "New session: no previous conversation was restored.",
                actual: _localization.Get(key: CoreAiStringKeys.ChatSessionNew));
            Assert.IsTrue(condition: _localization.English.Contains(key: CoreAiStringKeys.HubPageWorld));
        }

        [Test]
        public void RegisterLocale_TranslatesOnlyItsKeysAndFallsBackToEnglish()
        {
            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
            {
                [CoreAiStringKeys.ChatSessionNew] = "Новая сессия: предыдущий разговор не восстановлен."
            });
            _localization.SetRobloxLocaleId(localeId: "ru-ru");

            Assert.AreEqual(expected: "ru-ru", actual: _localization.ActiveLocaleId);
            Assert.AreEqual(expected: "Новая сессия: предыдущий разговор не восстановлен.",
                actual: _localization.Get(key: CoreAiStringKeys.ChatSessionNew));
            Assert.AreEqual(expected: "World", actual: _localization.Get(key: CoreAiStringKeys.HubPageWorld));
        }

        [Test]
        public void Get_FallsBackToTheCallerTextThenTheKeyForAnUnknownKey()
        {
            Assert.AreEqual(expected: "caller text",
                actual: _localization.Get(key: "not.in.table", fallback: "caller text"));
            Assert.AreEqual(expected: "not.in.table", actual: _localization.Get(key: "not.in.table"));
        }

        [Test]
        public void SetActiveLocale_SwitchesBothWaysAtRuntime()
        {
            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
            {
                [CoreAiStringKeys.HubPageWorld] = "Мир"
            });
            _localization.SetActiveLocale(localeId: "ru-ru");
            Assert.AreEqual(expected: "Мир", actual: _localization.Get(key: CoreAiStringKeys.HubPageWorld));

            _localization.SetActiveLocale(localeId: "en-us");
            Assert.AreEqual(expected: "World", actual: _localization.Get(key: CoreAiStringKeys.HubPageWorld));
        }

        [Test]
        public void Format_UsesInvariantNumbersForLocalisedTemplates()
        {
            Assert.AreEqual(expected: "Earlier conversation restored: 2 messages.",
                actual: _localization.Format(key: CoreAiStringKeys.ChatSessionRestored,
                    fallback: null, arguments: new object[] { 2 }));
        }

        [Test]
        public void LocaleChanged_FiresForARuntimeSwitch()
        {
            int changes = 0;
            _localization.LocaleChanged += () => changes++;

            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>());
            _localization.SetRobloxLocaleId(localeId: "ru-ru");
            _localization.SetSystemLocaleId(localeId: "ru-ru");
            _localization.SetActiveLocale(localeId: "en-us");

            Assert.AreEqual(expected: 4, actual: changes);
        }
    }
}
