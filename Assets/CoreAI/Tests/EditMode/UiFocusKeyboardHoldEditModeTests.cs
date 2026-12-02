using System;
using CoreAI.UiFocus;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="ICoreAiUiFocus.HoldsKeyboard"/>: a screen that takes the keyboard while it is open (a Hub over a play
    /// world) holds it without being a text focus, a focused field holds it too, and an implementation written before
    /// the hold answers its text focus. Each with its twin.
    /// </summary>
    public sealed class UiFocusKeyboardHoldEditModeTests
    {
        private sealed class OldFocus : ICoreAiUiFocus
        {
            public bool HasTextFocus { get; set; }

            public bool IsPointerOverUi => false;

            public event Action Changed
            {
                add { }
                remove { }
            }

            public void Report(string surfaceId, bool textFocused, bool pointerOver)
            {
                HasTextFocus = textFocused;
            }

            public void Clear(string surfaceId)
            {
            }
        }

        [Test]
        public void AHold_HoldsTheKeyboard_WithoutBeingATextFocus()
        {
            CoreAiUiFocus focus = new();
            int changes = 0;
            focus.Changed += () => changes++;

            focus.ReportKeyboardHold(surfaceId: "hub", holds: true);

            Assert.IsTrue(condition: focus.HoldsKeyboard);
            Assert.IsFalse(condition: focus.HasTextFocus, message: "no text field has focus");
            Assert.AreEqual(expected: 1, actual: changes);

            focus.ReportKeyboardHold(surfaceId: "hub", holds: true);
            Assert.AreEqual(expected: 1, actual: changes, message: "the same hold twice changes nothing");

            focus.ReportKeyboardHold(surfaceId: "hub", holds: false);
            Assert.IsFalse(condition: focus.HoldsKeyboard);
            Assert.AreEqual(expected: 2, actual: changes);
        }

        [Test]
        public void AFocusedField_HoldsTheKeyboardToo()
        {
            CoreAiUiFocus focus = new();

            focus.Report(surfaceId: "chat", textFocused: true, pointerOver: false);

            Assert.IsTrue(condition: focus.HasTextFocus);
            Assert.IsTrue(condition: focus.HoldsKeyboard);
        }

        [Test]
        public void ClearingASurface_ReleasesItsHold_AndLeavesTheOthers()
        {
            CoreAiUiFocus focus = new();
            focus.ReportKeyboardHold(surfaceId: "hub", holds: true);
            focus.ReportKeyboardHold(surfaceId: "menu", holds: true);

            focus.Clear(surfaceId: "hub");
            Assert.IsTrue(condition: focus.HoldsKeyboard, message: "the menu still holds it");

            focus.Clear(surfaceId: "menu");
            Assert.IsFalse(condition: focus.HoldsKeyboard);
        }

        [Test]
        public void AHoldNeedsASurfaceId()
        {
            Assert.Throws<ArgumentException>(() => new CoreAiUiFocus().ReportKeyboardHold(surfaceId: " ", holds: true));
        }

        [Test]
        public void AnImplementationWithoutTheHold_AnswersItsTextFocus()
        {
            ICoreAiUiFocus old = new OldFocus();

            old.ReportKeyboardHold(surfaceId: "hub", holds: true);
            Assert.IsFalse(condition: old.HoldsKeyboard, message: "an old implementation ignores the hold");

            old.Report(surfaceId: "chat", textFocused: true, pointerOver: false);
            Assert.IsTrue(condition: old.HoldsKeyboard, message: "and still answers a focused field");
        }
    }
}
