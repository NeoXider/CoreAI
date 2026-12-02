using System.Collections.Generic;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Ownership rules of the free agent camera in <see cref="AgentCameraService"/>: an agent that moves "its own"
    /// camera and has none gets a new, disabled camera created on demand (never the player's camera), while the
    /// player's camera is refused and keeps its pose. Each rule is pinned with its negative twin.
    /// </summary>
    [TestFixture]
    public sealed class AgentFreeCameraOwnershipEditModeTests
    {
        private const string Role = "Agent";
        private readonly List<GameObject> _created = new();
        private readonly List<AgentCameraService> _services = new();

        [TearDown]
        public void TearDown()
        {
            foreach (AgentCameraService service in _services) service.Dispose();

            foreach (GameObject go in _created)
                if (go != null)
                    Object.DestroyImmediate(obj: go);

            _services.Clear();
            _created.Clear();
        }

        private AgentCameraService NewService(AgentCameraOptions options = null)
        {
            AgentCameraService service = new(options: options ?? AgentCameraOptions.CreateDefault(),
                readback: new FakeCameraFrameReadback(), rig: null, () => 0.0);
            _services.Add(item: service);
            return service;
        }

        private Camera NewPlayerCamera()
        {
            GameObject go = new(name: "PlayerCamera") { tag = "MainCamera" };
            _created.Add(item: go);
            go.transform.SetPositionAndRotation(position: new Vector3(x: 1f, y: 2f, z: 3f),
                rotation: Quaternion.Euler(x: 10f, y: 20f, z: 0f));
            return go.AddComponent<Camera>();
        }

        private Camera NewMarkedCamera(string name, string role, bool allowMove)
        {
            GameObject go = new(name: name);
            _created.Add(item: go);
            Camera camera = go.AddComponent<Camera>();
            go.AddComponent<CoreAiAgentCamera>().SetConfigurationForTests(role: role, move: allowMove);
            return camera;
        }

        [Test]
        public void EmptyName_NoMarkedCamera_CreatesAFreeCamera_ThatIsNotThePlayerCamera()
        {
            Camera player = NewPlayerCamera();
            AgentCameraService service = NewService();
            Camera main = Camera.main;

            bool ok = service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role, camera: out Camera free,
                denial: out CameraMoveDenial denial);

            Assert.IsTrue(condition: ok, message: denial.Message);
            Assert.IsNotNull(anObject: free);
            Assert.AreNotSame(expected: player, actual: free,
                message: "the free camera is a new camera, never the player's");
            Assert.AreNotSame(expected: Camera.main, actual: free,
                message: "the free camera never becomes Camera.main");
            Assert.IsFalse(condition: free.enabled, message: "disabled, so it never draws to the screen");
            Assert.IsTrue(condition: free.CompareTag(tag: "Untagged"));
            Assert.IsTrue(condition: service.IsFreeCamera(camera: free));
            CoreAiAgentCamera marker = free.GetComponent<CoreAiAgentCamera>();
            Assert.IsNotNull(anObject: marker);
            Assert.IsTrue(condition: marker.IsMovableBy(roleId: Role));
            if (main != null)
            {
                Assert.Less(arg1: Vector3.Distance(a: main.transform.position, b: free.transform.position),
                    arg2: 0.001f,
                    message: "the free camera starts at the main camera's pose");
                // WHY: Quaternion.Angle reports 0 for anything under about 0.16 degrees, so it cannot hold 0.01.
                CameraAimAssert.SameDirection(actual: free.transform.forward, expected: main.transform.forward,
                    toleranceDegrees: 0.01,
                    message: "the free camera starts with the main camera's heading");
                CameraAimAssert.SameDirection(actual: free.transform.up, expected: main.transform.up,
                    toleranceDegrees: 0.01,
                    message: "the free camera starts with the main camera's roll");
            }
        }

        [Test]
        public void MainName_ThePlayerCameraIsRefused_AndNoFreeCameraIsCreated()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService();
            Camera main = Camera.main;
            Assert.IsNotNull(anObject: main, message: "the fixture's player camera is tagged MainCamera");
            Vector3 before = main.transform.position;

            bool ok = service.TryResolveMovableCamera(cameraName: "main", agentRoleId: Role, camera: out Camera camera,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok, message: "the player's camera must never be movable");
            Assert.IsNull(anObject: camera);
            Assert.AreEqual(expected: CameraMoveDenialReason.NotMarked, actual: denial.Reason);
            StringAssert.Contains(expected: "'agent'", actual: denial.Message,
                message: "the refusal names the next step");
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out _),
                message: "refusing main creates nothing");
            Assert.AreEqual(expected: before, actual: main.transform.position);
        }

        [Test]
        public void FreeCameraSwitchedOff_EmptyName_FallsBackToTheRefusal()
        {
            NewPlayerCamera();
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.AllowFreeCamera = false;
            AgentCameraService service = NewService(options: options);

            bool ok = service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role, camera: out Camera camera,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok);
            Assert.IsNull(anObject: camera);
            Assert.AreEqual(expected: CameraMoveDenialReason.NotMarked, actual: denial.Reason);
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: true, camera: out _),
                message: "no free camera when the game turned it off");
        }

        [Test]
        public void FreeCameraSwitchedOff_FreeName_IsRefusedAsDisabled()
        {
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.AllowFreeCamera = false;
            AgentCameraService service = NewService(options: options);

            bool ok = service.TryResolveMovableCamera(cameraName: "free", agentRoleId: Role, camera: out _,
                denial: out CameraMoveDenial denial);

            Assert.IsFalse(condition: ok);
            Assert.AreEqual(expected: CameraMoveDenialReason.FreeCameraDisabled, actual: denial.Reason);
        }

        [Test]
        public void FreeCamera_IsPerRole_AndAnotherRoleCannotMoveIt()
        {
            AgentCameraService service = NewService();
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: "Agent",
                camera: out Camera agentCam, denial: out _));
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: "Creator",
                camera: out Camera creatorCam, denial: out _));

            bool ok = service.TryResolveMovableCamera(cameraName: agentCam.name, agentRoleId: "Creator",
                camera: out _,
                denial: out CameraMoveDenial denial);

            Assert.AreNotSame(expected: agentCam, actual: creatorCam,
                message: "each role gets its own free camera");
            Assert.IsFalse(condition: ok, message: "one role may not take another role's free camera");
            Assert.AreEqual(expected: CameraMoveDenialReason.WrongRole, actual: denial.Reason);
        }

        [Test]
        public void SecondRequest_ReusesTheSameFreeCamera()
        {
            AgentCameraService service = NewService();

            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role,
                camera: out Camera first, denial: out _));
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "agent", agentRoleId: Role,
                camera: out Camera second, denial: out _));
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "free", agentRoleId: Role,
                camera: out Camera third, denial: out _));

            Assert.AreSame(expected: first, actual: second);
            Assert.AreSame(expected: first, actual: third);
        }

        [Test]
        public void DesignerMarkedCamera_WinsOverTheFreeCamera()
        {
            Camera drone = NewMarkedCamera(name: "DroneCam", role: Role, allowMove: true);
            AgentCameraService service = NewService();

            bool ok = service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role, camera: out Camera camera,
                denial: out _);

            Assert.IsTrue(condition: ok);
            Assert.AreSame(expected: drone, actual: camera);
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out _),
                message: "a marked camera needs no free camera");
        }

        [Test]
        public void CaptureOnlyMarkedCamera_EmptyNameIsRefused_FreeNameMovesAFreeCamera()
        {
            Camera captureOnly = NewMarkedCamera(name: "FixedCam", role: Role, allowMove: false);
            AgentCameraService service = NewService();

            bool emptyOk = service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role, camera: out _,
                denial: out CameraMoveDenial denial);
            bool freeOk = service.TryResolveMovableCamera(cameraName: "free", agentRoleId: Role,
                camera: out Camera free, denial: out _);

            Assert.IsFalse(condition: emptyOk, message: "the designer made the agent's camera capture-only");
            Assert.AreEqual(expected: CameraMoveDenialReason.MovementDisabled, actual: denial.Reason);
            StringAssert.Contains(expected: "'free'", actual: denial.Message);
            Assert.IsTrue(condition: freeOk);
            Assert.AreNotSame(expected: captureOnly, actual: free);
        }

        [Test]
        public void CaptureResolution_EmptyName_UsesTheMainCameraUntilTheAgentHasAFreeCamera()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService();
            Camera main = Camera.main;

            Camera before =
                service.ResolveCaptureCamera(cameraName: "", agentRoleId: Role, isMain: out bool beforeIsMain);
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role,
                camera: out Camera free, denial: out _));
            Camera after =
                service.ResolveCaptureCamera(cameraName: "", agentRoleId: Role, isMain: out bool afterIsMain);

            Assert.AreSame(expected: main, actual: before, message: "capturing alone never creates a camera");
            Assert.IsTrue(condition: beforeIsMain);
            Assert.AreSame(expected: free, actual: after,
                message: "once the agent moved its own camera, an empty name captures it");
            Assert.IsFalse(condition: afterIsMain);
        }

        [Test]
        public void CaptureResolution_AgentName_CreatesTheFreeCamera()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService();

            Camera agent =
                service.ResolveCaptureCamera(cameraName: "agent", agentRoleId: Role, isMain: out bool isMain);

            Assert.IsNotNull(anObject: agent);
            Assert.IsTrue(condition: service.IsFreeCamera(camera: agent));
            Assert.IsFalse(condition: isMain);
        }

        [Test]
        public void CaptureResolution_MainName_NeverResolvesTheFreeCamera()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService();
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role,
                camera: out Camera free, denial: out _));

            Camera resolved =
                service.ResolveCaptureCamera(cameraName: "main", agentRoleId: Role, isMain: out bool isMain);

            Assert.AreNotSame(expected: free, actual: resolved);
            Assert.IsTrue(condition: isMain);
        }

        [Test]
        public void ListCameras_ReportsTheFreeCameraAsFreeAndMovable()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService();
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role,
                camera: out Camera free, denial: out _));

            IReadOnlyList<AgentCameraInfo> cameras = service.ListCameras(agentRoleId: Role);

            AgentCameraInfo freeInfo = null;
            AgentCameraInfo playerInfo = null;
            foreach (AgentCameraInfo info in cameras)
                if (info.Name == free.name)
                    freeInfo = info;
                else if (info.Name == "PlayerCamera") playerInfo = info;

            Assert.IsNotNull(anObject: freeInfo, message: "the free camera is listed");
            Assert.IsTrue(condition: freeInfo.IsFree);
            Assert.IsTrue(condition: freeInfo.Movable);
            Assert.IsNotNull(anObject: playerInfo);
            Assert.IsFalse(condition: playerInfo.IsFree);
            Assert.IsFalse(condition: playerInfo.Movable);
        }

        [Test]
        public void Dispose_DestroysTheFreeCameras()
        {
            AgentCameraService service = new(options: AgentCameraOptions.CreateDefault(),
                readback: new FakeCameraFrameReadback(), rig: null,
                () => 0.0);
            Assert.IsTrue(condition: service.TryResolveMovableCamera(cameraName: "", agentRoleId: Role,
                camera: out Camera free, denial: out _));

            service.Dispose();

            Assert.IsTrue(condition: free == null,
                message: "the free camera's GameObject is destroyed with the service");
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out _));
        }
    }
}
