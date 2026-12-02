using System;

namespace CoreAI.Threading
{
    /// <summary>Deterministic fixed-point octave noise for a contiguous grid of terrain columns.</summary>
    public readonly unsafe struct VoxelColumnNoiseKernel : IBurstRangeKernel
    {
        private readonly ulong _output;
        private readonly int _width;
        private readonly uint _seed;

        /// <summary>Keep the output grid writable until the submitted work completes.</summary>
        public VoxelColumnNoiseKernel(IntPtr output, int width, uint seed)
            : this(output: (int*)output, width: width, seed: seed) { }

        /// <summary>Keep the output grid writable until the submitted work completes.</summary>
        public VoxelColumnNoiseKernel(int* output, int width, uint seed)
        {
            _output = (ulong)output;
            _width = width;
            _seed = seed;
        }

        /// <summary>Computes terrain heights for the columns in the range.</summary>
        public void Execute(int start, int end)
        {
            int* height = (int*)_output;
            for (int index = start; index < end; index++)
            {
                int x = index % _width;
                int z = index / _width;
                int amplitude = 128;
                int sum = 0;
                int xFixed = x << 3;
                int zFixed = z << 3;
                for (int octave = 0; octave < 8; octave++)
                {
                    int cellX = xFixed >> 8;
                    int cellZ = zFixed >> 8;
                    int u = Smooth(value: xFixed & 255);
                    int v = Smooth(value: zFixed & 255);
                    uint seed = _seed + (uint)octave * 1664525u;
                    int near = Blend(a: Sample(x: cellX, z: cellZ, seed: seed),
                        b: Sample(x: cellX + 1, z: cellZ, seed: seed), fraction: u);
                    int far = Blend(a: Sample(x: cellX, z: cellZ + 1, seed: seed),
                        b: Sample(x: cellX + 1, z: cellZ + 1, seed: seed), fraction: u);
                    sum += Blend(a: near, b: far, fraction: v) * amplitude;
                    xFixed <<= 1;
                    zFixed <<= 1;
                    amplitude >>= 1;
                }

                height[index] = sum >> 8;
            }
        }

        private static int Smooth(int value) => (value * value * (768 - 2 * value)) >> 16;

        private static int Blend(int a, int b, int fraction) => a + (((b - a) * fraction) >> 8);

        private static int Sample(int x, int z, uint seed)
        {
            uint hash = unchecked((uint)x * 1597334677u ^ (uint)z * 3812015801u ^ seed);
            hash = unchecked((hash ^ (hash >> 16)) * 2246822519u);
            hash = unchecked((hash ^ (hash >> 13)) * 3266489917u);
            return (int)((hash ^ (hash >> 16)) & 4095u);
        }
    }
}
