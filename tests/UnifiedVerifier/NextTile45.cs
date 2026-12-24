using System;
using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using Potato;
using UnityEngine;
using Hud = Potato.DOTweenBatchAndHudHandlesModule;

internal sealed partial class VirtualFixture
{
    internal static void NextTile45()
    {
        Landings45();
        HudLists45();
    }

    static byte Bits45(in FloorSample f, bool stop) => (byte)((f.CCW ? BurstPlan.Ccw : 0) | (f.MidSpin ? BurstPlan.Mid : 0) |
        (f.NumPlanets == 3 ? BurstPlan.Three : 0) | (stop || f.MidSpin && f.NumPlanets == 3 ? BurstPlan.Stop : 0));

    static BurstPlan Plan45(FloorSample[] floors, HashSet<int> barriers)
    {
        var plan = new BurstPlan(floors.Length);
        for (int i = 0; i < floors.Length; i++)
            plan.Set(i, floors[i].AngleLength, (float)floors[i].Speed, Bits45(floors[i], i == 0 || barriers.Contains(i) ||
                floors[i].NumPlanets != floors[i - 1].NumPlanets));
        return plan;
    }

    // scrPlanet.AutoShouldHitNow and Update_RefreshAngles, written out as in the game.
    static bool StockDue45(in BurstPlan.State s, int id, int count)
    {
        if (id >= count - 1) return false;
        float margin = .5f * (MathF.PI / 180f);
        if (s.CW) margin = 0f - margin;
        double threshold = s.Target + (double)margin;
        return s.CW ? s.Angle > threshold : s.Angle < threshold;
    }

    static void StockStep45(FloorSample[] floors, int id, ref BurstPlan.State s, double song, double beat)
    {
        StockHit(s.Snapped, (float)s.Target, s.Speed, s.CW, beat, floors[id - 1], floors[id], ref s.Last, out s.Snapped, out s.Target);
        s.Speed = floors[id].Speed;
        s.CW = !floors[id].CCW;
        s.Angle = s.Snapped + (song - s.Last) / beat * 3.1415927410125732 * s.Speed * (double)(s.CW ? 1 : -1);
    }

    static bool Same45(in BurstPlan.State a, in BurstPlan.State b) => a.Angle.Equals(b.Angle) && a.Snapped == b.Snapped &&
        a.Target == b.Target && a.Last == b.Last && a.Speed == b.Speed && a.CW == b.CW;

    static BurstPlan.State Enter45(in FloorSample f, double last, double song, double beat)
    {
        var s = new BurstPlan.State { Snapped = 1.25, Last = last, Speed = f.Speed, CW = !f.CCW };
        s.Target = s.Snapped + f.AngleLength * (f.CCW ? -1 : 1);
        s.Angle = s.Snapped + (song - s.Last) / beat * 3.1415927410125732 * s.Speed * (s.CW ? 1 : -1);
        return s;
    }

    static void Landings45()
    {
        const double beat = .06;
        var sizes = Enumerable.Range(1, 32).Concat(new[] { 64, 100, 1000, 10000 }).ToArray();
        int cases = 0, landed = 0;
        foreach (bool three in new[] { false, true })
        foreach (bool spins in new[] { false, true })
        foreach (bool turns in new[] { false, true })
        {
            var rng = new System.Random(45);
            var floors = new FloorSample[10100];
            for (int i = 0; i < floors.Length; i++)
                floors[i] = new FloorSample { Id = i, NumPlanets = three && i / 500 % 2 == 1 ? 3 : 2, CCW = turns && i / 7 % 2 == 1,
                    MidSpin = spins && i % 11 == 5, AngleLength = spins && i % 11 == 5 ? 0 : rng.Next(1, 24) * Math.PI / 12,
                    Speed = (float)(1 + i / 37 % 5 * .37) };
            foreach (int size in sizes)
            foreach (int barrier in new[] { 0, 1, size / 2, size })
            {
                int start = size > 9000 ? 3 : 460;
                var barriers = new HashSet<int>();
                if (barrier > 0) barriers.Add(start + barrier);
                var plan = Plan45(floors, barriers);
                // Find the clock that brings stock to rest on the requested tile.
                var probe = Enter45(floors[start], 10, 10, beat);
                for (int id = start + 1; id <= start + size; id++) StockStep45(floors, id, ref probe, 10, beat);
                double leave = probe.Last + VirtualGameplayStep.HitTime((float)probe.Target, probe.Snapped, probe.CW, beat, probe.Speed);
                foreach (double song in new[] { (probe.Last + leave) / 2, probe.Last, BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(probe.Last) + 1), leave })
                {
                    var native = Enter45(floors[start], 10, song, beat);
                    var fast = native;
                    int a = start, b = start;
                    while (StockDue45(native, a, floors.Length)) StockStep45(floors, ++a, ref native, song, beat);
                    while (VirtualGameplayStep.Due(fast.CW, fast.Angle, fast.Target) && b < floors.Length - 1)
                    {
                        int landing = plan.Reaches(b, fast, song, beat, 2) ? plan.Landing(b, fast, song, beat) : b + 1;
                        Check(landing > b && (landing == b + 1 || !Enumerable.Range(b + 1, landing - b - 1).Any(barriers.Contains)),
                            $"crossed a barrier {b} → {landing}");
                        while (b < landing) plan.Step(++b, ref fast, song, beat);
                    }
                    Check(a == b && Same45(native, fast), $"landing {size} barrier {barrier}: {a} / {b}, " +
                        $"{fast.Last - native.Last:R} s, {fast.Target - native.Target:R} rad");
                    cases++;
                    landed += a - start;
                }
            }
        }
        Check(landed > 1000000, "landing coverage " + landed);

