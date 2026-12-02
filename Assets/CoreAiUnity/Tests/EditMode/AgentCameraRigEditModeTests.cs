using System.Collections.Generic;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <see cref="AgentCameraRig"/> on real transforms: orbit poses match the requested yaw, pitch and distance within
    /// 0.01, look aims at objects and points, the field of view is clamped to <see cref="AgentCameraOptions"/>, and
    /// every refusal leaves the camera exactly where it was.
    /// </summary>
    [TestFixture]
    public sealed class AgentCameraRigEditModeTests
    {
        private const float Tolerance = 0.01f;
        private readonly List<GameObject> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _created)
                if (go != null)
                    Object.DestroyImmediate(obj: go);

            _created.Clear();
        }

        private Camera NewCamera(Vector3 position)
        {
            GameObject go = new(name: "RigTestCamera");
            _created.Add(item: go);
            go.transform.position = position;
            return go.AddComponent<Camera>();
        }

        private static void AssertOrbitPose(Camera camera, Vector3 pivot, float yaw, float pitch, float distance)
        {
            Transform t = camera.transform;
            Vector3 offset = t.position - pivot;
            Assert.AreEqual(expected: distance, actual: offset.magnitude, delta: Tolerance,
                message: "distance from the pivot");
            CameraAimAssert.LooksAt(camera: t, point: pivot, toleranceDegrees: Tolerance,
                message: "the camera looks at the pivot");
            Assert.AreEqual(expected: 0f, actual: Mathf.DeltaAngle(current: yaw, target: t.eulerAngles.y),
                delta: Tolerance, message: "yaw");
            Assert.AreEqual(expected: 0f, actual: Mathf.DeltaAngle(current: pitch, target: t.eulerAngles.x),
                delta: Tolerance, message: "pitch");
            Assert.AreEqual(expected: 0f, actual: Mathf.DeltaAngle(current: 0f, target: t.eulerAngles.z),
                delta: Tolerance, message: "no roll");
        }

        [Test]
        public void AimCheck_ResolvesAnglesBelowWhatVector3AngleCanReport()
        {
            const double tiny = 0.005;
            double radians = tiny * System.Math.PI / 180.0;
            Vector3 forward = new(x: 0f, y: 0f, z: 1f);
            Vector3 nudged = new(x: (float)System.Math.Sin(a: radians), y: 0f, z: (float)System.Math.Cos(d: radians));

            Assert.AreEqual(expected: tiny, actual: CameraAimAssert.AngleDegrees(a: forward, b: nudged), delta: 1e-4,
                message: "a 0.005 degree aim error is measured, not rounded to 0 or 0.0198");
            Assert.AreEqual(expected: 0.0, actual: CameraAimAssert.AngleDegrees(a: forward, b: forward * 6f),
                delta: 1e-9);
            Assert.AreEqual(expected: 90.0, actual: CameraAimAssert.AngleDegrees(a: forward, b: Vector3.up),
                delta: 1e-9);
            Assert.AreEqual(expected: 180.0, actual: CameraAimAssert.AngleDegrees(a: forward, b: -forward),
                delta: 1e-9);
            Assert.IsNaN(aDouble: CameraAimAssert.AngleDegrees(a: forward, b: Vector3.zero),
                message: "no direction never passes a bound");
        }

        [TestCase(arg1: 0f, arg2: 0f, arg3: 10f)]
        [TestCase(arg1: 45f, arg2: 30f, arg3: 20f)]
        [TestCase(arg1: 135f, arg2: -20f, arg3: 6f)]
        [TestCase(arg1: 300f, arg2: 75f, arg3: 4f)]
        public void Orbit_AroundAPoint_PoseMatchesTheRequest(float yaw, float pitch, float distance)
        {
            Camera camera = NewCamera(position: new Vector3(x: 9f, y: 9f, z: 9f));
            Vector3 pivot = new(x: 2f, y: 1f, z: -3f);
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Orbit(camera: camera, request: new CameraOrbitRequest
            {
                TargetX = pivot.x, TargetY = pivot.y, TargetZ = pivot.z, Yaw = yaw, Pitch = pitch, Distance = distance
            });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.IsTrue(condition: result.IsOrbit);
            Assert.AreEqual(expected: 0f, actual: CameraPoseMath.DeltaYaw(aDegrees: yaw, bDegrees: result.Yaw),
                delta: Tolerance);
            Assert.AreEqual(expected: pitch, actual: result.Pitch, delta: Tolerance);
            Assert.AreEqual(expected: distance, actual: result.Distance, delta: Tolerance);
            AssertOrbitPose(camera: camera, pivot: pivot, yaw: yaw, pitch: pitch, distance: distance);
        }

        [Test]
        public void Orbit_AroundAnObject_CirclesItsRenderedCentre()
        {
            GameObject build = new(name: "BlockBuild");
            _created.Add(item: build);
            GameObject block = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
            block.transform.SetParent(parent: build.transform, worldPositionStays: false);
            block.transform.localPosition = new Vector3(x: 5f, y: 1f, z: 0f);
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 5f, z: -10f));
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Orbit(camera: camera,
                request: new CameraOrbitRequest { Target = "BlockBuild", Yaw = 90f, Pitch = 30f, Distance = 8f });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: "BlockBuild", actual: result.TargetName);
            Assert.Less(arg1: Vector3.Distance(a: new Vector3(x: 5f, y: 1f, z: 0f), b: result.TargetPoint),
                arg2: 0.001f,
                message: "the pivot is the centre of what the object renders, not its empty root");
            AssertOrbitPose(camera: camera, pivot: result.TargetPoint, yaw: 90f, pitch: 30f, distance: 8f);
        }

        [Test]
        public void Orbit_OmittedValues_KeepTheCurrentAngleAndDistance()
        {
            Vector3 start = new(x: 0f, y: 10f, z: -10f);
            Camera camera = NewCamera(position: start);
            AgentCameraRig rig = new();

            CameraRigResult result =
                rig.Orbit(camera: camera, request: new CameraOrbitRequest { TargetX = 0f, TargetY = 0f, TargetZ = 0f });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: 0f, actual: CameraPoseMath.DeltaYaw(aDegrees: 0f, bDegrees: result.Yaw),
                delta: Tolerance);
            Assert.AreEqual(expected: 45f, actual: result.Pitch, delta: Tolerance);
            Assert.AreEqual(expected: start.magnitude, actual: result.Distance, delta: Tolerance);
            Assert.Less(arg1: Vector3.Distance(a: start, b: camera.transform.position), arg2: 0.001f,
                message: "only the aim changed");
        }

        [Test]
        public void Orbit_WithoutATarget_KeepsCirclingTheLastPivot()
        {
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 0f, z: -5f));
            Vector3 pivot = new(x: 1f, y: 0f, z: 1f);
            AgentCameraRig rig = new();
            Assert.IsTrue(condition: rig.Orbit(camera: camera, request: new CameraOrbitRequest
            {
                TargetX = pivot.x, TargetY = pivot.y, TargetZ = pivot.z, Yaw = 0f, Pitch = 10f, Distance = 6f
            }).Ok);

            CameraRigResult second = rig.Orbit(camera: camera, request: new CameraOrbitRequest { Yaw = 90f });

            Assert.IsTrue(condition: second.Ok, message: second.Message);
            AssertOrbitPose(camera: camera, pivot: pivot, yaw: 90f, pitch: 10f, distance: 6f);
        }

        [Test]
        public void Orbit_ManyStepsWithoutATarget_NeverDriftOffThePivot()
        {
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 0f, z: -5f));
            Vector3 pivot = new(x: 1f, y: 0f, z: 1f);
            AgentCameraRig rig = new();
            Assert.IsTrue(condition: rig.Orbit(camera: camera, request: new CameraOrbitRequest
            {
                TargetX = pivot.x, TargetY = pivot.y, TargetZ = pivot.z, Yaw = 0f, Pitch = 10f, Distance = 6f
            }).Ok);

            // WHY: pitch and distance are re-measured from the camera position on every step, so a rounding error
            // that fed back into the next step would accumulate here; the pivot itself is kept, never re-derived.
            for (int step = 1; step <= 200; step++)
            {
                float yaw = step * 37 % 360;
                CameraRigResult result = rig.Orbit(camera: camera, request: new CameraOrbitRequest { Yaw = yaw });

                Assert.IsTrue(condition: result.Ok, message: result.Message);
                Assert.AreEqual(expected: pivot, actual: result.TargetPoint,
                    message: $"step {step} keeps the remembered pivot");
                AssertOrbitPose(camera: camera, pivot: pivot, yaw: yaw, pitch: 10f, distance: 6f);
            }
        }

        [Test]
        public void Orbit_AfterALookAtAPoint_CirclesThatPoint()
        {
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 0f, z: -5f));
            Vector3 point = new(x: 2f, y: 0f, z: 2f);
            AgentCameraRig rig = new();
            Assert.IsTrue(condition: rig.Look(camera: camera, request: new CameraLookRequest
            {
                TargetX = point.x, TargetY = point.y, TargetZ = point.z
            }).Ok);

            CameraRigResult orbit = rig.Orbit(camera: camera,
                request: new CameraOrbitRequest { Yaw = 180f, Pitch = 15f, Distance = 4f });

            Assert.IsTrue(condition: orbit.Ok, message: orbit.Message);
            AssertOrbitPose(camera: camera, pivot: point, yaw: 180f, pitch: 15f, distance: 4f);
        }

        [Test]
        public void Orbit_WithoutAnyTargetEver_IsRefused_AndTheCameraStays()
        {
            Camera camera = NewCamera(position: new Vector3(x: 3f, y: 4f, z: 5f));
            Quaternion rotation = camera.transform.rotation;
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Orbit(camera: camera, request: new CameraOrbitRequest { Yaw = 90f });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "no_target", actual: result.ErrorCode);
            StringAssert.Contains(expected: "target", actual: result.Message);
            Assert.AreEqual(expected: new Vector3(x: 3f, y: 4f, z: 5f), actual: camera.transform.position);
            Assert.AreEqual(expected: rotation, actual: camera.transform.rotation);
        }

        [TestCase(120f, 30f, 89f, 30f)]
        [TestCase(-120f, 5000f, -89f, 1000f)]
        [TestCase(20f, 0f, 20f, 0.5f)]
        public void Orbit_ClampsPitchAndDistance(float pitch, float distance, float expectedPitch,
            float expectedDistance)
        {
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 0f, z: -5f));
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Orbit(camera: camera, request: new CameraOrbitRequest
            {
                TargetX = 0f, TargetY = 0f, TargetZ = 0f, Yaw = 0f, Pitch = pitch, Distance = distance
            });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: expectedPitch, actual: result.Pitch, delta: Tolerance);
            Assert.AreEqual(expected: expectedDistance, actual: result.Distance, delta: Tolerance);
        }

        [Test]
        public void Orbit_PartialPoint_IsRefused()
        {
            Camera camera = NewCamera(position: new Vector3(x: 1f, y: 1f, z: 1f));
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Orbit(camera: camera,
                request: new CameraOrbitRequest { TargetX = 0f, TargetZ = 0f });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "invalid_target", actual: result.ErrorCode);
            Assert.AreEqual(expected: new Vector3(x: 1f, y: 1f, z: 1f), actual: camera.transform.position);
        }

        [Test]
        public void Orbit_MissingObject_IsRefused_AndTheCameraStays()
        {
            Camera camera = NewCamera(position: new Vector3(x: 1f, y: 2f, z: 3f));
            AgentCameraRig rig = new();

            CameraRigResult result =
                rig.Orbit(camera: camera, request: new CameraOrbitRequest { Target = "NoSuchObject_P16", Yaw = 10f });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "target_not_found", actual: result.ErrorCode);
            Assert.AreEqual(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: camera.transform.position);
        }

        [Test]
        public void Orbit_UsesTheInjectedTargetResolver()
        {
            FixedCameraTargetResolver targets =
                new(target: new CameraTarget(name: "Castle", point: new Vector3(x: 7f, y: 0f, z: 7f), radius: 2f));
            AgentCameraRig rig = new(options: AgentCameraOptions.CreateDefault(), targets: targets);
            Camera camera = NewCamera(position: new Vector3(x: 0f, y: 0f, z: 0f));

            CameraRigResult result = rig.Orbit(camera: camera,
                request: new CameraOrbitRequest { Target = "Castle", Yaw = 180f, Pitch = 0f, Distance = 3f });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            CollectionAssert.AreEqual(expected: new[] { "Castle" }, actual: targets.Requested);
            AssertOrbitPose(camera: camera, pivot: new Vector3(x: 7f, y: 0f, z: 7f), yaw: 180f, pitch: 0f,
                distance: 3f);
        }

        [Test]
        public void Look_PointTarget_AimsAtThePointFromTheNewPosition()
        {
            Camera camera = NewCamera(position: Vector3.zero);
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Look(camera: camera, request: new CameraLookRequest
            {
                PositionX = 0f, PositionY = 10f, PositionZ = -10f, TargetX = 0f, TargetY = 0f, TargetZ = 0f
            });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.IsTrue(condition: result.HasTarget);
            Assert.AreEqual(expected: new Vector3(x: 0f, y: 10f, z: -10f), actual: camera.transform.position);
            CameraAimAssert.LooksAt(camera: camera.transform, point: Vector3.zero, toleranceDegrees: Tolerance);
        }

        [Test]
        public void Look_PartialPoint_IsRefused_AndTheCameraStays()
        {
            Camera camera = NewCamera(position: new Vector3(x: 4f, y: 4f, z: 4f));
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Look(camera: camera,
                request: new CameraLookRequest { PositionX = 1f, TargetY = 0f });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "invalid_target", actual: result.ErrorCode);
            Assert.AreEqual(expected: new Vector3(x: 4f, y: 4f, z: 4f), actual: camera.transform.position);
        }

        [Test]
        public void Look_TargetAtTheCameraPosition_IsRefused()
        {
            Camera camera = NewCamera(position: new Vector3(x: 2f, y: 2f, z: 2f));
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Look(camera: camera,
                request: new CameraLookRequest { TargetX = 2f, TargetY = 2f, TargetZ = 2f });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "invalid_target", actual: result.ErrorCode);
        }

        [Test]
        public void Look_ObjectTarget_WinsOverThePoint()
        {
            GameObject target = new(name: "RigLookTarget");
            _created.Add(item: target);
            target.transform.position = new Vector3(x: 10f, y: 0f, z: 0f);
            Camera camera = NewCamera(position: Vector3.zero);
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Look(camera: camera, request: new CameraLookRequest
            {
                LookAt = "RigLookTarget", TargetX = -10f, TargetY = 0f, TargetZ = 0f
            });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: "RigLookTarget", actual: result.TargetName);
            CameraAimAssert.SameDirection(actual: camera.transform.forward, expected: Vector3.right,
                toleranceDegrees: Tolerance,
                message: "the camera looks at the object, not the point");
        }

        [TestCase(arg1: 5f, arg2: 10f)]
        [TestCase(arg1: 60f, arg2: 60f)]
        [TestCase(arg1: 170f, arg2: 120f)]
        public void Look_FieldOfView_IsClampedToTheDefaultRange(float requested, float expected)
        {
            Camera camera = NewCamera(position: Vector3.zero);
            AgentCameraRig rig = new();

            CameraRigResult result =
                rig.Look(camera: camera, request: new CameraLookRequest { FieldOfView = requested });

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: expected, actual: camera.fieldOfView, delta: Tolerance);
        }

        [Test]
        public void Look_FieldOfView_FollowsTheConfiguredRange()
        {
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.MinFieldOfView = 30f;
            options.MaxFieldOfView = 50f;
            Camera camera = NewCamera(position: Vector3.zero);
            AgentCameraRig rig = new(options: options, targets: null);

            Assert.IsTrue(condition: rig.Look(camera: camera, request: new CameraLookRequest { FieldOfView = 90f }).Ok);
            Assert.AreEqual(expected: 50f, actual: camera.fieldOfView, delta: Tolerance);
            Assert.IsTrue(condition: rig.Orbit(camera: camera, request: new CameraOrbitRequest
            {
                TargetX = 0f, TargetY = 0f, TargetZ = 5f, FieldOfView = 10f
            }).Ok);
            Assert.AreEqual(expected: 30f, actual: camera.fieldOfView, delta: Tolerance);
        }

        [Test]
        public void Look_NothingToChange_IsRefused()
        {
            Camera camera = NewCamera(position: Vector3.one);
            AgentCameraRig rig = new();

            CameraRigResult result = rig.Look(camera: camera, request: new CameraLookRequest());

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "no_change", actual: result.ErrorCode);
        }
    }
}
