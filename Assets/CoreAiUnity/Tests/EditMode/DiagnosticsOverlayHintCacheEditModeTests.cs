using CoreAI.Diagnostics;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The IMGUI diagnostics windows repaint several times per frame while shown; their hotkey footer
    /// used to be re-interpolated (boxing the <see cref="KeyCode"/>) on every repaint. It must be built
    /// once per hotkey value.
    /// </summary>
    [Category(name: "Diagnostics")]
    public sealed class DiagnosticsOverlayHintCacheEditModeTests
    {
        private GameObject _go;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject(name: "DiagnosticsOverlayHintCacheEditModeTests");
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(obj: _go);
        }

        [Test]
        public void TokenBudgetOverlay_HintIsReused_UntilTheHotkeyChanges()
        {
            CoreAiTokenBudgetOverlay overlay = _go.AddComponent<CoreAiTokenBudgetOverlay>();

            string first = overlay.ToggleHintText;
            string second = overlay.ToggleHintText;
            Assert.IsTrue(condition: ReferenceEquals(objA: first, objB: second),
                message: "Same hotkey, same string instance.");
            StringAssert.Contains(expected: "[F10]", actual: first);

            overlay.ToggleKey = KeyCode.F5;
            string changed = overlay.ToggleHintText;
            StringAssert.Contains(expected: "[F5]", actual: changed);
            Assert.IsTrue(condition: ReferenceEquals(objA: changed, objB: overlay.ToggleHintText));
        }

        [Test]
        public void OrchestrationDashboard_HintIsReused()
        {
            OrchestrationDashboard dashboard = _go.AddComponent<OrchestrationDashboard>();

            string first = dashboard.ToggleHintText;
            Assert.IsTrue(condition: ReferenceEquals(objA: first, objB: dashboard.ToggleHintText));
            StringAssert.Contains(expected: "[F9]", actual: first);
        }
    }
}
