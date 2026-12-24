using System;
using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using Potato;
using E = ADOFAI.LevelEventType;
using Hud = Potato.DOTweenBatchAndHudHandlesModule;

static partial class Program
{
    internal static void NextTile45()
    {
        const double beat = .06;
        var floors = new FloorSample[10100];
        var plan = new BurstPlan(floors.Length);
        for (int i = 0; i < floors.Length; i++)
        {
            floors[i] = new FloorSample { NumPlanets = 2, CCW = i % 5 == 0, AngleLength = (i % 7 + 1) * Math.PI / 4, Speed = 1.5f };
            plan.Set(i, floors[i].AngleLength, 1.5f, floors[i].CCW ? BurstPlan.Ccw : (byte)0);
        }
        BurstPlan.State Start(double song)
        {
            var s = new BurstPlan.State { Target = floors[1].AngleLength, Speed = 1.5, CW = true };
            s.Angle = song / beat * 3.1415927410125732 * s.Speed;
            return s;
        }
        foreach (int size in new[] { 1, 8, 100, 1000, 10000 })
        {
            int repeat = 100000 / size;
            var at = Start(0);
            for (int i = 2; i <= size + 1; i++) plan.Step(i, ref at, 0, beat);
            double song = at.Last + .001;
            (int, double, double, double) Run(bool fast, bool cross)
            {
                int id = 0;
                BurstPlan.State s = default;
                for (int n = 0; n < repeat; n++)
                {
                    s = Start(song);
                    id = 1;
                    if (fast)
                    {
                        id = plan.Reaches(1, s, song, beat, 2) ? plan.Landing(1, s, song, beat) : 2;
                        if (cross) for (int i = 2; i <= id; i++) plan.Step(i, ref s, song, beat);
                        continue;
                    }
                    while (VirtualGameplayStep.Due(s.CW, s.Angle, s.Target))
                    {
                        VirtualFixture.StockHit(s.Snapped, (float)s.Target, s.Speed, s.CW, beat, floors[id], floors[id + 1],
                            ref s.Last, out s.Snapped, out s.Target);
                        s.CW = !floors[++id].CCW;
                        s.Speed = floors[id].Speed;
                        s.Angle = s.Snapped + (song - s.Last) / beat * 3.1415927410125732 * s.Speed * (s.CW ? 1 : -1);
                    }
                }
                return cross ? (id, s.Last, s.Snapped, s.Target) : (id, 0, 0, 0);
            }
            Bench($"4.5 physical planner, {size:N0} tiles × {repeat:N0}: find landing", fast => (Func<(int, double, double, double)>)(() => Run(fast, false)),
                (a, b) => a == b && a.Item1 == size + 1, true);
            Bench($"4.5 physical planner, {size:N0} tiles × {repeat:N0}: find and step", fast => (Func<(int, double, double, double)>)(() => Run(fast, true)),
                (a, b) => a == b && a.Item1 == size + 1, true);
        }

        var labels = Enumerable.Range(0, 100).Select(_ => new Hud.Label()).ToArray();
        Bench<int>("4.5 HUD, 100 live labels × 1,000 restarts", fast =>
        {
            Hud.playing.Clear();
            foreach (var label in labels) { label.slot = -1; Hud.Play(label); }
            var linear = new List<Hud.Label>(labels);
            return () =>
            {
                for (int n = 0; n < 1000; n++)
                    foreach (var label in labels)
                        if (fast) Hud.Play(label);
                        else if (!linear.Contains(label)) linear.Add(label);
                return (fast ? Hud.playing : linear).Count;
            };
        }, (a, b) => a == 100 && b == 100, true);
        Hud.playing.Clear();

        var ticks = Enumerable.Range(0, 60).Select(_ => Shell<ErrorMeterTick>()).ToArray();
        Bench<float>("4.5 HUD, 60 live ticks × 1,000 restarts", fast =>
        {
            Hud.fading.Clear();
            Hud.fadeSlots.Clear();
            foreach (var tick in ticks) Hud.Fade(new Hud.TickFade { tick = tick });
            var linear = new List<Hud.TickFade>(Hud.fading);
            return () =>
            {
                for (int n = 0; n < 1000; n++)
                    foreach (var tick in ticks)
                    {
                        var fade = new Hud.TickFade { tick = tick, duration = n };
                        if (fast) { Hud.Fade(fade); continue; }
                        int i = 0;
                        while (i < linear.Count && !ReferenceEquals(linear[i].tick, tick)) i++;
                        if (i < linear.Count) linear[i] = fade;
                        else linear.Add(fade);
                    }
                return (fast ? Hud.fading : linear).Sum(f => f.duration);
            };
        }, (a, b) => a == b);
        Hud.fading.Clear();
        Hud.fadeSlots.Clear();
        VirtualFixture.IdleAnimations45();
    }
}

internal sealed partial class VirtualFixture
{
    internal static void IdleAnimations45()
    {
        using var s = Tiny(new float[4001]);
        s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = TrackAnimationType.Fade, ["beatsAhead"] = 3f,
            ["trackDisappearAnimation"] = TrackAnimationType2.Fade, ["beatsBehind"] = 4f }), 0);
        for (int i = 1; i <= 1000; i++)
            s.Add(Event(i * 4, E.SetSpeed, new() { ["speedType"] = SpeedType.Bpm, ["beatsPerMinute"] = 120f + i % 2 }), i);
        Build(s);
        var sink = new VirtualFixture();
        s.Seek(0, 0, sink);
        s.Advance(.1, sink);
        Warm("4.5 idle Advance × 1,000, 1,000 speed changes", () =>
        {
            for (int i = 0; i < 1000; i++) s.Advance(.1, sink);
        }, 20);
    }
}
