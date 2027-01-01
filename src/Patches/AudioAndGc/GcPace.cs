using System;
using UnityEngine;
using UnityEngine.Scripting;

namespace Potato;

// Left alone, a collection in the middle of a song holds about 40 frames in a row for 3 ms each, and its last step
// stalls one more for 10 ms. What fills the heap is mostly the garbage of the load. This collects it in the first frames
// of the countdown and then leaves the heap alone until play itself has made a fair amount.
// A cycle that would first begin during the song waits for the next countdown.
internal static class GcPace
{
    private const ulong SongSlice = 500_000, CountdownSlice = 1_000_000;
    private const long Worth = 16L << 20, Budget = 64L << 20;
    private static bool playing, hooked, held;
    private static float heldUntil;
    private static int cycles, seen = -1, checks;
    private static ulong normal, slice;
    // 0 after a load, so the first attempt always collects the garbage of the load.
    private static long floor, limit;

    internal static void Loaded() => floor = 0;

    // In the countdown a quarter of the frame, so that a low frame rate also gets done before the song.
    internal static ulong Slice(bool song, float frame, ulong normal) => Math.Min(normal,
        song ? SongSlice : (ulong)Math.Clamp(frame * 2.5e8, CountdownSlice, Math.Max(normal, CountdownSlice)));

    // The preparation of a play has just allocated a lot. With the collector on for the few frames until play begins, a
    // cycle would start there and end with a stall in the first second of the song.
    internal static void Hold()
    {
        End();
        if (!Allowed)
        {
            GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
            return;
        }
        GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
        held = true;
        heldUntil = Time.realtimeSinceStartup + 5;
        Hook();
    }

    private static bool Allowed => Main.Settings.GcAndResourceSweepOpt && !Main.Settings.ExperimentalDeferGcInPlay &&
        !GcStutterManagerModule.HasConflict;

    private static void Release()
    {
        if (!held) return;
        held = false;
        if (GarbageCollector.GCMode == GarbageCollector.Mode.Manual) GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
    }

    internal static void Tick(scrController controller)
    {
        var state = controller && controller.gameworld && controller.stateMachine?.GetState() is States s ? s : States.None;
        bool now = Allowed && controller && !controller.paused && state is States.Countdown or States.Checkpoint or States.PlayerControl;
        if (held)
        {
            bool starting = EditorSession.Current is { Stage: EditorStage.StartingPlay } ||
                controller && controller.gameworld && !controller.paused && state is States.None or States.Start;
            if (!now && Allowed && starting && Time.realtimeSinceStartup < heldUntil) return;
            Release();
        }
        if (now != playing)
        {
            if (now) Begin(state);
            else End();
        }
        if (!playing) return;
        bool song = state == States.PlayerControl;
        if (song && cycles != 0 && seen < 0)
        {
            cycles = 0;
            limit = GC.GetTotalMemory(false) + Budget;
        }
        if (cycles == 0 && (++checks & 63) != 0) return;
        // Something else took over the collector.
        if (GarbageCollector.GCMode != GarbageCollector.Mode.Manual) { cycles = 0; return; }
        if (cycles == 0)
        {
            if (GC.GetTotalMemory(false) < limit) return;
            cycles = 1;
        }
        ulong next = Slice(song, Time.unscaledDeltaTime, normal);
        if (next != slice) GarbageCollector.incrementalTimeSliceNanoseconds = slice = next;
        // One call begins a cycle. Unity then goes on with it each frame, and further calls would run its last step twice.
        if (seen < 0)
        {
            seen = GC.CollectionCount(0);
            if (!GarbageCollector.CollectIncremental(slice) && GC.CollectionCount(0) == seen)
            {
                seen = -1;
                if (--cycles == 0) limit = (floor = GC.GetTotalMemory(false)) + Budget;
                return;
            }
        }
        if (GC.CollectionCount(0) == seen) return;
        seen = -1;
        if (--cycles == 0) limit = (floor = GC.GetTotalMemory(false)) + Budget;
    }

    private static void Begin(States state)
    {
        if (!GarbageCollector.isIncremental || GarbageCollector.GCMode != GarbageCollector.Mode.Enabled) return;
        Hook();
        playing = true;
        GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
        normal = slice = GarbageCollector.incrementalTimeSliceNanoseconds;
        long used = GC.GetTotalMemory(false);
        floor = Math.Min(floor, used);
        limit = used + Budget;
        // A quick retry leaves nothing to collect. The first cycle may only finish one that began during the load,
        // which keeps what died since. A start in the middle of a chart waits for a sixth of a second only, so the last step
        // of a cycle would stall the song.
        cycles = state != States.Checkpoint && used - floor > Worth ? 2 : 0;
        seen = -1;
        checks = 0;
    }

    private static void Hook()
    {
        if (hooked) return;
        hooked = true;
        Application.quitting += End;
    }

    internal static void End()
    {
        Release();
        if (!playing) return;
        playing = false;
        cycles = 0;
        seen = -1;
        if (GarbageCollector.incrementalTimeSliceNanoseconds == slice) GarbageCollector.incrementalTimeSliceNanoseconds = normal;
        if (GarbageCollector.GCMode == GarbageCollector.Mode.Manual) GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
    }
}