        // Reuse, extend and replace checkpoints across consecutive frames.
        var random = new System.Random(7);
        var tiles = new FloorSample[20000];
        for (int i = 0; i < tiles.Length; i++)
            tiles[i] = new FloorSample { NumPlanets = 2, CCW = i % 3 == 0, MidSpin = i % 13 == 4,
                AngleLength = i % 13 == 4 ? 0 : random.Next(1, 12) * Math.PI / 6, Speed = 2 };
        var walk = Plan45(tiles, new HashSet<int> { 5000, 5001, 12345 });
        for (int run = 0; run < 3; run++)
        {
            double song = 1;
            var native = Enter45(tiles[1], 1, song, beat);
            var fast = native;
            int a = 1, b = 1;
            while (a < tiles.Length - 1)
            {
                song += random.NextDouble() * (random.Next(4) == 0 ? 20 : .2);
                native.Angle = fast.Angle = native.Snapped + (song - native.Last) / beat * 3.1415927410125732 * native.Speed * (native.CW ? 1 : -1);
                while (StockDue45(native, a, tiles.Length)) StockStep45(tiles, ++a, ref native, song, beat);
                while (b < tiles.Length - 1 && VirtualGameplayStep.Due(fast.CW, fast.Angle, fast.Target))
                {
                    int landing = walk.Landing(b, fast, song, beat);
                    if (landing == b) landing++;
                    while (b < landing) walk.Step(++b, ref fast, song, beat);
                }
                Check(a == b && Same45(native, fast), $"checkpoint run {run}: {a} / {b}");
            }
        }
        Check(!walk.Matches(9, tiles[9].AngleLength, 3, Bits45(tiles[9], false)) &&
            walk.Matches(9, tiles[9].AngleLength, 2, Bits45(tiles[9], false)), "retimed floor");
        Console.WriteLine($"4.5 physical landings: {cases} clocks, {landed:N0} tiles, barriers, midspins, 2/3 planets, 0 ms / 0 rad PASS");
    }

    static void HudLists45()
    {
        var rng = new System.Random(45);
        Check(Hud.playing.Count == 0 && Hud.fading.Count == 0 && Hud.fadeSlots.Count == 0, "HUD fixture");
        var labels = Enumerable.Range(0, 100).Select(_ => new Hud.Label()).ToArray();
        var ticks = Enumerable.Range(0, 60).Select(_ => Shell45<ErrorMeterTick>()).ToArray();
        var live = new HashSet<int>();
        var shown = new Dictionary<int, float>();
        for (int n = 0; n < 200000; n++)
        {
            int i = rng.Next(labels.Length), k = rng.Next(ticks.Length);
            if (rng.Next(2) == 0) { Hud.Play(labels[i]); live.Add(i); }
            else if (Hud.playing.Count > 0)
            {
                int at = rng.Next(Hud.playing.Count);
                live.Remove(Array.IndexOf(labels, Hud.playing[at]));
                Hud.StopAt(at);
            }
            if (rng.Next(2) == 0) { Hud.Fade(new Hud.TickFade { tick = ticks[k], duration = n }); shown[k] = n; }
            else if (Hud.fading.Count > 0)
            {
                int at = rng.Next(Hud.fading.Count);
                shown.Remove(Array.FindIndex(ticks, t => ReferenceEquals(t, Hud.fading[at].tick)));
                Hud.EndFade(at);
            }
            Check(Hud.playing.Count == live.Count && Hud.fading.Count == shown.Count && Hud.fadeSlots.Count == shown.Count, "HUD count");
            if (n % 97 != 0) continue;
            for (int j = 0; j < labels.Length; j++)
                Check(live.Contains(j) ? ReferenceEquals(Hud.playing[labels[j].slot], labels[j]) : labels[j].slot == -1, "label slot");
            for (int j = 0; j < ticks.Length; j++)
                Check(shown.TryGetValue(j, out float duration) ? Hud.fading[Hud.fadeSlots[ticks[j]]].duration == duration :
                    !Hud.fadeSlots.ContainsKey(ticks[j]), "tick slot");
        }
        Hud.playing.Clear();
        Hud.fading.Clear();
        Hud.fadeSlots.Clear();
        Console.WriteLine("4.5 HUD: 200,000 label and tick changes match linear lists PASS");
    }

    static T Shell45<T>() => (T)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(T));
}
