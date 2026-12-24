using System;
using System.Runtime.InteropServices;

namespace Potato;

// The system's libz, whose checksums use the processor's instructions for them. Every macOS has it.
internal static unsafe class Zlib
{
    private const string Library = "/usr/lib/libz.1.dylib";
    // False also makes the tests use the managed path.
    internal static volatile bool Available = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    [DllImport(Library)] private static extern UIntPtr crc32(UIntPtr crc, byte* data, uint length);

    internal static uint Crc(byte* data, int length) => (uint)crc32(UIntPtr.Zero, data, (uint)length);
}
