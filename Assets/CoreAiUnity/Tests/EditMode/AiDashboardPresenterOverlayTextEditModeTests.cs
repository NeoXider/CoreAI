using CoreAI.Messaging;
using CoreAI.Presentation.AiDashboard;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <see cref="AiDashboardPresenter"/> draws its overlay on every IMGUI repaint - several per frame -
    /// but its content changes only when a command is routed or a permission flag flips. The text must be
    /// reused between those events and rebuilt on each of them.
    /// </summary>
    [Category(name: "Diagnostics")]
    public sealed class AiDashboardPresenterOverlayTextEditModeTests
    {
        private GameObject _go;
        private AiDashboardPresenter _presenter;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject(name: "AiDashboardPresenterOverlayTextEditModeTests");
            _presenter = _go.AddComponent<AiDashboardPresenter>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(obj: _go);
        }

        [Test]
        public void RepeatedRepaints_WithoutChanges_ReuseTheSameString()
        {
            string first = _presenter.BuildOverlayText();
            string second = _presenter.BuildOverlayText();

            Assert.IsTrue(condition: ReferenceEquals(objA: first, objB: second),
                message: "Nothing changed between two repaints, so the overlay text must not be rebuilt.");
        }

        [Test]
        public void RoutedCommand_RebuildsTheTextOnce_ThenReusesIt()
        {
            string before = _presenter.BuildOverlayText();

            _presenter.OnAiCommand(cmd: new ApplyAiGameCommand
            {
                CommandTypeId = "spawn",
                SourceTag = "creator",
                JsonPayload = "{\"kind\":\"cube\"}"
            });

            string after = _presenter.BuildOverlayText();
            Assert.IsFalse(condition: ReferenceEquals(objA: before, objB: after),
                message: "A routed command must produce a fresh overlay text.");
            StringAssert.Contains(expected: "spawn [creator]: {\"kind\":\"cube\"}", actual: after);
            Assert.IsTrue(condition: ReferenceEquals(objA: after, objB: _presenter.BuildOverlayText()),
                message: "After the rebuild the text must be reused again until the next change.");
        }

        [Test]
        public void PermissionFlagFlip_OnTheSameSnapshot_IsStillReflected()
        {
            // The old code read the live flags on every repaint; caching must not freeze them.
            AiPermissionsOptions permissions = new()
                { AllowCreator = true, AllowAnalyzer = true, AllowCoreMechanic = true };
            _presenter.SetRuntimePermissions(runtimePermissions: permissions);

            string allowed = _presenter.BuildOverlayText();
            StringAssert.Contains(expected: "C=True", actual: allowed);

            permissions.AllowCreator = false;
            string denied = _presenter.BuildOverlayText();

            StringAssert.Contains(expected: "C=False", actual: denied);
            Assert.IsFalse(condition: ReferenceEquals(objA: allowed, objB: denied));
        }

        [Test]
        public void SwappingThePermissionSource_RebuildsTheText()
        {
            _presenter.SetRuntimePermissions(runtimePermissions: new AiPermissionsOptions());
            string first = _presenter.BuildOverlayText();

            _presenter.SetRuntimePermissions(runtimePermissions: new AiPermissionsOptions { AllowAnalyzer = false });
            string second = _presenter.BuildOverlayText();

            StringAssert.Contains(expected: "A=True", actual: first);
            StringAssert.Contains(expected: "A=False", actual: second);
        }
    }
}
