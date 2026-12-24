using System;
using System.Diagnostics;

namespace Potato;

// Counters describe the most recent camera pass. Stage times exist only in POTATO_PROFILE builds.
internal static class FloorGpuStats
{
    internal enum Stage { Query, Sample, Record, Sort, Upload, Bind, Submit }

    internal static int Visited, Sampled, Changed, Pages, Rebuilds, Layouts;
    internal static int InstanceRanges, VertexUploads, IndexUploads, PropertyBlocks, Renderers, Submeshes;
    internal static long InstanceBytes, VertexBytes, IndexBytes;
    private static readonly long[] ticks = new long[7], started = new long[7];

    internal static void Begin()
    {
        Visited = Sampled = Changed = Pages = Rebuilds = Layouts = 0;
        InstanceRanges = VertexUploads = IndexUploads = PropertyBlocks = Renderers = Submeshes = 0;
        InstanceBytes = VertexBytes = IndexBytes = 0;
        ClearTimes();
    }

    [Conditional("POTATO_PROFILE")]
    private static void ClearTimes() => Array.Clear(ticks, 0, ticks.Length);

    [Conditional("POTATO_PROFILE")]
    internal static void Enter(Stage stage) => started[(int)stage] = Stopwatch.GetTimestamp();

    [Conditional("POTATO_PROFILE")]
    internal static void Leave(Stage stage) => ticks[(int)stage] += Stopwatch.GetTimestamp() - started[(int)stage];

    internal static double Milliseconds(Stage stage) => ticks[(int)stage] * 1000d / Stopwatch.Frequency;
}
