using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Potato;

public static class PotatoStats
{
    public static long VfxShiftsAvoided;
    public static long MaskObbChecksAvoided;
    public static long MaskArrayAllocsAvoided;
    public static long VolumeSeqsAvoided;
    public static long HoldUploadsSkipped;
    public static long TweenScansAvoided;
    public static long DecoSetupComparisonsAvoided;
    public static long StaticDecoUpdatesSkipped;
    public static long JsonFastParses;
    public static long AudioCallbackAllocsAvoided;
    public static long FilterHits, EnumHits, PooledKeys, BrokenSprites, IdleListeners, MoveLookups;
    public static long TextReuses, ColdSounds, EditorsReleased, BulkPicks, WarmMeshes, GcVetoes;
    public static long GuardFallbacks, GuardAttempts;
    public static double SoundPrepMs;
    public static long RenderCandidates, RenderMembers, RenderChunks, RenderCulled;
    public static long RenderRejectOrder, RenderRejectShader, RenderRestores;
    public static long MaskCacheLookups, MaskCacheHits, MaskCacheMisses, MaskBlitsSkipped;
    public static long MaskColdMisses, MaskTargetMisses, MaskContactMisses, MaskContacts;
    public static long FilterChains, FilterGrayScale, FilterInvert, FilterPingPongBlitsSkipped, GrabPassesEliminated;
    public static long CameraPreCulls, CameraPreRenders, CameraAutoPasses, CameraManualPasses, CameraPassesSuppressed;
    public static long CameraSuppressionRejected, CameraFilterInvocations, CameraMatchingChains;
    public static float MedianMs { get; private set; }

    private static readonly float[] frames = new float[512];
    private static readonly float[] sorted = new float[frames.Length];
    private static readonly int[] gcStart = new int[3];
    private static int next;
    public static int Count { get; private set; }

    public static void ResetSampling()
    {
        ResetTiles();
        next = Count = 0;
        MedianMs = 0;
        for (int i = 0; i < gcStart.Length; i++)
            gcStart[i] = GC.CollectionCount(i);
    }

    public struct Hitch
    {
        public int Count;
        public long Sum, Max;
    }

    private static readonly Dictionary<int, Hitch> tiles = new(1025);
    private static long previous;
    private static int generation, lastTile;
    private static bool sampling;
    public static IReadOnlyDictionary<int, Hitch> Tiles => tiles;
    public static void BreakInterval() => sampling = false;
    private static void ResetTiles() { BreakInterval(); tiles.Clear(); }

    public static bool SampleTile(long now, int tile, int level)
    {
        bool changed = generation != level;
        if (changed) { ResetTiles(); generation = level; }
        long ticks = now - previous;
        bool record = sampling && (tile < 0 || lastTile <= tile) && ticks >= (Stopwatch.Frequency * 33 + 999) / 1000;
        previous = now;
        lastTile = tile;
        sampling = true;
        if (!record) return changed;
        if (tile < 0 || (!tiles.ContainsKey(tile) && tiles.Count >= (tiles.ContainsKey(-1) ? 1025 : 1024))) tile = -1;
        tiles.TryGetValue(tile, out var bucket);
        bucket.Count++;
        bucket.Sum += ticks;
        bucket.Max = Math.Max(bucket.Max, ticks);
        tiles[tile] = bucket;
        return changed;
    }

    internal static IEnumerable<KeyValuePair<int, Hitch>> WorstFive() =>
        tiles.Where(p => p.Key >= 0).OrderByDescending(p => p.Value.Max).ThenBy(p => p.Key).Take(5);

    internal static string WorstTiles()
    {
        double ms = 1000d / Stopwatch.Frequency;
        const string label = "Worst 5 hitch tiles (peak ms): ";
        if (tiles.Count == 0) return label + "none";
        string peaks = string.Join("   ", WorstFive().Select(p => $"#{p.Key}: {p.Value.Max * ms:F1}"));
        return label + (peaks.Length == 0 ? "tile unknown" : peaks);
    }

    public static void Sample(float deltaSeconds)
    {
        frames[next] = deltaSeconds * 1000f;
        next = (next + 1) % frames.Length;
        if (Count < frames.Length) Count++;
    }

    public static int Collections(int generation) => GC.CollectionCount(generation) - gcStart[generation];

    // Sort a copy only when displaying statistics. Sampling never sorts or allocates.
    public static void GetFrameTimes(out float average, out float p95, out float p99, out float max)
    {
        average = p95 = p99 = max = 0f;
        if (Count == 0) return;
        Array.Copy(frames, sorted, Count);
        Array.Sort(sorted, 0, Count);
        double sum = 0;
        for (int i = 0; i < Count; i++) sum += sorted[i];
        average = (float)(sum / Count);
        MedianMs = sorted[(Count - 1) / 2];
        p95 = sorted[(Count * 95 - 1) / 100];
        p99 = sorted[(Count * 99 - 1) / 100];
        max = sorted[Count - 1];
    }
}
