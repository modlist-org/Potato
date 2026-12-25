using System;
using System.Runtime.InteropServices;

namespace Potato;

// The system's libz, whose checksums use the processor's instructions for them. Every macOS has it.
// An instance inflates the IDAT chunks of one PNG in place, through a fixed amount of memory.
internal sealed unsafe class Zlib : IDisposable
{
    private const string Library = "/usr/lib/libz.1.dylib";
    private const int Block = 128 << 10;
    // False also makes the tests use the managed path.
    internal static volatile bool Available = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    // zlib 1.2 ABI, LP64: 112 bytes.
    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        internal byte* Input;
        internal uint InputLeft;
        internal UIntPtr InputTotal;
        internal byte* Output;
        internal uint OutputLeft;
        internal UIntPtr OutputTotal;
        internal IntPtr Message, Internal, Allocate, Free, Opaque;
        internal int Type;
        internal UIntPtr Adler, Reserved;
    }

    [DllImport(Library)] private static extern UIntPtr crc32(UIntPtr crc, byte* data, uint length);
    [DllImport(Library)] private static extern int inflateInit_(State* state, [MarshalAs(UnmanagedType.LPStr)] string version, int size);
    [DllImport(Library)] private static extern int inflate(State* state, int flush);
    [DllImport(Library)] private static extern int inflateEnd(State* state);

    internal static uint Crc(byte* data, int length) => (uint)crc32(UIntPtr.Zero, data, (uint)length);

    // libz keeps the address of its state, so the state cannot live in a managed object.
    private State* state;
    private readonly byte* file;
    private readonly int length;
    private int chunk = 8, at, filled;
    private bool ended, failed;

    // The caller keeps the file in place and has checked its chunks.
    internal Zlib(byte* file, int length)
    {
        this.file = file;
        this.length = length;
        state = (State*)Marshal.AllocHGlobal(sizeof(State) + Block);
        *state = default;
        try { failed = inflateInit_(state, "1.2.11", sizeof(State)) != 0; }
        catch
        {
            Release();
            throw;
        }
    }

    // Zero at the end of the stream and for a damaged one. Finished tells them apart.
    internal int Read(byte[] to, int offset, int count)
    {
        if (at == filled) Fill();
        int n = Math.Min(count, filled - at);
        if (n > 0) Marshal.Copy((IntPtr)((byte*)(state + 1) + at), to, offset, n);
        at += n;
        return n;
    }

    // Whether the stream ended here with a correct Adler-32, which inflate checks, and nothing follows it.
    internal bool Finished()
    {
        if (at == filled) Fill();
        return at == filled && ended && !failed && state->InputLeft == 0 && !Next();
    }

    private void Fill()
    {
        at = filled = 0;
        state->Output = (byte*)(state + 1);
        state->OutputLeft = Block;
        while (!ended && !failed && state->OutputLeft != 0 && (state->InputLeft != 0 || Next()))
        {
            int result = inflate(state, 0);
            ended = result == 1;
            // No progress is an error too: there is always input and room.
            failed = result is not (0 or 1);
        }
        filled = Block - (int)state->OutputLeft;
    }

    // Moves to the next IDAT with data.
    private bool Next()
    {
        while (chunk < length)
        {
            byte* p = file + chunk;
            int n = p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3];
            chunk += 12 + n;
            if (n == 0 || p[4] != 'I' || p[5] != 'D' || p[6] != 'A' || p[7] != 'T') continue;
            state->Input = p + 8;
            state->InputLeft = (uint)n;
            return true;
        }
        return false;
    }

    private void Release()
    {
        Marshal.FreeHGlobal((IntPtr)state);
        state = null;
    }

    public void Dispose()
    {
        if (state == null) return;
        try { inflateEnd(state); }
        finally { Release(); }
    }
}
