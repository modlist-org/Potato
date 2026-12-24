using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Potato;

static partial class Program
{
    delegate double DspClock();
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, DspClock clock);
    static double now;
    static readonly DspClock Clock = () => now;

    static void Premixer()
    {
        mono_add_internal_call("UnityEngine.AudioSettings::get_dspTime", Clock);
        PremixerBurst(100000);
        PremixerBurst(1000000);
    }

    static void PremixerBurst(int perSecond)
    {
        const int rate = 48000, frames = 1024, hits = 10000000;
        int duration = hits / perSecond;
        now = 0;
        var bus = Shell<PotatoHitsoundPremixer>();
        var dsp = new HitsoundDsp();
        var type = bus.GetType();
        AccessTools.Field(type, "rate").SetValue(bus, rate);
        AccessTools.Field(type, "dsp").SetValue(bus, dsp);
        var callback = (Action<float[], int>)AccessTools.Method(type, "OnAudioFilterRead")
            .CreateDelegate(typeof(Action<float[], int>), bus);
        var pcm = new HitsoundPcm(Enumerable.Repeat(.5f, 1024).ToArray(), 1, rate, rate);
        var plan = new HitsoundTimeline(rate);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < hits; i++) plan.Add(pcm, HitsoundTimeline.Frame(i / (double)perSecond, rate), .2f);
        plan.Finish();
        sw.Stop();
        // The final half sample rounds to the first frame of the next second.
        Check(plan.Events.Count == duration * 2000 + 1 && plan.Events.Last().At == duration * rate, "burst window count");
        Console.WriteLine($"| 4.1 10M hits at {perSecond}/s → {plan.Events.Count} events | — | {sw.Elapsed.TotalMilliseconds:F3} ms | — | PASS |");
        var data = new float[frames * 2];
        dsp.Publish(plan);
        callback(data, 2);
        dsp.Publish(plan);
        var times = new long[(duration * rate + frames - 1) / frames];
        float peak = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            now = i * frames / (double)rate;
            long t = Stopwatch.GetTimestamp();
            callback(data, 2);
            times[i] = Stopwatch.GetTimestamp() - t;
            float level = 0;
            foreach (float x in data)
            {
                Check(float.IsFinite(x) && Math.Abs(x) <= 1, "limiter");
                level = Math.Max(level, Math.Abs(x));
            }
            Check(level > 0, "silent block");
            peak = Math.Max(level, peak);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(bytes == 0, $"premixer {bytes} bytes");
        Array.Sort(times);
        double ms = 1000d / Stopwatch.Frequency;
        Console.WriteLine($"| 4.1 callback 1024 stereo, peak {peak:F4} | — | mean {times.Average()*ms:F5} ms / p99 {times[times.Length*99/100]*ms:F5} ms / max {times.Last()*ms:F5} ms / {bytes} B | — | PASS |");
    }

    static void MixedEvents()
    {
        var host = Shell<VirtualEventHost>();
        var events = new ffxPlusBase[10000];
        for (int i = 0; i < events.Length; i++)
        {
            if (i % 3 == 0)
            {
                var move = Shell<ffxCameraPlus>();
                move.movementType = CamMovementType.Global;
                move.movementTypeUsed = move.positionUsed = move.rotationUsed = move.zoomUsed = true;
                events[i] = move;
            }
            else
            {
                var flash = Shell<ffxFlashPlus>();
                flash.FG = i % 3 == 1;
                events[i] = flash;
            }
        }
        void Batch() { foreach (var fx in events) Check(host.Defer(fx), "unhandled effect"); }
        Batch();
        var sw = Stopwatch.StartNew();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Batch();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        sw.Stop();
        object Last(string key) => AccessTools.Field(typeof(VirtualEventHost), key).GetValue(host);
        Check(bytes == 0 && events.All(e => e.triggered) && ReferenceEquals(Last("camera"), events[9999]) &&
            ReferenceEquals(Last("front"), events[9997]) && ReferenceEquals(Last("back"), events[9998]), "effect endpoints");
        Console.WriteLine($"| 4.0 10k camera / FG / BG → 3 pending | — | {sw.Elapsed.TotalMilliseconds/100:F4} ms / {bytes} B | — | PASS |");
    }
}

