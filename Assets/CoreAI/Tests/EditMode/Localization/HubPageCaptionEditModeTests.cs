using System;
using System.Collections.Generic;
using CoreAI.Hub;
using CoreAI.Localization;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.Localization
{
    /// <summary>
    /// One Hub page's default display name relabels on a runtime locale switch and stops when the page
    /// is destroyed; a name passed by a host is never replaced.
    /// </summary>
    [TestFixture]
    public sealed class HubPageCaptionEditModeTests
    {
        private sealed class CaptionPage : HubPageBase
        {
            public CaptionPage(bool bind)
                : base(pageId: "test.page", displayName: "seed", order: 0)
            {
                if (bind)
                    BindDisplayName(key: CoreAiStringKeys.HubPageWorld, fallback: "World");
            }

            /// <inheritdoc />
            public override Func<object> CreatePageContent => () => null;
        }

        private CoreAiLocalization _savedLocalization;
        private CoreAiLocalization _localization;

        [SetUp]
        public void SetUp()
        {
            _savedLocalization = CoreAiLocalization.Current;
            _localization = new CoreAiLocalization();
            CoreAiLocalization.Current = _localization;
            _localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
            {
                [CoreAiStringKeys.HubPageWorld] = "Мир"
            });
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiLocalization.Current = _savedLocalization;
        }

        [Test]
        public void BoundPageDisplayName_RelabelsBothWaysThenUnsubscribes()
        {
            CaptionPage page = new(bind: true);
            Assert.AreEqual(expected: "World", actual: page.DisplayName);

            _localization.SetActiveLocale(localeId: "ru-ru");
            Assert.AreEqual(expected: "Мир", actual: page.DisplayName);

            page.OnDestroyed();
            _localization.SetActiveLocale(localeId: "en-us");
            Assert.AreEqual(expected: "Мир", actual: page.DisplayName);
        }

        [Test]
        public void ExplicitHostDisplayName_IsNeverReplaced()
        {
            CaptionPage page = new(bind: false);
            _localization.SetActiveLocale(localeId: "ru-ru");

            Assert.AreEqual(expected: "seed", actual: page.DisplayName);
        }
    }
}
