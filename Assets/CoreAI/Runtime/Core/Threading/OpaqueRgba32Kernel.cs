using System;

namespace CoreAI.Threading
{
    /// <summary>Sets the fourth byte of each RGBA32 or BGRA32 pixel to 255 in an exclusively owned buffer.</summary>
    public readonly unsafe struct OpaqueRgba32Kernel : IBurstRangeKernel
    {
        private readonly ulong _address;

        /// <summary>Supply a valid address for four writable bytes per pixel until scheduling completes.</summary>
        public OpaqueRgba32Kernel(IntPtr pixels) : this(pixels: (byte*)pixels) { }

        /// <summary>Supply a valid pointer for four writable bytes per pixel until scheduling completes.</summary>
        public OpaqueRgba32Kernel(byte* pixels) => _address = (ulong)pixels;

        /// <summary>Sets every RGBA32 pixel in the range to full opacity.</summary>
        public void Execute(int start, int end)
        {
            byte* pixels = (byte*)_address;
            for (int pixel = start; pixel < end; pixel++)
                pixels[pixel * 4 + 3] = 255;
        }
    }
}
