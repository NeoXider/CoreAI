using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <see cref="WorldStateManager.Save"/> reads every tracked object's colour override once a minute
    /// (auto-save) and on every quit. The read used to allocate a fresh <see cref="MaterialPropertyBlock"/>
    /// - a native-backed object - per object per save; now the caller hands in one scratch block and the
    /// read allocates nothing. The result must be indistinguishable from the fresh-block version.
    /// </summary>
    [Category(name: "World")]
    public sealed class WorldStateManagerReadColorEditModeTests
    {
        private GameObject _cube;
        private GameObject _empty;

        [SetUp]
        public void SetUp()
        {
            _cube = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
            _cube.name = "WorldStateManagerReadColorEditModeTests.Cube";
            _empty = new GameObject(name: "WorldStateManagerReadColorEditModeTests.Empty");
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(obj: _cube);
            Object.DestroyImmediate(obj: _empty);
        }

        [Test]
        public void NoRenderer_ReportsNoColor()
        {
            Color color = WorldStateManager.ReadColor(go: _empty, scratch: new MaterialPropertyBlock());

            Assert.Less(arg1: color.r, arg2: 0f,
                message: "An object without a renderer has no colour override to persist.");
        }

        [Test]
        public void RendererWithOverride_ReturnsTheOverride()
        {
            Renderer renderer = _cube.GetComponent<Renderer>();
            MaterialPropertyBlock authored = new();
            authored.SetColor(name: "_Color", value: new Color(r: 0.25f, g: 0.5f, b: 0.75f, a: 1f));
            renderer.SetPropertyBlock(properties: authored);

            Color color = WorldStateManager.ReadColor(go: _cube, scratch: new MaterialPropertyBlock());

            // WHY per-channel with a tolerance and not Assert.AreEqual(Color, Color): the colour makes
            // a round trip through the shader property block as float32, so the value that comes back
            // is bit-inexact. Equality on the struct then fails with a message that prints the two
            // sides IDENTICALLY - "RGBA(0.250, 0.500, 0.750, 1.000)" against itself - which is a
            // uniquely unhelpful way to spend twenty minutes.
            Assert.AreEqual(expected: 0.25f, actual: color.r, delta: 1e-4f, message: "red channel");
            Assert.AreEqual(expected: 0.5f, actual: color.g, delta: 1e-4f, message: "green channel");
            Assert.AreEqual(expected: 0.75f, actual: color.b, delta: 1e-4f, message: "blue channel");
            Assert.AreEqual(expected: 1f, actual: color.a, delta: 1e-4f, message: "alpha channel");
        }

        [Test]
        public void ReusedScratch_DoesNotLeakThePreviousObjectsColour()
        {
            // A scratch block that still holds the previous object's override would report that colour
            // for an object that has none - the fresh-block shape never could.
            Renderer renderer = _cube.GetComponent<Renderer>();
            MaterialPropertyBlock authored = new();
            authored.SetColor(name: "_Color", value: Color.red);
            renderer.SetPropertyBlock(properties: authored);

            GameObject plainCube = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
            try
            {
                MaterialPropertyBlock scratch = new();
                Color first = WorldStateManager.ReadColor(go: _cube, scratch: scratch);
                Color second = WorldStateManager.ReadColor(go: plainCube, scratch: scratch);

                Assert.AreEqual(expected: Color.red, actual: first);
                Assert.Less(arg1: second.r, arg2: 0f,
                    message: "The scratch block must be cleared before reading the next renderer.");
            }
            finally
            {
                Object.DestroyImmediate(obj: plainCube);
            }
        }

        [Test]
        public void ReadColor_WithScratchBlock_DoesNotAllocateGcMemory()
        {
            Renderer renderer = _cube.GetComponent<Renderer>();
            MaterialPropertyBlock authored = new();
            authored.SetColor(name: "_BaseColor", value: Color.green);
            renderer.SetPropertyBlock(properties: authored);

            MaterialPropertyBlock scratch = new();
            WorldStateManager.ReadColor(go: _cube, scratch: scratch); // warm-up

            Assert.That(() =>
                {
                    for (int i = 0; i < 200; i++) WorldStateManager.ReadColor(go: _cube, scratch: scratch);
                }, constraint: Is.Not.AllocatingGCMemory(),
                message: "One save pass reads every world object; the read must not allocate per object.");
        }
    }
}
