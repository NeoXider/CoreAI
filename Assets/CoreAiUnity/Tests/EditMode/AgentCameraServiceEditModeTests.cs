using System.Collections.Generic;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="AgentCameraService"/> logic that needs no live render pipeline:
    /// the ownership/movement gate (player cameras protected by default), the per-agent capture rate
    /// limit (deterministic via an injected clock), camera listing, and look application. The render path
    /// itself is covered by <c>AgentCameraCapturePlayModeTests</c>.
    /// </summary>
    public sealed class AgentCameraServiceEditModeTests
    {
        private const string Role = "Agent";
        private readonly List<GameObject> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _created)
                if (go != null)
                    Object.DestroyImmediate(obj: go);

            _created.Clear();
        }

        private Camera NewCamera(string name)
        {
            GameObject go = new(name: name);
            _created.Add(item: go);
            return go.AddComponent<Camera>();
        }

        private GameObject NewGameObject(string name)
        {
            GameObject go = new(name: name);
            _created.Add(item: go);
            return go;
        }

        private static CoreAiAgentCamera Mark(Camera cam, string role, bool allowMove)
        {
            CoreAiAgentCamera marker = cam.gameObject.AddComponent<CoreAiAgentCamera>();
            marker.SetConfigurationForTests(role: role, move: allowMove);
            return marker;
        }

        [Test]
        public void TryResolveMovableCamera_UnmarkedCamera_DeniedAsNotMarked()
        {
            NewCamera(name: "PlayerCam");
            AgentCameraService service = new();

            bool ok = service.TryResolveMovableCamera(cameraName: "PlayerCam", agentRoleId: Role,
                camera: out Camera cam, denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok,
                message: "An unmarked camera must not be movable (player camera protection).");
            Assert.IsNull(anObject: cam);
            Assert.AreEqual(expected: CameraMoveDenialReason.NotMarked, actual: denial.Reason);
            StringAssert.Contains(expected: "CoreAiAgentCamera", actual: denial.Message);
        }

        [Test]
        public void TryResolveMovableCamera_MarkedAndAllowMove_Permitted()
        {
            Camera drone = NewCamera(name: "DroneCam");
            Mark(cam: drone, role: "", allowMove: true);
            AgentCameraService service = new();

            bool ok = service.TryResolveMovableCamera(cameraName: "DroneCam", agentRoleId: Role, camera: out Camera cam,
                denial: out CameraMoveDenial denial);

            Assert.IsTrue(condition: ok);
            Assert.AreSame(expected: drone, actual: cam);
            Assert.AreEqual(expected: CameraMoveDenialReason.None, actual: denial.Reason);
        }

        [Test]
        public void TryResolveMovableCamera_AllowMoveFalse_DeniedAsMovementDisabled()
        {
            Camera cam = NewCamera(name: "CaptureOnlyCam");
            Mark(cam: cam, role: "", allowMove: false);
            AgentCameraService service = new();

            bool ok = service.TryResolveMovableCamera(cameraName: "CaptureOnlyCam", agentRoleId: Role, camera: out _,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok);
            Assert.AreEqual(expected: CameraMoveDenialReason.MovementDisabled, actual: denial.Reason);
        }

        [Test]
        public void TryResolveMovableCamera_WrongRole_Denied()
        {
            Camera cam = NewCamera(name: "AnalyzerCam");
            Mark(cam: cam, role: "Analyzer", allowMove: true);
            AgentCameraService service = new();

            bool ok = service.TryResolveMovableCamera(cameraName: "AnalyzerCam", agentRoleId: Role, camera: out _,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok);
            Assert.AreEqual(expected: CameraMoveDenialReason.WrongRole, actual: denial.Reason);
        }

        [Test]
        public void TryReserveCapture_RateLimitsPerAgent_UsingInjectedClock()
        {
            double now = 100.0;
            AgentCameraService service = new(() => now, minCaptureIntervalSeconds: 1.0);

            Assert.IsTrue(condition: service.TryReserveCapture(agentRoleId: Role, retryAfterSeconds: out _),
                message: "First capture is allowed.");

            bool second = service.TryReserveCapture(agentRoleId: Role, retryAfterSeconds: out double retryAfter);
            Assert.IsFalse(condition: second, message: "A second capture within the interval is rate limited.");
            Assert.Greater(arg1: retryAfter, arg2: 0.0);

            now += 1.5; // advance past the interval
            Assert.IsTrue(condition: service.TryReserveCapture(agentRoleId: Role, retryAfterSeconds: out _),
                message: "Capture allowed again after the interval.");
        }

        [Test]
        public void TryReserveCapture_IndependentPerRole()
        {
            double now = 0.0;
            AgentCameraService service = new(() => now, minCaptureIntervalSeconds: 1.0);

            Assert.IsTrue(condition: service.TryReserveCapture(agentRoleId: "Agent", retryAfterSeconds: out _));
            Assert.IsTrue(condition: service.TryReserveCapture(agentRoleId: "Analyzer", retryAfterSeconds: out _),
                message: "A different agent role has its own rate-limit budget.");
            Assert.IsFalse(condition: service.TryReserveCapture(agentRoleId: "Agent", retryAfterSeconds: out _));
        }

        [Test]
        public void ListCameras_ReportsMarkedAndMovableFlags()
        {
            NewCamera(name: "PlainCam");
            Camera drone = NewCamera(name: "DroneCam");
            Mark(cam: drone, role: "", allowMove: true);
            AgentCameraService service = new();

            IReadOnlyList<AgentCameraInfo> cameras = service.ListCameras(agentRoleId: Role);

            AgentCameraInfo plain = Find(cameras: cameras, name: "PlainCam");
            AgentCameraInfo movable = Find(cameras: cameras, name: "DroneCam");
            Assert.IsNotNull(anObject: plain);
            Assert.IsFalse(condition: plain.IsMarked);
            Assert.IsFalse(condition: plain.Movable);
            Assert.IsNotNull(anObject: movable);
            Assert.IsTrue(condition: movable.IsMarked);
            Assert.IsTrue(condition: movable.Movable);
        }

        [Test]
        public void ResolveCaptureCamera_EmptyName_PrefersOwnMarkedCamera()
        {
            NewCamera(name: "PlainCam");
            Camera drone = NewCamera(name: "OwnedCam");
            Mark(cam: drone, role: Role, allowMove: true);
            AgentCameraService service = new();

            Camera resolved = service.ResolveCaptureCamera(cameraName: "", agentRoleId: Role, isMain: out bool isMain);

            Assert.AreSame(expected: drone, actual: resolved,
                message: "Empty cameraName should default to the agent's own camera.");
            Assert.IsFalse(condition: isMain);
        }

        [Test]
        public void ResolveCaptureCamera_ExplicitName_ResolvesThatCamera()
        {
            Camera target = NewCamera(name: "SideCam");
            AgentCameraService service = new();

            Camera resolved = service.ResolveCaptureCamera(cameraName: "SideCam", agentRoleId: Role, isMain: out _);

            Assert.AreSame(expected: target, actual: resolved);
        }

        [Test]
        public void ResolveCaptureCamera_ExplicitInactiveName_DoesNotResolveInactiveCamera()
        {
            Camera inactive = NewCamera(name: "InactiveCaptureCam");
            inactive.gameObject.SetActive(value: false);
            AgentCameraService service = new();

            Camera resolved =
                service.ResolveCaptureCamera(cameraName: "InactiveCaptureCam", agentRoleId: Role, isMain: out _);

            Assert.AreNotSame(expected: inactive, actual: resolved);
        }

        [Test]
        public void TryResolveMovableCamera_ExplicitInactiveName_DeniedAsNoCamera()
        {
            Camera inactive = NewCamera(name: "InactiveMovableCam");
            Mark(cam: inactive, role: "", allowMove: true);
            inactive.gameObject.SetActive(value: false);
            AgentCameraService service = new();

            bool ok = service.TryResolveMovableCamera(
                cameraName: "InactiveMovableCam", agentRoleId: Role, camera: out Camera resolved,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok);
            Assert.IsNull(anObject: resolved);
            Assert.AreEqual(expected: CameraMoveDenialReason.NoCamera, actual: denial.Reason);
        }

        [Test]
        public void TryApplyLook_SetsPosition_AndRejectsNoChange()
        {
            Camera cam = NewCamera(name: "MoveCam");
            AgentCameraService service = new();

            bool applied = service.TryApplyLook(camera: cam, px: 1f, py: 2f, pz: 3f, rx: null, ry: null, rz: null,
                lookAtTarget: null, errorCode: out string err);
            Assert.IsTrue(condition: applied);
            Assert.IsNull(anObject: err);
            Assert.AreEqual(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: cam.transform.position);

            bool noChange = service.TryApplyLook(camera: cam, px: null, py: null, pz: null, rx: null, ry: null,
                rz: null, lookAtTarget: null, errorCode: out string err2);
            Assert.IsFalse(condition: noChange);
            Assert.AreEqual(expected: "no_change", actual: err2);
        }

        [Test]
        public void TryApplyLook_ActiveTarget_RotatesFromFinalPosition()
        {
            Camera cam = NewCamera(name: "LookCamera");
            GameObject target = NewGameObject(name: "LookTarget");
            target.transform.position = new Vector3(x: 4f, y: 2f, z: 8f);
            AgentCameraService service = new();

            bool applied = service.TryApplyLook(
                camera: cam, px: 1f, py: 2f, pz: 3f, rx: null, ry: null, rz: null, lookAtTarget: target.name,
                errorCode: out string error);

            Assert.IsTrue(condition: applied);
            Assert.IsNull(anObject: error);
            Assert.AreEqual(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: cam.transform.position);
            Vector3 direction = (target.transform.position - cam.transform.position).normalized;
            Assert.Greater(arg1: Vector3.Dot(lhs: cam.transform.forward, rhs: direction), arg2: 0.999f);
        }

        [Test]
        public void TryApplyLook_MissingTarget_RestoresOriginalPosition()
        {
            Camera cam = NewCamera(name: "RestoreCamera");
            Vector3 originalPosition = new(x: 9f, y: 8f, z: 7f);
            cam.transform.position = originalPosition;
            AgentCameraService service = new();

            bool applied = service.TryApplyLook(
                camera: cam, px: 1f, py: 2f, pz: 3f, rx: null, ry: null, rz: null, lookAtTarget: "MissingLookTarget",
                errorCode: out string error);

            Assert.IsFalse(condition: applied);
            Assert.AreEqual(expected: "target_not_found", actual: error);
            Assert.AreEqual(expected: originalPosition, actual: cam.transform.position);
        }

        private static AgentCameraInfo Find(IReadOnlyList<AgentCameraInfo> cameras, string name)
        {
            foreach (AgentCameraInfo info in cameras)
                if (info.Name == name)
                    return info;

            return null;
        }
    }
}
