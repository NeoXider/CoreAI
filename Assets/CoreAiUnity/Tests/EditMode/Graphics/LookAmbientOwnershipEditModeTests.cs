using System;
using CoreAI.Look;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Engine-free contract of <see cref="LookAmbientOwnership"/>: claims nest, <see cref="LookAmbientOwnership.Changed"/>
    /// fires on the first claim and on the last release only, and a handle releases once. Linked into the
    /// portable suite, so it must never touch UnityEngine.
    /// </summary>
    public sealed class LookAmbientOwnershipEditModeTests
    {
        [Test]
        public void Claims_Nest_AndChangedFiresOnlyAtTheEdges()
        {
            LookAmbientOwnership ownership = new();
            int changes = 0;
            ownership.Changed += () => changes++;

            IDisposable dayCycle = ownership.Claim(owner: "day cycle");
            IDisposable weather = ownership.Claim(owner: "weather");

            Assert.IsTrue(condition: ownership.IsClaimed);
            Assert.AreEqual(expected: 1, actual: changes, message: "only the first claim changes the owner");
            CollectionAssert.AreEqual(expected: new[] { "day cycle", "weather" }, actual: ownership.Owners);

            dayCycle.Dispose();
            Assert.IsTrue(condition: ownership.IsClaimed, message: "one claim is still held");
            Assert.AreEqual(expected: 1, actual: changes);

            weather.Dispose();
            Assert.IsFalse(condition: ownership.IsClaimed);
            Assert.AreEqual(expected: 2, actual: changes, message: "the last release gives the ambient back");
        }

        [Test]
        public void DisposingAHandleTwice_ReleasesItOnce()
        {
            LookAmbientOwnership ownership = new();
            IDisposable first = ownership.Claim(owner: "day cycle");
            ownership.Claim(owner: "weather");

            first.Dispose();
            first.Dispose();

            Assert.IsTrue(condition: ownership.IsClaimed,
                message: "the second dispose must not release the other claim");
            CollectionAssert.AreEqual(expected: new[] { "weather" }, actual: ownership.Owners);
        }

        [Test]
        public void SkyReflectionScale_StartsAtOne_ClampsBelowZero_AndRaisesOnlyOnAChange()
        {
            LookAmbientOwnership ownership = new();
            int changes = 0;
            ownership.SkyReflectionScaleChanged += () => changes++;

            Assert.AreEqual(expected: 1f, actual: ownership.SkyReflectionScale);
            ownership.SetSkyReflectionScale(scale: 1f);
            Assert.AreEqual(expected: 0, actual: changes, message: "an equal value is not a change");

            ownership.SetSkyReflectionScale(scale: 0.25f);
            ownership.SetSkyReflectionScale(scale: -3f);
            ownership.SetSkyReflectionScale(scale: float.NaN);

            Assert.AreEqual(expected: 0f, actual: ownership.SkyReflectionScale);
            Assert.AreEqual(expected: 2, actual: changes,
                message: "0.25, then 0; NaN is 0 as well and changes nothing");
            Assert.IsFalse(condition: ownership.IsClaimed, message: "the scale is not a claim");
        }

        [Test]
        public void FogClaims_Nest_AndFogChangedFiresOnlyAtTheEdges()
        {
            LookAmbientOwnership ownership = new();
            int fogChanges = 0;
            ownership.FogChanged += () => fogChanges++;

            IDisposable world = ownership.ClaimFog(owner: "world fog");
            IDisposable weather = ownership.ClaimFog(owner: "weather");
            world.Dispose();
            world.Dispose();

            Assert.IsTrue(condition: ownership.IsFogClaimed, message: "one fog claim is still held");
            CollectionAssert.AreEqual(expected: new[] { "weather" }, actual: ownership.FogOwners);
            Assert.AreEqual(expected: 1, actual: fogChanges);
            weather.Dispose();
            Assert.IsFalse(condition: ownership.IsFogClaimed);
            Assert.AreEqual(expected: 2, actual: fogChanges, message: "the last release gives the fog back");
            Assert.Throws<ArgumentException>(() => ownership.ClaimFog(owner: ""));
        }

        [Test]
        public void TheFogAndTheAmbient_AreClaimedSeparately_NegativeTwin()
        {
            LookAmbientOwnership ownership = new();
            int ambientChanges = 0;
            int fogChanges = 0;
            ownership.Changed += () => ambientChanges++;
            ownership.FogChanged += () => fogChanges++;

            using (ownership.Claim(owner: "day cycle"))
            {
                Assert.IsTrue(condition: ownership.IsClaimed);
                Assert.IsFalse(condition: ownership.IsFogClaimed,
                    message: "a day cycle that drives the ambient does not own the fog");
            }

            using (ownership.ClaimFog(owner: "world fog"))
            {
                Assert.IsTrue(condition: ownership.IsFogClaimed);
                Assert.IsFalse(condition: ownership.IsClaimed, message: "a world's fog does not own the ambient");
            }

            Assert.AreEqual(expected: 2, actual: ambientChanges);
            Assert.AreEqual(expected: 2, actual: fogChanges);
        }

        [Test]
        public void AClaimNeedsAnOwner()
        {
            LookAmbientOwnership ownership = new();

            Assert.Throws<ArgumentException>(() => ownership.Claim(owner: ""));
            Assert.Throws<ArgumentException>(() => ownership.Claim(owner: null));
            Assert.IsFalse(condition: ownership.IsClaimed);
        }
    }
}
