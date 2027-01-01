using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Potato;

// The library beside the mod (native/c) decodes images with the processor's vector instructions, which the game's Mono never
// uses. The results are the same. Without it and for any file that it refuses, the decoders in here work.
internal static unsafe class NativeCodec
{
    private const int Version = 6;
    // The folder of the mod.
    internal static string Folder;
    // Off in tests that check the managed decoders.
    internal static volatile bool Enabled = true;
    internal static bool Available => Enabled && Calls.Ready;

    private delegate int NumberCall();
    private delegate int GroupCall(int least);
    internal static int Group(int least) => Calls.Group?.Invoke(least) ?? -1;
    private delegate int PngCall(byte* file, int length, int width, int height, int kind, int step, byte* pixels, int wide, int high);
    private delegate int JpegCall(byte* file, int length, int width, int height, int step, byte* pixels, int wide, int high);
    private delegate int BlockCall(byte* pixels, int width, int step, byte* blocks, int first, int last, int bc7);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern IntPtr GetProcAddress(IntPtr library, string name);
    [DllImport("kernel32", ExactSpelling = true)] private static extern int IsProcessorFeaturePresent(int feature);
    [DllImport("libdl.so.2", EntryPoint = "dlopen")] private static extern IntPtr LinuxOpen(string path, int mode);
    [DllImport("libdl.so.2", EntryPoint = "dlsym")] private static extern IntPtr LinuxFind(IntPtr library, string name);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen")] private static extern IntPtr MacOpen(string path, int mode);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlsym")] private static extern IntPtr MacFind(IntPtr library, string name);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr getxattr(string path, string name, IntPtr value, IntPtr size, uint position, int options);

    // Loaded by the first image.
    private static class Calls
    {
        internal static readonly bool Ready;
        internal static readonly PngCall Png;
        internal static readonly JpegCall Jpeg;
        internal static readonly BlockCall Blocks;
        internal static readonly NumberCall Taken;
        internal static readonly GroupCall Group;
        internal static readonly IntPtr Uploaded;

        static Calls()
        {
            try
            {
                if (Folder == null) return;
                var library = Open(RuntimeInformation.ProcessArchitecture);
                if (library == IntPtr.Zero)
                {
                    Main.Record("PotatoNative could not load. Using built-in image decoders and compression.");
                    return;
                }
                if (Call<NumberCall>(library, "potato_version") is not { } version || version() != Version)
                {
                    Main.Record($"PotatoNative requires API {Version}. Using built-in image decoders and compression.");
                    return;
                }
                Png = Call<PngCall>(library, "potato_png");
                Jpeg = Call<JpegCall>(library, "potato_jpeg");
                Blocks = Call<BlockCall>(library, "potato_blocks");
                Taken = Call<NumberCall>(library, "potato_taken");
                Uploaded = find(library, "potato_uploaded");
                Group = Call<GroupCall>(library, "potato_group");
                Ready = Png != null && Jpeg != null && Blocks != null && Taken != null && Uploaded != IntPtr.Zero;
                if (!Ready) Main.Record("PotatoNative is missing image functions. Using built-in image decoders and compression.");
            }
            catch (Exception ex) { Main.Record($"PotatoNative: using built-in image decoders and compression. {ex.Message}"); }
        }

        private static Func<IntPtr, string, IntPtr> find;

        // The library was compiled for processors with SSE4.2.
        private static IntPtr Open(Architecture processor)
        {
            bool x64 = processor == Architecture.X64;
            string path = Path.GetFullPath(Path.Combine(Folder, "PotatoNative"));
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                path += x64 ? "-x64.dylib" : "-arm64.dylib";
                // macOS shows a warning when a program opens a downloaded library that it has not checked.
                if (!File.Exists(path) || !x64 && processor != Architecture.Arm64 || (long)getxattr(path, "com.apple.quarantine", IntPtr.Zero, IntPtr.Zero, 0, 0) >= 0) return IntPtr.Zero;
                find = MacFind;
                return MacOpen(path, 2);
            }
            if (!x64) return IntPtr.Zero;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                path += ".so";
                if (!File.Exists(path) || !File.ReadAllText("/proc/cpuinfo").Contains("sse4_2")) return IntPtr.Zero;
                find = LinuxFind;
                return LinuxOpen(path, 2);
            }
            path += ".dll";
            // Wine is untested.
            if (!File.Exists(path) || IsProcessorFeaturePresent(38) == 0 || GetProcAddress(GetModuleHandleW("ntdll.dll"), "wine_get_version") != IntPtr.Zero) return IntPtr.Zero;
            find = GetProcAddress;
            // Its imports come from the system folder only.
            return LoadLibraryExW(path, IntPtr.Zero, 0x800);
        }

        private static T Call<T>(IntPtr library, string name) where T : Delegate
        {
            var address = find(library, name);
            return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
        }
    }

    // A checked file with up to 8 bits per channel. kind: color type, bits per channel << 8, interlaced << 16. step: 3 or 4 bytes per pixel, or BC3 of wide x high: 0 repeats the
    // last column and row, 1 those that meet at the edges of a repeating texture, 2 resizes. 8 more
    // make it BC7.
    internal static bool Png(byte* file, int length, int width, int height, int kind, int step, IntPtr pixels, int wide, int high) =>
        Available && Calls.Png(file, length, width, height, kind, step, (byte*)pixels, wide, high) == 1;

    internal static bool Jpeg(byte* file, int length, int width, int height, int step, IntPtr pixels, int wide, int high) =>
        Available && Calls.Jpeg(file, length, width, height, step, (byte*)pixels, wide, high) == 1;

    // Numbers the uploads so far. Taken is the number of the last one that the render thread has finished.
    private static int uploads;
    internal static int Taken => Available ? Calls.Taken() : 0;
    internal static int Mark()
    {
        uploads++;
        if (Available) UnityEngine.GL.IssuePluginEvent(Calls.Uploaded, uploads);
        return uploads;
    }

    // As BlockCodec.Encode, or BC7. Only the library makes that.
    internal static void Encode(IntPtr pixels, int width, int step, IntPtr blocks, int first, int last, bool bc7 = false)
    {
        if (Available && Calls.Blocks((byte*)pixels, width, step, (byte*)blocks, first, last, bc7 ? 1 : 0) == 1) return;
        if (bc7) throw new InvalidOperationException("BC7 needs the native library");
        BlockCodec.Encode(pixels, width, step, blocks, first, last);
    }
}
