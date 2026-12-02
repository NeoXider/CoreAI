using CoreAI.Look;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The default loading screen contract behind the single WebGL loader: a game's hold and its own stage text,
    /// Roblox's <c>RemoveDefaultLoadingScreen</c>, and the one bar every stage continues after the download.
    /// </summary>
    public sealed class CoreAiDefaultLoadingScreenEditModeTests
    {
        [SetUp]
        [TearDown]
        public void Reset() => CoreAiDefaultLoadingScreen.ResetState();

        [Test]
        public void Hold_ThenRemove_LiftsOnce_AndAHoldAfterTheRemovalIsIgnored()
        {
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsHeld);
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.Hold(), message: "the first holder takes the hold");
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.Hold(), message: "a second holder owns nothing");
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsHeld);
            Assert.AreEqual(expected: CoreAiDefaultLoadingScreen.DefaultHoldText,
                actual: CoreAiDefaultLoadingScreen.HeldText);
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsRemoved);

            CoreAiDefaultLoadingScreen.Remove();
            CoreAiDefaultLoadingScreen.Remove();
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsRemoved);
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsHeld);
            Assert.IsNull(anObject: CoreAiDefaultLoadingScreen.HeldText);

            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.Hold());
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsHeld,
                message: "a lifted loader is never shown again");
        }

        [Test]
        public void HostHold_RemainsVisibleAfterTheDefaultScreenIsRemoved()
        {
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.HoldForHost());
            CoreAiDefaultLoadingScreen.Remove();
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsRemoved);
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsHeld);
            CoreAiDefaultLoadingScreen.ReleaseHostHold();
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsHeld);
        }

        [Test]
        public void LiftIfOverdue_EndsAHoldPastTheCeiling_AndTheCeilingIsRuntimeChangeable()
        {
            Assert.AreEqual(expected: CoreAiDefaultLoadingScreen.DefaultMaxHoldSeconds,
                actual: CoreAiDefaultLoadingScreen.MaxHoldSeconds);
            Assert.AreEqual(expected: 60d, actual: CoreAiDefaultLoadingScreen.DefaultMaxHoldSeconds);
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.LiftIfOverdue(), message: "nothing is held");

            CoreAiDefaultLoadingScreen.Hold();
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.LiftIfOverdue(),
                message: "a fresh hold is far from the 60 s ceiling");
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsHeld);
            Assert.GreaterOrEqual(arg1: CoreAiDefaultLoadingScreen.HeldSeconds, arg2: 0d);

            CoreAiDefaultLoadingScreen.MaxHoldSeconds = 0d;
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.LiftIfOverdue(),
                message: "lowering the ceiling at runtime applies to the hold in progress");
            Assert.IsTrue(condition: CoreAiDefaultLoadingScreen.IsRemoved);
            Assert.IsFalse(condition: CoreAiDefaultLoadingScreen.IsHeld);
            Assert.AreEqual(expected: 0d, actual: CoreAiDefaultLoadingScreen.HeldSeconds);

            CoreAiDefaultLoadingScreen.MaxHoldSeconds = -5d;
            Assert.AreEqual(expected: 0d, actual: CoreAiDefaultLoadingScreen.MaxHoldSeconds);
            CoreAiDefaultLoadingScreen.MaxHoldSeconds = double.PositiveInfinity;
            Assert.AreEqual(expected: CoreAiDefaultLoadingScreen.MaxHoldSecondsLimit,
                actual: CoreAiDefaultLoadingScreen.MaxHoldSeconds, message: "the ceiling stays finite");
            Assert.AreEqual(expected: 600d, actual: CoreAiDefaultLoadingScreen.MaxHoldSecondsLimit);
            CoreAiDefaultLoadingScreen.MaxHoldSeconds = 1e9d;
            Assert.AreEqual(expected: 600d, actual: CoreAiDefaultLoadingScreen.MaxHoldSeconds);
            CoreAiDefaultLoadingScreen.MaxHoldSeconds = double.NaN;
            Assert.AreEqual(expected: CoreAiDefaultLoadingScreen.DefaultMaxHoldSeconds,
                actual: CoreAiDefaultLoadingScreen.MaxHoldSeconds);
        }

        [Test]
        public void Report_ShowsTheGamesOwnStage_OnlyWhileHeld()
        {
            CoreAiDefaultLoadingScreen.Report(text: "Building the world 1 of 4", progress: 0.25f);
            Assert.IsNull(anObject: CoreAiDefaultLoadingScreen.HeldText, message: "nothing is held yet");

            CoreAiDefaultLoadingScreen.Hold();
            CoreAiDefaultLoadingScreen.Report(text: "Building the world 1 of 4", progress: 0.25f);
            Assert.AreEqual(expected: "Building the world 1 of 4", actual: CoreAiDefaultLoadingScreen.HeldText);
            Assert.AreEqual(expected: 0.25f, actual: CoreAiDefaultLoadingScreen.HeldProgress, delta: 1e-6f);

            CoreAiDefaultLoadingScreen.Report(text: " ", progress: 7f);
            Assert.AreEqual(expected: CoreAiDefaultLoadingScreen.DefaultHoldText,
                actual: CoreAiDefaultLoadingScreen.HeldText);
            Assert.AreEqual(expected: 1f, actual: CoreAiDefaultLoadingScreen.HeldProgress);

            CoreAiDefaultLoadingScreen.Remove();
            CoreAiDefaultLoadingScreen.Report(text: "late", progress: 0.5f);
            Assert.IsNull(anObject: CoreAiDefaultLoadingScreen.HeldText);
        }

        [Test]
        public void BarProgress_ContinuesTheDownloadsSixtyPercent_AndNeverGoesBack()
        {
            Assert.AreEqual(expected: 0.6f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 1, progress: 0f),
                delta: 1e-6f);
            Assert.AreEqual(expected: 0.85f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 1, progress: 1f),
                delta: 1e-6f);
            Assert.AreEqual(expected: 0.85f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 2, progress: 0f),
                delta: 1e-6f);
            Assert.AreEqual(expected: 0.95f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 2, progress: 1f),
                delta: 1e-6f);
            Assert.AreEqual(expected: 0.95f, actual: CoreAiDefaultLoadingScreen.BarProgress(
                stage: CoreAiDefaultLoadingScreen.GameStage, progress: 0f), delta: 1e-6f);
            Assert.AreEqual(expected: 1f, actual: CoreAiDefaultLoadingScreen.BarProgress(
                stage: CoreAiDefaultLoadingScreen.GameStage, progress: 1f), delta: 1e-6f);
            Assert.AreEqual(expected: 1f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 0, progress: 0f));
            Assert.AreEqual(expected: 0.6f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 1, progress: float.NaN),
                delta: 1e-6f);
            Assert.AreEqual(expected: 0.95f, actual: CoreAiDefaultLoadingScreen.BarProgress(stage: 2, progress: 2f),
                delta: 1e-6f);
        }
    }
}
