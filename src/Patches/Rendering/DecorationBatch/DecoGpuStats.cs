using System.Diagnostics;

namespace Potato;

// Main-thread attribution for the decoration batch. Counters are plain integers;
// define POTATO_PROFILE to compile the stage timers and the periodic report.
internal static class DecoGpuStats
{
    internal enum Stage { Flush, Query, Record, Upload, Submit, Wait, Occlude }

    internal static int Visited, Tested, Records, Uploads, Submeshes, Blocks, Occluders;
    internal static long Bytes;
#if POTATO_PROFILE
    internal static bool NoOcclusion;
#endif
    private const int Window = 2000;
    private static readonly long[] ticks = new long[7], peak = new long[7], total = new long[7];
    private static int draws;

    [Conditional("POTATO_PROFILE")]
    internal static void Begin(Stage stage) => ticks[(int)stage] -= Stopwatch.GetTimestamp();

    [Conditional("POTATO_PROFILE")]
    internal static void End(Stage stage) => ticks[(int)stage] += Stopwatch.GetTimestamp();

    // One call per camera draw.
    [Conditional("POTATO_PROFILE")]
    internal static void Frame()
    {
        for (int i = 0; i < ticks.Length; i++)
        {
            total[i] += ticks[i];
            if (ticks[i] > peak[i]) peak[i] = ticks[i];
            ticks[i] = 0;
        }
        if (++draws < Window) return;
        double Us(long value) => value * 1e6 / Stopwatch.Frequency;
        string text = "Decoration stages, µs mean/max per camera:";
        for (int i = 0; i < ticks.Length; i++)
            text += $" {(Stage)i} {Us(total[i]) / draws:F2}/{Us(peak[i]):F1}";
        Main.Log($"{text}; per camera: visited {Visited / draws}, tested {Tested / draws}, records {(double)Records / draws:F1}, " +
            $"uploads {(double)Uploads / draws:F2}, bytes {Bytes / draws}, submeshes {(double)Submeshes / draws:F2}, blocks {(double)Blocks / draws:F2}, occluder parts {(double)Occluders / draws:F2}");
        Reset();
    }

    internal static void Reset()
    {
        Visited = Tested = Records = Uploads = Submeshes = Blocks = Occluders = draws = 0;
        Bytes = 0;
        for (int i = 0; i < ticks.Length; i++) ticks[i] = peak[i] = total[i] = 0;
    }
}