internal sealed partial class VirtualFixture
{
    static void Burst(VirtualFloorStore s, int start = 3000000)
    {
        const int count = 100000;
        int end = start + count;
        var tracker = new scrMarginTracker { hitMargins = new List<HitMargin>(count) };
        var pool = (VirtualFloorProxyPool)FormatterServices.GetUninitializedObject(typeof(VirtualFloorProxyPool));
        AccessTools.Field(pool.GetType(), "Residents").SetValue(pool, new List<scrFloor>());
        var history = new byte[s.Count];
        var residents = AccessTools.Property(typeof(VirtualTileRuntime), "Pool");
        var grades = AccessTools.Field(typeof(VirtualTileRuntime), "history");
        var observed = AccessTools.Property(typeof(VirtualModCompat), "Observed");
        residents.SetValue(null, pool);
        grades.SetValue(null, history);
        try
        {
            VirtualAttachmentsBridge.Index(s, 1, new());
            s.Read(start + 1, out var first);
            s.Read(end, out var last);
            s.Read(end + 1, out var next);
            double song = (last.EntryTime + next.EntryTime) / 2;
            double snapped = 0, target = 0, time = 0;
            var sw = Stopwatch.StartNew();
            for (int n = 0; n < 5; n++)
            {
                s.Read(start, out var previous);
                target = previous.ExitAngle;
                for (int i = start + 1; i <= end; i++)
                {
                    s.Read(i, out var f);
                    StockHit(snapped, (float)target, previous.Speed, !previous.CCW, start == 1 ? .000006 : .06,
                        previous, f, ref time, out snapped, out target);
                    previous = f;
                }
            }
            sw.Stop();
            foreach (bool flag in new[] { false, true })
            {
                observed.SetValue(null, flag);
                if (start == 1)
                    Warm($"4.1 1–32 landing sweep observed={flag}", () =>
                    {
                        for (int n = 1; n <= 32; n++)
                        {
                            s.Read(start + n, out var a);
                            s.Read(start + n + 1, out var b);
                            int id = VirtualGameplayStep.Landing(s, start, (a.EntryTime + b.EntryTime) / 2, first.EntryTime, 1);
                            Check(id == start + n, "group landing");
                        }
                    }, 300);
                Warm($"100k → {end}, 0 rad, observed={flag}, sequential {sw.Elapsed.TotalMilliseconds/5:F3} ms", () =>
                {
                    int id = VirtualGameplayStep.Landing(s, start, song, first.EntryTime, 1);
                    VirtualGameplayStep.Tail(s, id, out var f, out var a, out var b);
                    VirtualTileRuntime.Land(start, id, HitMargin.XPerfect);
                    VirtualGameplayStep.Record(tracker, start, id, false);
                    Check(f.Id == end && a == snapped && b == target && history[end] == (128 | (int)HitMargin.XPerfect) &&
                        tracker.hitMargins.Count == count && tracker.playerHitMarginCount == count && tracker.xScore == count * 2 &&
                        tracker.hitMarginsCount[(int)HitMargin.XPerfect] == count && VirtualModCompat.Observed == flag, "bulk landing");
                }, 300, () =>
                {
                    tracker.hitMargins.Clear();
                    tracker.playerHitMarginCount = tracker.xScore = 0;
                    Array.Clear(tracker.hitMarginsCount, 0, tracker.hitMarginsCount.Length);
                });
            }
        }
        finally
        {
            observed.SetValue(null, false);
            residents.SetValue(null, null);
            grades.SetValue(null, null);
            VirtualAttachmentsBridge.ReleaseIndex();
        }
    }
}
