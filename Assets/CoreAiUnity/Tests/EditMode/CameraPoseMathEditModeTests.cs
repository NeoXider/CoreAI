using System.Numerics;
using CoreAI.Vision;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins <see cref="CameraPoseMath"/>, the engine-free orbit and aim math behind <c>camera_look</c> and
    /// <c>camera_orbit</c>. No UnityEngine type is used, so the same file also runs outside the editor.
    /// </summary>
    [TestFixture]
    public sealed class CameraPoseMathEditModeTests
    {
        private const float Tolerance = 0.01f;

        [TestCase(arg: 0.28f)]
        [TestCase(arg: 0.5f)]
        public void StudPositionsScaleAndMirrorZInBothDirections(float scale)
        {
            Vector3 studs = new(x: 30f, y: 32f, z: 66f);
            Vector3 metres = new(x: 30f * scale, y: 32f * scale, z: -66f * scale);
            Assert.Less(arg1: Vector3.Distance(value1: metres,
                value2: CameraPoseMath.StudsToUnity(position: studs, metersPerStud: scale)), arg2: Tolerance);
            Assert.Less(arg1: Vector3.Distance(value1: studs,
                value2: CameraPoseMath.UnityToStuds(position: metres, metersPerStud: scale)), arg2: Tolerance);
        }

        [TestCase(arg1: 0f, arg2: 0f, arg3: 10f)]
        [TestCase(arg1: 45f, arg2: 30f, arg3: 20f)]
        [TestCase(arg1: 90f, arg2: 10f, arg3: 5f)]
        [TestCase(arg1: 135f, arg2: -20f, arg3: 7.5f)]
        [TestCase(arg1: 270f, arg2: 60f, arg3: 12f)]
        [TestCase(arg1: 359f, arg2: 89f, arg3: 3f)]
        public void OrbitPosition_DescribedBack_MatchesYawPitchDistance(float yaw, float pitch, float distance)
        {
            Vector3 pivot = new(x: 3f, y: 2f, z: -4f);

            Vector3 position = CameraPoseMath.OrbitPosition(pivot: pivot, yawDegrees: yaw, pitchDegrees: pitch,
                distance: distance);
            bool described = CameraPoseMath.TryDescribeOrbit(pivot: pivot, cameraPosition: position,
                yawDegrees: out float outYaw, pitchDegrees: out float outPitch,
                distance: out float outDistance);

            Assert.IsTrue(condition: described);
            Assert.AreEqual(expected: 0f, actual: CameraPoseMath.DeltaYaw(aDegrees: yaw, bDegrees: outYaw),
                delta: Tolerance, message: "yaw");
            Assert.AreEqual(expected: pitch, actual: outPitch, delta: Tolerance, message: "pitch");
            Assert.AreEqual(expected: distance, actual: outDistance, delta: Tolerance, message: "distance");
        }

        [Test]
        public void OrbitPosition_PositivePitch_IsAboveThePivot_AndYawZeroIsOnTheMinusZSide()
        {
            Vector3 pivot = Vector3.Zero;

            Vector3 above =
                CameraPoseMath.OrbitPosition(pivot: pivot, yawDegrees: 0f, pitchDegrees: 30f, distance: 10f);
            Vector3 level = CameraPoseMath.OrbitPosition(pivot: pivot, yawDegrees: 0f, pitchDegrees: 0f, distance: 10f);
            Vector3 east = CameraPoseMath.OrbitPosition(pivot: pivot, yawDegrees: 90f, pitchDegrees: 0f, distance: 10f);

            Assert.Greater(arg1: above.Y, arg2: 0f, message: "a positive pitch looks down from above");
            Assert.AreEqual(expected: -10f, actual: level.Z, delta: Tolerance,
                message: "yaw 0 looks along +Z, so the camera sits on -Z");
            Assert.AreEqual(expected: 0f, actual: level.Y, delta: Tolerance);
            Assert.AreEqual(expected: -10f, actual: east.X, delta: Tolerance,
                message: "yaw 90 looks along +X, so the camera sits on -X");
        }

        [Test]
        public void Forward_OfAnOrbit_PointsAtThePivot()
        {
            Vector3 pivot = new(x: 1f, y: 5f, z: 2f);
            Vector3 position =
                CameraPoseMath.OrbitPosition(pivot: pivot, yawDegrees: 200f, pitchDegrees: 40f, distance: 9f);

            Vector3 forward = CameraPoseMath.Forward(pitchDegrees: 40f, yawDegrees: 200f);
            Vector3 toPivot = Vector3.Normalize(value: pivot - position);

            Assert.AreEqual(expected: 1f, actual: Vector3.Dot(vector1: forward, vector2: toPivot), delta: 1e-4f);
        }

        [Test]
        public void TryAim_LooksAtThePoint()
        {
            Vector3 from = new(x: 0f, y: 10f, z: -10f);
            Vector3 to = Vector3.Zero;

            bool aimed = CameraPoseMath.TryAim(from: from, to: to, pitchDegrees: out float pitch,
                yawDegrees: out float yaw);

            Assert.IsTrue(condition: aimed);
            Assert.AreEqual(expected: 45f, actual: pitch, delta: Tolerance, message: "looking down at 45 degrees");
            Assert.AreEqual(expected: 0f, actual: CameraPoseMath.DeltaYaw(aDegrees: 0f, bDegrees: yaw),
                delta: Tolerance, message: "facing +Z");
            Assert.AreEqual(expected: 1f,
                actual: Vector3.Dot(vector1: CameraPoseMath.Forward(pitchDegrees: pitch, yawDegrees: yaw),
                    vector2: Vector3.Normalize(value: to - from)), delta: 1e-4f);
        }

        [Test]
        public void TryAim_SamePoint_HasNoDirection()
        {
            Vector3 point = new(x: 2f, y: 2f, z: 2f);

            Assert.IsFalse(condition: CameraPoseMath.TryAim(from: point, to: point, pitchDegrees: out float pitch,
                yawDegrees: out float yaw));
            Assert.AreEqual(expected: 0f, actual: pitch);
            Assert.AreEqual(expected: 0f, actual: yaw);
        }

        [Test]
        public void TryDescribeOrbit_CameraOnThePivot_ReportsFalseWithZeroDistance()
        {
            Vector3 pivot = new(x: 1f, y: 1f, z: 1f);

            bool described = CameraPoseMath.TryDescribeOrbit(pivot: pivot, cameraPosition: pivot, yawDegrees: out _,
                pitchDegrees: out _, distance: out float distance);

            Assert.IsFalse(condition: described);
            Assert.AreEqual(expected: 0f, actual: distance, delta: Tolerance);
        }

        [TestCase(arg1: 0f, arg2: 0f)]
        [TestCase(arg1: 360f, arg2: 0f)]
        [TestCase(arg1: -90f, arg2: 270f)]
        [TestCase(arg1: 450f, arg2: 90f)]
        [TestCase(arg1: -720f, arg2: 0f)]
        [TestCase(arg1: float.NaN, arg2: 0f)]
        public void NormalizeYaw_WrapsIntoZeroTo360(float input, float expected)
        {
            float normalized = CameraPoseMath.NormalizeYaw(yawDegrees: input);

            Assert.AreEqual(expected: expected, actual: normalized, delta: Tolerance);
            Assert.GreaterOrEqual(arg1: normalized, arg2: 0f);
            Assert.Less(arg1: normalized, arg2: 360f);
        }

        [TestCase(arg1: 350f, arg2: 10f, arg3: 20f)]
        [TestCase(arg1: 10f, arg2: 350f, arg3: -20f)]
        [TestCase(arg1: 0f, arg2: 180f, arg3: 180f)]
        public void DeltaYaw_IsTheShortestSignedTurn(float a, float b, float expected)
        {
            Assert.AreEqual(expected: expected, actual: CameraPoseMath.DeltaYaw(aDegrees: a, bDegrees: b),
                delta: Tolerance);
        }
    }
}
