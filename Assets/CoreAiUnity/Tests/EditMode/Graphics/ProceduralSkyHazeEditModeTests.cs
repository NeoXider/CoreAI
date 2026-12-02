using System;
using CoreAI.Look;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Engine-free contract of <see cref="ProceduralSkyHaze"/>: the ground colour it returns makes the procedural sky
    /// below the horizon equal the haze above it at any sun position, the view further down stays close to the haze,
    /// the old fixed ground colour does not (twin: the brown floor), the haze is pale blue at noon, warmer at dusk and
    /// dark after sunset, and the result is finite for any sun; the twilight sky is blue from late afternoon to
    /// nightfall where the authored one turns olive (twin), and keeps the authored sky by day. Engine-free like the
    /// class it tests: it must never touch UnityEngine.
    /// </summary>
    public sealed class ProceduralSkyHazeEditModeTests
    {
        private const float TintR = 0.52f;
        private const float TintG = 0.58f;
        private const float TintB = 0.66f;
        private const float Thickness = 0.9f;

        [TestCase(arg: 70f)]
        [TestCase(arg: 40f)]
        [TestCase(arg: 15f)]
        [TestCase(arg: 4f)]
        public void TheGroundColour_ContinuesTheHazeBelowTheHorizon(float sunDegrees)
        {
            Sun(degrees: sunDegrees, x: out float x, y: out float y, z: out float z);
            ProceduralSkyHaze.HorizonHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, red: out float hazeR, green: out float hazeG,
                blue: out float hazeB);
            ProceduralSkyHaze.GroundColorMatchingHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG,
                tintB: TintB, atmosphereThickness: Thickness, red: out float groundR,
                green: out float groundG, blue: out float groundB);
            Below(sunX: x, sunY: y, sunZ: z, elevation: ProceduralSkyHaze.GroundElevation, groundR: groundR,
                groundG: groundG, groundB: groundB, red: out float r, green: out float g,
                blue: out float b);
            Assert.AreEqual(expected: hazeR, actual: r, delta: hazeR * 0.03f + 0.002f,
                message: "red just below the horizon is the haze's");
            Assert.AreEqual(expected: hazeG, actual: g, delta: hazeG * 0.03f + 0.002f,
                message: "green just below the horizon is the haze's");
            Assert.AreEqual(expected: hazeB, actual: b, delta: hazeB * 0.03f + 0.002f,
                message: "blue just below the horizon is the haze's");
            Below(sunX: x, sunY: y, sunZ: z, elevation: -0.3f, groundR: groundR, groundG: groundG, groundB: groundB,
                red: out float deepR, green: out float deepG, blue: out float deepB);
            Assert.AreEqual(expected: hazeG, actual: deepG, delta: hazeG * 0.12f + 0.002f,
                message: "seventeen degrees down it is still about the haze");
            Assert.AreEqual(expected: hazeB, actual: deepB, delta: hazeB * 0.12f + 0.002f);
            Assert.AreEqual(expected: hazeR, actual: deepR, delta: hazeR * 0.12f + 0.002f);
        }

        [Test]
        public void TheOldFixedGroundColour_DrawsADarkBrownFloorUnderTheHaze_NegativeTwin()
        {
            Sun(degrees: 40f, x: out float x, y: out float y, z: out float z);
            ProceduralSkyHaze.HorizonHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, red: out float hazeR, green: out float hazeG,
                blue: out float hazeB);
            // sRGB (0.38, 0.36, 0.34), the profile's ground colour, in linear.
            Below(sunX: x, sunY: y, sunZ: z, elevation: ProceduralSkyHaze.GroundElevation, groundR: 0.1195f,
                groundG: 0.107f, groundB: 0.0953f, red: out float r, green: out float g,
                blue: out float b);
            Assert.Less(arg1: g, arg2: hazeG * 0.6f, message: "the fixed ground colour is far darker than the haze");
            Assert.Greater(arg1: r / Math.Max(val1: b, val2: 1e-4f), arg2: hazeR / hazeB * 1.3f,
                message: "and warmer: a brown floor under a blue haze");
        }

        [Test]
        public void TheHaze_IsPaleBlueAtNoon_WarmerAtDusk_AndDarkAtNight()
        {
            Sun(degrees: 60f, x: out float x, y: out float y, z: out float z);
            ProceduralSkyHaze.HorizonHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, red: out float noonR, green: out float noonG,
                blue: out float noonB);
            Assert.GreaterOrEqual(arg1: noonB, arg2: noonR, message: "the noon haze is bluish");
            Assert.Greater(arg1: noonG, arg2: 0.3f, message: "and bright");
            Sun(degrees: 2f, x: out x, y: out y, z: out z);
            ProceduralSkyHaze.HorizonHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, red: out float duskR, green: out float duskG,
                blue: out float duskB);
            Assert.Greater(arg1: duskR / duskB, arg2: noonR / noonB * 1.2f, message: "the dusk haze is warmer");
            Sun(degrees: -25f, x: out x, y: out y, z: out z);
            ProceduralSkyHaze.HorizonHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, red: out float nightR, green: out float nightG,
                blue: out float nightB);
            Assert.Less(arg1: nightG, arg2: noonG * 0.1f, message: "long after sunset the horizon is dark");
        }

        // WHY these suns: Lighting's sun at the default latitude at 17:30, 18:00, 18:36 and 19:15.
        [TestCase(arg: 5.6f)]
        [TestCase(arg: 0f)]
        [TestCase(arg: -6.7f)]
        [TestCase(arg: -13.9f)]
        public void TheTwilightSky_IsBlueNeverOlive_FromLateAfternoonToNightfall(float sunDegrees)
        {
            Sun(degrees: sunDegrees, x: out float x, y: out float y, z: out float z);
            ProceduralSkyHaze.TwilightSky(sunY: y, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: Thickness, skyTintR: out float r, skyTintG: out float g, skyTintB: out float b,
                skyThickness: out float thickness);
            Assert.LessOrEqual(
                arg1: GreenOverBlue(sunX: x, sunY: y, sunZ: z, tintR: r, tintG: g, tintB: b, thickness: thickness),
                arg2: 0f,
                message: "no ray above the horizon band has more green than blue");
        }

        [Test]
        public void TheAuthoredSky_IsOliveAtDusk_NegativeTwin()
        {
            Sun(degrees: -6.7f, x: out float x, y: out float y, z: out float z);
            Assert.Greater(
                arg1: GreenOverBlue(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG, tintB: TintB,
                    thickness: Thickness), arg2: 0f,
                message: "without the twilight sky the sky over the horizon band is olive at 18:36");
        }

        [Test]
        public void TheTwilightSky_KeepsTheAuthoredSkyByDay_AndNeverThickensTheAtmosphere()
        {
            ProceduralSkyHaze.TwilightSky(sunY: ProceduralSkyHaze.TwilightFrom + 0.01f, tintR: TintR, tintG: TintG,
                tintB: TintB, atmosphereThickness: Thickness,
                skyTintR: out float dayR, skyTintG: out float dayG, skyTintB: out float dayB,
                skyThickness: out float dayThickness);
            Assert.AreEqual(expected: TintR, actual: dayR, delta: 1e-6f);
            Assert.AreEqual(expected: TintG, actual: dayG, delta: 1e-6f);
            Assert.AreEqual(expected: TintB, actual: dayB, delta: 1e-6f);
            Assert.AreEqual(expected: Thickness, actual: dayThickness, delta: 1e-6f,
                message: "the day sky is the authored one");

            ProceduralSkyHaze.TwilightSky(sunY: ProceduralSkyHaze.TwilightFull, tintR: TintR, tintG: TintG,
                tintB: TintB, atmosphereThickness: Thickness,
                skyTintR: out float duskR, skyTintG: out float duskG, skyTintB: out float duskB,
                skyThickness: out float duskThickness);
            Assert.AreEqual(expected: ProceduralSkyHaze.TwilightTintR, actual: duskR, delta: 1e-6f);
            Assert.AreEqual(expected: ProceduralSkyHaze.TwilightTintG, actual: duskG, delta: 1e-6f);
            Assert.AreEqual(expected: ProceduralSkyHaze.TwilightTintB, actual: duskB, delta: 1e-6f);
            Assert.AreEqual(expected: ProceduralSkyHaze.TwilightThickness, actual: duskThickness, delta: 1e-6f,
                message: "twilight just under the horizon");

            ProceduralSkyHaze.TwilightSky(sunY: -0.5f, tintR: TintR, tintG: TintG, tintB: TintB,
                atmosphereThickness: 0.1f, skyTintR: out float _, skyTintG: out float _, skyTintB: out float _,
                skyThickness: out float thin);
            Assert.AreEqual(expected: 0.1f, actual: thin, delta: 1e-6f,
                message: "an atmosphere authored thinner than the night one is kept");
        }

        [Test]
        public void AnySun_GivesAFiniteGroundColourWithinItsLimit()
        {
            for (float degrees = -90f; degrees <= 90f; degrees += 7.5f)
            {
                Sun(degrees: degrees, x: out float x, y: out float y, z: out float z);
                ProceduralSkyHaze.GroundColorMatchingHaze(sunX: x, sunY: y, sunZ: z, tintR: TintR, tintG: TintG,
                    tintB: TintB, atmosphereThickness: Thickness, red: out float r,
                    green: out float g, blue: out float b);
                foreach (float channel in new[] { r, g, b })
                {
                    Assert.IsFalse(condition: float.IsNaN(f: channel) || float.IsInfinity(f: channel),
                        message: degrees + " degrees");
                    Assert.GreaterOrEqual(arg1: channel, arg2: 0f, message: degrees + " degrees");
                    Assert.LessOrEqual(arg1: channel, arg2: ProceduralSkyHaze.MaxGroundChannel,
                        message: degrees + " degrees");
                }
            }

            ProceduralSkyHaze.GroundColorMatchingHaze(sunX: 0f, sunY: 0f, sunZ: 0f, tintR: TintR, tintG: TintG,
                tintB: TintB, atmosphereThickness: Thickness, red: out float zeroR,
                green: out float _, blue: out float _);
            Assert.IsFalse(condition: float.IsNaN(f: zeroR),
                message: "a zero sun direction is read as straight up, not NaN");
        }

        private static void Sun(float degrees, out float x, out float y, out float z)
        {
            double radians = degrees * Math.PI / 180.0;
            x = (float)Math.Cos(d: radians) * 0.96f;
            y = (float)Math.Sin(a: radians);
            z = (float)Math.Cos(d: radians) * 0.28f;
        }

        /// <summary>
        /// The largest green-minus-blue (linear) over rays from just above the horizon dome's band (ten degrees) to the
        /// zenith, all round.
        /// </summary>
        private static float GreenOverBlue(float sunX, float sunY, float sunZ, float tintR, float tintG, float tintB,
            float thickness)
        {
            float worst = float.MinValue;
            for (float degrees = 10f; degrees <= 85f; degrees += 15f)
            {
                double elevation = degrees * Math.PI / 180.0;
                for (int index = 0; index < 16; index++)
                {
                    double angle = index * Math.PI / 8.0;
                    ProceduralSkyHaze.SkyColor(rayX: (float)(Math.Cos(d: elevation) * Math.Cos(d: angle)),
                        rayY: (float)Math.Sin(a: elevation),
                        rayZ: (float)(Math.Cos(d: elevation) * Math.Sin(a: angle)), sunX: sunX, sunY: sunY, sunZ: sunZ,
                        tintR: tintR, tintG: tintG, tintB: tintB,
                        atmosphereThickness: thickness,
                        groundR: 0f, groundG: 0f, groundB: 0f, red: out float _, green: out float g, blue: out float b);
                    worst = Math.Max(val1: worst, val2: g - b);
                }
            }

            return worst;
        }

        private static void Below(float sunX, float sunY, float sunZ, float elevation, float groundR, float groundG,
            float groundB, out float red, out float green, out float blue)
        {
            red = 0f;
            green = 0f;
            blue = 0f;
            for (int index = 0; index < 8; index++)
            {
                double angle = index * Math.PI / 4.0;
                float horizontal = (float)Math.Sqrt(d: 1f - elevation * elevation);
                ProceduralSkyHaze.SkyColor(rayX: (float)Math.Cos(d: angle) * horizontal, rayY: elevation,
                    rayZ: (float)Math.Sin(a: angle) * horizontal, sunX: sunX, sunY: sunY, sunZ: sunZ, tintR: TintR,
                    tintG: TintG, tintB: TintB, atmosphereThickness: Thickness, groundR: groundR,
                    groundG: groundG, groundB: groundB, red: out float r, green: out float g, blue: out float b);
                red += r / 8f;
                green += g / 8f;
                blue += b / 8f;
            }
        }
    }
}
