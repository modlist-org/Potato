using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using System.Threading;
using ADOFAI;
using DG.Tweening;
using DG.Tweening.Core;
using Potato;
using UnityEngine;
using E = ADOFAI.LevelEventType;

internal sealed partial class VirtualFixture
{
    private static void Streaming()
    {
        var path = Path.Combine(Path.GetDirectoryName(typeof(VirtualFixture).Assembly.Location), Guid.NewGuid() + ".adofai");
        try
        {
            string json = "{\"actions\":[{\"eventType\":\"Twirl\",\"floor\":2},{\"floor\":1,\"eventType\":\"Bookmark\"}," +
                "{\"eventType\":\"Twirl\",\"floor\":1},{\"floor\":2,\"eventType\":\"Twirl\"}]," +
                "\"decorations\":[],\"settings\":{\"song\":\"" + new string('x', 1048408) +
                "\\u2603\\\"한글\",\"version\":19},\"pathData\":\"R5!\"}";
            File.WriteAllText(path, json, System.Text.Encoding.UTF8);
            using (var d = StreamingChartLoader.Scan(path, CancellationToken.None))
            {
                Check(!d.UseStock && d.Angles[1] == 72 && d.Angles[2] == 999 && d.Mixed[1] == 2 &&
                    d.TwirlBits[0] == 2 && d.Presence[0] == 6, d.Reason ?? "reordered path");
                Check(((string)StreamingChartLoader.ScanSettingsOnly(path)["song"]).EndsWith("☃\"한글"), "settings");
            }
            File.WriteAllText(path, "{\"settings\":{\"version\":19,\"offset\":1e5},\"actions\":[],\"angleData\":[1E-05,-2e+1]}");
            using (var d = StreamingChartLoader.Scan(path, default, true))
                Check(!d.UseStock && Convert.ToSingle(d.Settings["offset"]) == 100000 && d.Angles[0] == 1e-5f &&
                    d.Angles[1] == -20 && System.Text.Encoding.UTF8.GetString(d.SettingsSource).Contains("1.0e5"), "scientific input");
            File.WriteAllText(path, "{\"settings\":{\"version\":13,\"defaultBGShapeType\":\"none\"},\"angleData\":[0],," +
                "\"actions\":[{\"floor\":1,\"eventType\":\"MoveDecorations\",\"visible\":true,\"visible\":false}] \"decorations\":[]}");
            using (var d = StreamingChartLoader.Scan(path, default))
                Check(!d.UseStock && Equals(d.Decode(d.Actions[0])["visible"], false), "legacy separators and last key");
            foreach (string bad in new[] { "1e", "1e-", "1.E2", "1e++2", "1e999", "01", "tru", "\"x\\u1x00\"", "[1}", new string('[', 513) + new string(']', 513) })
            {
                File.WriteAllText(path, "{\"settings\":{\"version\":19},\"actions\":[],\"angleData\":[0],\"extra\":" + bad + ",\"n\":1}");
                using var d = StreamingChartLoader.Scan(path, CancellationToken.None);
                Check(d.UseStock, "Invalid token accepted: " + bad);
                using var editor = StreamingChartLoader.Scan(path, default, true);
                Check(editor.Status != LoadResult.Successful, "Editor accepted malformed token: " + bad);
            }
            File.WriteAllText(path, "{\"settings\":{\"version\":15},\"angleData\":[0],\"actions\":[{\"floor\":0,\"active\":false,\"eventType\":\"Pause\"}]}");
            using (var d = StreamingChartLoader.Scan(path, CancellationToken.None))
                Check(!d.UseStock && d.Status == LoadResult.Successful, "v15 virtual admission");
            // Large arrays are split between workers and most decimals skip the parser.
            var random = new System.Random(264);
            var words = new string[400000];
            for (int i = 0; i < words.Length; i++)
            {
                int digits = random.Next(0, 9);
                words[i] = i % 997 == 0 ? new[] { "-0", "-0.0", "0.0", "1E-05", "999", "16777217.5", "123456789", "0.00000001" }[i / 997 % 8] :
                    (random.Next(3) == 0 ? "-" : "") + random.Next(random.Next(1, 100000)) +
                    (digits == 0 ? "" : "." + random.Next(100000000).ToString("D8").Substring(0, digits));
            }
            File.WriteAllText(path, "{\"settings\":{\"version\":19},\"angleData\":[" + string.Join(", ", words, 0, 200000) + ",\n" +
                string.Join(",", words, 200000, 200000) + "],\"actions\":[]}");
            using (var d = StreamingChartLoader.Scan(path, default))
            {
                Check(!d.UseStock && d.Angles.Length == words.Length, d.Reason ?? "split angles");
                for (int i = 0; i < words.Length; i++)
                {
                    float expected = float.Parse(words[i], System.Globalization.CultureInfo.InvariantCulture);
                    if (words[i] == "-0") expected = 0; // A whole number has no sign at zero.
                    Check(BitConverter.SingleToInt32Bits(d.Angles[i]) == BitConverter.SingleToInt32Bits(expected), "angle " + words[i]);
                }
            }
            try { StreamingChartLoader.Scan(path, new CancellationToken(true)); throw new Exception("not cancelled"); }
            catch (OperationCanceledException) { }
        }
        finally { File.Delete(path); }
    }

    private static void Triggers()
    {
        using var s = Tiny(0, 0, 0, 0);
        s.Add(Event(1, E.RepeatEvents, new() { ["tag"] = "a", ["repetitions"] = 2,
            ["interval"] = 1f, ["repeatType"] = RepeatType.Beat }), 0);
        s.Add(Event(1, E.Flash, new() { ["eventTag"] = "xx a" }), 1);
        s.Add(Event(1, E.SetConditionalEvents, new() { ["perfectTag"] = "claim", ["hitTag"] = "claim",
            ["onCheckpointTag"] = "claim", ["veryEarlyTag"] = "NONE" }), 2);
        s.Add(Event(1, E.KillPlayer, new() { ["eventTag"] = "claim" }), 3);
        s.Add(Event(1, E.ShakeScreen, new() { ["eventTag"] = "claim" }), 4);
        s.Add(Event(1, E.SetInputEvent, new() { ["targetEventTag"] = "a" }), 5);
        s.Add(Event(1, E.CustomBackground, new() { ["eventTag"] = "a", ["bgImage"] = "test" }), 6);
        var inactive = Event(2, E.CustomBackground, new() { ["bgImage"] = "other" });
        inactive.active = false;
        s.Add(inactive, 7);
        Build(s);
        s.Read(1, out var start);
        int flashes = 0, images = 0;
        foreach (var cmd in s.Commands)
        {
            if (cmd.Type == E.Flash)
            {
                Check(cmd.Manual && cmd.StartTime == start.EntryTime + flashes * .5, "input/manual repeat");
                flashes++;
            }
            if (cmd.Type == E.KillPlayer) Check(cmd.ConditionalMask == 0, "solo");
            if (cmd.Type == E.ShakeScreen) Check(cmd.ConditionalMask == 263, "conditional mask");
            if (cmd.Type == E.SetInputEvent) Check(s.InputTargets(cmd.Key).Count == 6, "binding count");
            if (cmd.BackgroundImage) images++;
        }
        Check(flashes == 3 && images == 2, "tag and image passes");
        var sink = new VirtualFixture();
        s.Dispatch(1, VirtualPhase.EarlyPerfect, sink);
        s.Dispatch(1, VirtualPhase.Checkpoint, sink);
        Check(sink.emitted == 2, "conditional dispatch");
    }

    internal static void Synthetic()
    {
        Streaming();
        using (var s = Tiny(0, 0, 0))
        {
            for (int i = 0; i < 100; i++)
                s.Add(Event(1, E.SetSpeed, new() { ["speedType"] = SpeedType.Multiplier, ["bpmMultiplier"] = 128f }), i);
            s.Add(Event(2, E.SetSpeed, new() { ["speedType"] = SpeedType.Bpm, ["beatsPerMinute"] = 120f }), 100);
            Build(s);
            s.Read(1, out var a); s.Read(2, out var b); s.Read(3, out var c);
            Check(double.IsPositiveInfinity(a.Speed) && a.EntryTime == b.EntryTime && b.Speed == 1 &&
                c.EntryTime == b.EntryTime + .5, "overflow tie and absolute BPM recovery");
        }
        Triggers();
        var rng = new System.Random(30);
        for (int i = 0; i < 1_000_000; i++)
        {
            FloorSample prior = new() { NumPlanets = rng.Next(2, 4), CCW = (i & 1) != 0, MidSpin = (i & 2) != 0 };
            FloorSample floor = new() { NumPlanets = rng.Next(2, 4), CCW = (i & 4) != 0, AngleLength = rng.NextDouble() * 7 };
            double old = rng.NextDouble() * 7, speed = rng.Next(1, 32769), beat = rng.NextDouble();
            double last = rng.NextDouble(), reference = last;
            float exit = (float)(rng.NextDouble() * 26 - 13);
            bool cw = !prior.CCW;
            StockHit(old, exit, speed, cw, beat, prior, floor, ref reference, out var a, out var b);
            VirtualGameplayStep.StepHit(old, exit, speed, cw, beat, prior, floor, ref last, out var x, out var y);
            double threshold = b + (cw ? -.5f : .5f) * (MathF.PI / 180f);
            double angle = threshold + ((i % 3) - 1) * 1e-12;
            Check(last == reference && a == x && b == y &&
                VirtualGameplayStep.Due(cw, angle, y) == (cw ? angle > threshold : angle < threshold), "StepHit/Due");
        }
        Console.WriteLine("1,000,000 StepHit/Due cases PASS");
        using (var s = Tiny(0))
        {
            s.Add(Event(1, E.Flash, new()), 0);
            Build(s);
            var sink = new VirtualFixture();
            s.Seek(0, 0, sink);
            // Repeat a scheduled index to exercise the update cap independently of the expansion limit.
            var timed = AccessTools.FieldRefAccess<VirtualFloorStore, List<int>>("timed")(s);
            Check(timed.Count == 1, "Flash not scheduled");
            while (timed.Count < 1_000_002) timed.Add(timed[0]);
            sink.emitted = 0;
            s.Advance(1, sink);
            Check(sink.emitted == 1_000_001, "scrVfxPlus.Update visit cap");
            s.Advance(1, sink);
            Check(sink.emitted == 1_000_002, "capped frame lost pending event");
            Console.WriteLine("#24 1,000,001 visits + next-frame resume PASS");
        }
        CheckRoutes((E[])Enum.GetValues(typeof(E)));
        Check(EventRouteTable.Route((E)35793570) == VirtualEventRoute.Pinned, "KeyLimiter");
        using (var s = Tiny(0, 999, 90, 180, 0, 0))
        {
            s.Add(Event(1, E.Twirl, new()), 0);
            s.Add(Event(1, E.Twirl, new()), 1);
            s.Add(Event(2, E.MultiPlanet, new() { ["planets"] = 3 }), 2);
            s.Add(Event(2, E.Hold, new() { ["duration"] = 1, ["distanceMultiplier"] = 50 }), 3);
            s.Add(Event(3, E.FreeRoam, new() { ["duration"] = 4, ["size"] = new Vector2(2, 2),
                ["positionOffset"] = new Vector2(1, 2) }), 4);
            s.Add(Event(3, E.FreeRoamRemove, new() { ["position"] = Vector2.one, ["size"] = Vector2.one }), 5);
            s.Add(Event(4, E.Twirl, new()), 6);
            Build(s);
            s.Read(1, out var a); s.Read(2, out var b); s.Read(3, out var c); s.Read(4, out var d);
            Check(a.MidSpin && a.Swirl && !a.CCW && a.NumPlanets == 3 && a.EntryTime == b.EntryTime, "midspin");
            Check(a.StartPos.x == 1 && Math.Abs(b.StartPos.x) < .00001f && b.HoldDistance == 1.5f &&
                Math.Abs(c.OffsetPos.y - 1.5f) < .00001f && d.CCW, "geometry/hold/twirl");
            Check(s.LowerBound(a.EntryTime) == 1 && s.UpperBound(a.EntryTime) == 3, "stable ties");
            Check(s.HitSelect(0) == 2 && s.HitRank(3) == 1, "rank");
            s.ReadCell(0, 2, out var cell);
            Check(c.FreeRoam && c.ExtraBeats >= 2 && Math.Abs(cell.StartPos.y - c.StartPos.y - 3) < 1e-5, "freeroam");
            s.ReadCell(0, 3, out cell);
            Check(!cell.Landable && cell.StartPos.x == 99999, "removed");
        }
        using (var s = Tiny(0, 0, 0, 0))
        {
            s.Add(Event(1, E.SetSpeed, new() { ["speedType"] = SpeedType.Bpm, ["beatsPerMinute"] = 240f,
                ["angleOffset"] = 90f }), 0);
            s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = TrackAnimationType.Fade,
                ["trackDisappearAnimation"] = TrackAnimationType2.Fade, ["beatsAhead"] = 0f }), 1);
            Build(s);
            s.Read(1, out var a); s.Read(2, out var b);
            Check(Math.Abs(a.Speed - 4f / 3) < 1e-5 && b.Speed == 2 && Math.Abs(b.EntryTime - .875) < .00001, "offset speed");
            s.Eval(0, .125, out var pose);
            Check(Math.Abs(pose.Opacity - .5f) < .00001f, "fade in");
            s.Eval(0, .625, out pose);
            Check(Math.Abs(pose.Opacity - .5f) < .00001f, "fade out");
        }
        using (var s = Tiny(new float[99999]))
        {
            for (int i = 0; i < 2; i++)
                s.Add(Event(0, E.MoveTrack, new() { ["startTile"] = Tuple.Create(0, TileRelativeTo.Start),
                    ["endTile"] = Tuple.Create(0, TileRelativeTo.End), ["duration"] = 2f, ["ease"] = Ease.Linear,
                    ["angleOffset"] = i * 90f, ["positionOffset"] = new Vector2(i == 0 ? 10 : 3, float.NaN) }), i);
            Build(s);
            var sink = new VirtualFixture();
            s.Seek(0, 0, sink);
            s.Eval(99999, .25, out var first);
            Check(s.RangeActivationCount == 1 && first.Position.x == 99999 + 2.5f, "100k range");
            s.Advance(.25, sink);
            s.Eval(123, .75, out var second);
            Check(s.RangeActivationCount == 2 && second.Position.x == 129.5f && sink.emitted == 1, "Kill(true)");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < s.Count; i++) s.Eval(i, .75, out second);
            Check(GC.GetAllocatedBytesForCurrentThread() == before, "Eval allocated");
        }
        using (var s = Tiny(0, 0, 0, 0, 0))
        {
            s.Add(Event(0, E.RepeatEvents, new() { ["repeatType"] = RepeatType.Floor, ["floorCount"] = 2,
                ["gapLength"] = 2, ["executeOnCurrentFloor"] = true, ["tag"] = "loop" }), 0);
            s.Add(Event(0, E.RecolorTrack, new() { ["trackColorType"] = TrackColorType.Stripes,
                ["trackColor"] = "ff0000", ["secondaryTrackColor"] = "0000ff", ["trackGlowIntensity"] = 80f,
                ["startTile"] = Tuple.Create(1, TileRelativeTo.ThisTile), ["endTile"] = Tuple.Create(0, TileRelativeTo.ThisTile),
                ["eventTag"] = "loop" }), 1);
            Build(s);
            Check(s.Ranges.Count == 3 && s.Ranges[2].Lo == 4 && s.Ranges[2].Hi == 5, "floor repeat");
            var sink = new VirtualFixture();
            s.Seek(0, 0, sink);
            s.Advance(2.5, sink);
            s.Eval(5, 2.5, out var stripe);
            Check(stripe.Color.b == 1 && stripe.Color.r == 0 && stripe.Glow == .8f, "recolor");
            s.Seek(0, 0, sink);
            s.Eval(5, 0, out stripe);
            Check(stripe.Color.r == 1 && stripe.Glow == 1, "range reset");
        }
        Console.WriteLine("66/66 routes; stream, triggers, geometry, timing, rank, midspin, twirl, speed, hold, freeroam, fade, 100k range, zero-allocation Eval passed");
        Tracks45();
    }

    // 4.5 track animation. Poses are driven through SetFrame and Advance as the Vfx prefix does.
    private static VirtualFloorStore Track(TrackAnimationType arrival, TrackAnimationType2 departure, float pitch,
        params LevelEvent[] more)
    {
        var s = Tiny(new float[12]);
        s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = arrival, ["trackDisappearAnimation"] = departure,
            ["beatsAhead"] = 1f, ["beatsBehind"] = 0f }), 0);
        for (int i = 0; i < more.Length; i++) s.Add(more[i], i + 1);
        s.Seal();
        s.BuildPath(1);
        s.Apply(120, pitch, pitch, 1, .5);
        return s;
    }

    private static LevelEvent Range(E type, int floor, float duration, Dictionary<string, object> data, Ease ease = Ease.Linear,
        int first = 0, int last = 0)
    {
        data["startTile"] = Tuple.Create(first, TileRelativeTo.Start);
        data["endTile"] = Tuple.Create(last, last == 0 ? TileRelativeTo.End : TileRelativeTo.Start);
        data["duration"] = duration;
        data["ease"] = ease;
        if (type == E.MoveTrack && !data.ContainsKey("positionOffset")) data["positionOffset"] = new Vector2(float.NaN, float.NaN);
        var e = Event(floor, type, data);
        foreach (string key in type == E.MoveTrack ? new[] { "positionOffset", "rotationOffset", "scale", "opacity" } :
            new[] { "trackColor", "secondaryTrackColor", "trackColorType", "trackColorAnimDuration", "trackColorPulse",
                "trackPulseLength", "trackStyle", "trackTexture", "trackTextureScale", "trackGlowIntensity" })
            if (!data.ContainsKey(key))
            {
                e.disabled[key] = true;
                if (key.EndsWith("rackColor")) data[key] = "ffffffff";
            }
        return e;
    }

    private static double Show(VirtualFloorStore s, double raw, double real, float pitch, float cal, bool started = true,
        float volume = 0, int current = 0)
    {
        double song = s.VisualTime(raw, started);
        s.SetFrame(song, (float)real, (float)real, pitch, cal, volume, current, false);
        if (started) s.Advance(raw, new VirtualFixture());
        return song;
    }

    private static bool Near(float a, float b, float tolerance = 1e-3f) => Math.Abs(a - b) <= tolerance;

    private static void Animations(float pitch, float cal)
    {
        const double dt = 1 / 60d;
        var sink = new VirtualFixture();
        TilePose p;
        float duration = .25f / pitch, step = (float)dt / duration + 2e-3f;

        // 1. Raw song time before the start is the audio uptime. It must leave no trace.
        foreach (bool leaving in new[] { false, true })
        {
            var runs = new List<float>[2];
            for (int poisoned = 0; poisoned < 2; poisoned++)
            {
                using var s = Track(leaving ? TrackAnimationType.None : TrackAnimationType.Fade,
                    leaving ? TrackAnimationType2.Fade : TrackAnimationType2.None, pitch);
                var run = runs[poisoned] = new();
                s.Seek(0, 0, sink, cal);
                double real = 10;
                for (int i = 0; i < 60 * poisoned; i++, real += dt)
                {
                    double held = Show(s, 5000 + real, real, pitch, cal, false);
                    // 2. A future arrival stays hidden and an early departure stays visible.
                    s.Eval(8, held, out p);
                    Check(p.Opacity == (leaving ? 1 : 0), "held tile");
                }
                for (int i = 0; i < 300; i++)
                {
                    double song = Show(s, i * dt * pitch, real + i * dt, pitch, cal);
                    s.Eval(6, song, out p);
                    run.Add(p.Opacity);
                }
                Check(run[0] == (leaving ? 1 : 0) && run[299] == (leaving ? 0 : 1) && run.FindAll(v => v > 0 && v < 1).Count > 3,
                    "fade did not animate");
            }
            for (int i = 0; i < 300; i++) Check(Near(runs[0][i], runs[1][i], step), "poisoned clock");
        }
        using (var s = Track(TrackAnimationType.Fade, TrackAnimationType2.None, pitch))
        {
            s.Seek(0, 0, sink, cal);
            for (int i = 0; i < 40; i++)
            {
                double held = Show(s, 5000 + i, 10 + i * dt, pitch, cal, false);
                s.Eval(1, held, out p);
                Check(Near(p.Opacity, Math.Min(1, (float)(i * dt) / duration), 2e-3f), "held arrival must follow real time");
            }
        }

        // 3. After a checkpoint seek, song time starts below the seek time.
        using (var s = Track(TrackAnimationType.None, TrackAnimationType2.None, pitch,
            Range(E.MoveTrack, 4, 0, new() { ["positionOffset"] = new Vector2(0, 5) })))
        {
            s.Read(4, out var f);
            double seek = f.EntryTime + .02;
            s.Seek(5, seek, sink, cal);
            foreach (double d in new[] { -.1, -.03, 0, .02 })
            {
                s.Eval(7, Show(s, seek + d, 10.1 + d / pitch, pitch, cal), out p);
                Check(Near(p.Position.y, 5), $"checkpoint window reverted a move at {d}: {p.Position.x},{p.Position.y}");
            }
        }

        // 4. A floor's arrival scrub runs after the scrubbed moves of earlier floors. Running tweens survive it.
        foreach (TrackAnimationType type in Enum.GetValues(typeof(TrackAnimationType)))
            foreach (float beats in new[] { 0f, 1f })
            {
                if (type == TrackAnimationType.None) continue;
                using var s = Track(type, TrackAnimationType2.None, pitch,
                    Range(E.MoveTrack, 0, beats, new() { ["opacity"] = 50f, ["scale"] = new Vector2(50, 200),
                        ["positionOffset"] = new Vector2(0, 3), ["rotationOffset"] = 30f }),
                    Range(E.MoveTrack, 4, 0, new() { ["opacity"] = 70f, ["scale"] = new Vector2(70, 170),
                        ["positionOffset"] = new Vector2(2, 1), ["rotationOffset"] = 40f }));
                s.Seek(0, 0, sink, cal);
                s.Eval(10, Show(s, 0, 10, pitch, cal), out p);
                s.Eval(10, Show(s, 1, 10 + 1 / pitch, pitch, cal), out p);
                bool hidden = beats == 0;
                bool vertical = type is TrackAnimationType.Drop or TrackAnimationType.Rise;
                bool scales = vertical || type is TrackAnimationType.Grow or TrackAnimationType.Grow_Spin or TrackAnimationType.Extend;
                bool moves = vertical || type is TrackAnimationType.Assemble or TrackAnimationType.Assemble_Far;
                bool turns = type is TrackAnimationType.Grow_Spin or TrackAnimationType.Assemble or TrackAnimationType.Assemble_Far;
                Check(p.Opacity == (hidden && type == TrackAnimationType.Fade ? 0 : .5f), type + " opacity");
                Check(p.Scale.x == (hidden && scales ? 0 : .5f) && p.Scale.y == (hidden && scales ? 0 : 2), type + " scale");
                Check(Near(p.Position.y, !hidden || !moves ? 3 : vertical ? type == TrackAnimationType.Drop ? 8 : -8 : 0), type + " position");
                Check(p.Euler.z == (!hidden || !turns ? 30 : type == TrackAnimationType.Grow_Spin ? -180 : 0), type + " rotation");
                s.Read(4, out var f);
                double song = f.EntryTime + .001;
                s.Eval(10, Show(s, song, 10 + song / pitch, pitch, cal), out p);
                Check(p.Opacity == .7f && p.Scale.x == .7f && p.Scale.y == 1.7f && Near(p.Position.x, 12) && Near(p.Position.y, 1) &&
                    p.Euler.z == 40, type + " live move after the seek");
            }

        // 5. Scale tweens start from the current axes.
        foreach (var type in new[] { TrackAnimationType2.Shrink, TrackAnimationType2.Shrink_Spin, TrackAnimationType2.Retract })
        {
            using var s = Track(TrackAnimationType.None, type, pitch,
                Range(E.MoveTrack, 0, 0, new() { ["scale"] = new Vector2(50, 200) }));
            s.Seek(0, 0, sink, cal);
            Vector3 last = new(.5f, 2);
            int moving = 0;
            for (int i = 0; i < 240; i++)
            {
                s.Eval(3, Show(s, i * dt * pitch, 10 + i * dt, pitch, cal), out p);
                Check(Math.Abs(p.Scale.x - last.x) <= .5f * 2 * step && Math.Abs(p.Scale.y - last.y) <= 2 * 2 * step &&
                    Near(p.Scale.y, p.Scale.x * 4), type + " scale jump");
                if (p.Scale.x != last.x) moving++;
                last = p.Scale;
            }
            Check(moving > 5 && last.x == 0 && last.y == 0, type + " end");
        }
        foreach (var type in new[] { TrackAnimationType.Grow, TrackAnimationType.Grow_Spin, TrackAnimationType.Drop,
            TrackAnimationType.Rise, TrackAnimationType.Extend })
        {
            using var s = Track(type, TrackAnimationType2.None, pitch,
                Range(E.MoveTrack, 1, 0, new() { ["scale"] = new Vector2(50, 200) }));
            s.Seek(0, 0, sink, cal);
            bool vertical = type is TrackAnimationType.Drop or TrackAnimationType.Rise;
            s.Read(8, out var f);
            double appear = f.EntryTime - (vertical ? 1 : .5), before = appear - 1e-3;
            Show(s, 0, 10, pitch, cal);
            s.Eval(8, Show(s, before, 10 + before / pitch, pitch, cal), out p);
            Check(p.Scale.x == .5f && p.Scale.y == 2, type + " scale before arrival");
            s.Eval(8, Show(s, appear, 10 + appear / pitch, pitch, cal), out p);
            bool reset = type == TrackAnimationType.Extend;
            Check(Near(p.Scale.x, reset ? 0 : .5f, .02f) && Near(p.Scale.y, reset ? 0 : 2, .02f), type + " first arrival frame");
            s.Eval(8, Show(s, appear + 1, 10 + (appear + 1) / pitch, pitch, cal), out p);
            Check(p.Scale.x == 1 && p.Scale.y == 1, type + " arrival end");
        }

        // 7. A recolour blends from the colour it found, not from one that keeps changing.
        foreach (var from in new[] { TrackColorType.Rainbow, TrackColorType.Glow, TrackColorType.Blink, TrackColorType.Switch,
            TrackColorType.Volume })
        {
            using var s = Track(TrackAnimationType.None, TrackAnimationType2.None, pitch,
                Range(E.RecolorTrack, 0, 0, new() { ["trackColor"] = "ff204080", ["secondaryTrackColor"] = "10c0f0ff",
                    ["trackColorType"] = from, ["trackColorAnimDuration"] = 1.7f, ["trackColorPulse"] = TrackColorPulse.None,
                    ["trackPulseLength"] = 10 }),
                Range(E.RecolorTrack, 2, 2, new() { ["trackColor"] = "00ff00ff", ["trackColorType"] = TrackColorType.Single }));
            s.Seek(0, 0, sink, cal);
            s.Read(2, out var f);
            Show(s, 0, 10, pitch, cal);
            double start = 10 + f.EntryTime / pitch;
            float length = 1 / pitch;
            s.Eval(5, Show(s, f.EntryTime, start, pitch, cal, true, .3f), out p);
            var source = p.Color;
            if (from == TrackColorType.Rainbow) Check(source.a == 1, "Rainbow keeps the tile's alpha");
            for (int i = 1; i < 10; i++)
            {
                s.Eval(5, Show(s, f.EntryTime + i * .1, start + i * .1 / pitch, pitch, cal, true, .3f + i * .05f), out p);
                var expected = Color.LerpUnclamped(source, new Color(0, 1, 0, 1), i * .1f / pitch / length);
                Check(Near(p.Color.r, expected.r, .003f) && Near(p.Color.g, expected.g, .003f) && Near(p.Color.b, expected.b, .003f) &&
                    Near(p.Color.a, expected.a, .003f), from + " blend source moved");
            }
        }
        using (var s = Track(TrackAnimationType.None, TrackAnimationType2.None, pitch,
            Range(E.RecolorTrack, 0, 0, new() { ["trackColor"] = "ff204066", ["trackColorType"] = TrackColorType.Single }),
            Range(E.RecolorTrack, 2, 0, new() { ["trackColorType"] = TrackColorType.Rainbow, ["trackColor"] = "ff2040ff" })))
        {
            s.Seek(0, 0, sink, cal);
            Show(s, 0, 10, pitch, cal);
            s.Eval(5, Show(s, 2, 10 + 2 / pitch, pitch, cal), out p);
            Check(Near(p.Color.a, 0x66 / 255f), "Rainbow alpha after a recolour");
        }
    }

    // 6. Compare with a tween DOTween itself evaluates.
    private static void Eases()
    {
        var ready = AccessTools.Field(typeof(DOTween), "initialized");
        // Binding the overload by name avoids the legacy UnityEngine facade its siblings reference.
        var to = AccessTools.Method(typeof(DOTween), "To", new[] { typeof(DOGetter<float>), typeof(DOSetter<float>), typeof(float), typeof(float) });
        var setEase = Array.Find(typeof(TweenSettingsExtensions).GetMethods(), m => m.Name == "SetEase" &&
            m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(Ease)).MakeGenericMethod(typeof(Tween));
        bool old = (bool)ready.GetValue(null);
        ready.SetValue(null, true);
        try
        {
            foreach (Ease ease in Enum.GetValues(typeof(Ease)))
            {
                if (ease is Ease.INTERNAL_Zero or Ease.INTERNAL_Custom or Ease.Unset) continue;
                using var s = Track(TrackAnimationType.None, TrackAnimationType2.None, 1,
                    Range(E.MoveTrack, 0, 2, new() { ["opacity"] = 0f }, ease));
                s.Seek(0, 0, new VirtualFixture(), 0);
                Show(s, 0, 0, 1, 0);
                float value = 1;
                var tween = (Tween)to.Invoke(null, new object[] { (DOGetter<float>)(() => value), (DOSetter<float>)(x => value = x), 0f, 1f });
                setEase.Invoke(null, new object[] { tween, ease });
                foreach (float t in new[] { .25f, .5f, .75f, .999f })
                {
                    tween.Goto(t);
                    s.Eval(5, Show(s, t, t, 1, 0), out var p);
                    Check(Near(p.Opacity, value, 1e-5f), $"{ease} at {t}: {p.Opacity} != {value}");
                }
                tween.Kill();
            }
        }
        finally { ready.SetValue(null, old); }
    }

    [System.Runtime.InteropServices.DllImport("__Internal")]
    private static extern void mono_add_internal_call(string name, RandomRange callback);
    private delegate float RandomRange(float min, float max);
    private static int draws;
    private static readonly RandomRange Draw = (min, max) => ++draws;
    private static readonly System.Reflection.FieldInfo Live = AccessTools.Field(typeof(VirtualFloorStore), "live");

    private static VirtualFloorStore Mixed(System.Random rng, int count, bool scatter, bool infinite)
    {
        var angles = new float[count];
        for (int i = 0; i < count; i++) angles[i] = rng.Next(8) == 0 ? 999 : rng.Next(12) * 30;
        var s = Tiny(angles);
        int k = 0;
        for (int i = 0; i < count - 2; i++)
        {
            if (rng.Next(6) == 0)
                s.Add(Event(i, E.SetSpeed, new() { ["speedType"] = SpeedType.Bpm, ["beatsPerMinute"] = 60f * rng.Next(1, 9) }), k++);
            if (infinite && i == count / 2)
                for (int n = 0; n < 100; n++)
                    s.Add(Event(i, E.SetSpeed, new() { ["speedType"] = SpeedType.Multiplier, ["bpmMultiplier"] = 128f }), k++);
            if (i != 0 && rng.Next(10) != 0) continue;
            var arrival = (TrackAnimationType)rng.Next(Enum.GetValues(typeof(TrackAnimationType)).Length);
            var departure = (TrackAnimationType2)rng.Next(Enum.GetValues(typeof(TrackAnimationType2)).Length);
            if (!scatter && departure is TrackAnimationType2.Scatter or TrackAnimationType2.Scatter_Far) departure = TrackAnimationType2.Fade;
            s.Add(Event(i, E.AnimateTrack, new() { ["trackAnimation"] = arrival, ["trackDisappearAnimation"] = departure,
                ["beatsAhead"] = (float)rng.Next(4), ["beatsBehind"] = (float)rng.Next(4) }), k++);
        }
        return s;
    }

    // Every start, one at a time, in (start, floor, arrival first) order.
    private static void Schedule()
    {
        mono_add_internal_call("UnityEngine.Random::Range(single,single)", Draw);
        var advance = AccessTools.Method(typeof(VirtualFloorStore), "AdvanceAnimations");
        var times = AccessTools.Method(typeof(VirtualFloorStore), "Times");
        var streams = AccessTools.Field(typeof(VirtualFloorStore), "streams");
        var random = AccessTools.FieldRefAccess<VirtualFloorStore, Dictionary<int, Vector3>>("randomOut");
        var capped = AccessTools.FieldRefAccess<VirtualFloorStore, bool>("capped");
        var row = streams.FieldType.GetGenericArguments()[0];
        System.Reflection.FieldInfo id = row.GetField("Id", AccessTools.all), end = row.GetField("End", AccessTools.all),
            departs = row.GetField("Out", AccessTools.all), style = row.GetField("Animation", AccessTools.all);
        var rng = new System.Random(45);
        int caps = 0, steps = 0;
        for (int round = 0; round < 60; round++)
        {
            bool scatter = round % 2 == 0;
            using var s = Mixed(rng, 160, scatter, round % 3 == 0);
            Build(s, 240);
            Live.SetValue(s, true);
            s.Seek(0, 0, new VirtualFixture(), 0);
            var items = new List<(float Start, int Id, bool Out, bool Scatter)>();
            bool any = false, assemble = false;
            foreach (object stream in (System.Collections.IEnumerable)streams.GetValue(s))
            {
                object anim = style.GetValue(stream);
                bool leaves = (bool)departs.GetValue(stream);
                var out2 = (TrackAnimationType2)anim.GetType().GetField("Out", AccessTools.all).GetValue(anim);
                var in2 = (TrackAnimationType)anim.GetType().GetField("In", AccessTools.all).GetValue(anim);
                assemble |= !leaves && in2 is TrackAnimationType.Assemble or TrackAnimationType.Assemble_Far;
                bool scatters = leaves && out2 is TrackAnimationType2.Scatter or TrackAnimationType2.Scatter_Far;
                any |= scatters;
                for (int i = (int)id.GetValue(stream); i < (int)end.GetValue(stream); i++)
                {
                    object window = times.Invoke(s, new[] { i, anim });
                    items.Add(((float)window.GetType().GetField(leaves ? "Disappear" : "Appear", AccessTools.all).GetValue(window),
                        i, leaves, scatters));
                }
            }
            items.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.Out.CompareTo(b.Out));
            var expected = new Dictionary<int, Vector3>(random(s));
            int at = 0;
            for (double time = 0; time < 60 && at < items.Count; steps++)
            {
                if (rng.Next(4) != 0) time += rng.NextDouble();
                if (rng.Next(3) == 0) time = Math.Max(time, items[at].Start);
                int floor = rng.Next(3) == 0 ? rng.Next(s.Count) : s.Count, budget = rng.Next(3) == 0 ? rng.Next(1, 6) : 1000;
                bool inclusive = rng.Next(2) == 0;
                draws = 0;
                int drawn = 0, left = budget;
                bool full = false;
                for (; at < items.Count; at++)
                {
                    var item = items[at];
                    if (item.Start > time || item.Start == time && (item.Id > floor || item.Id == floor && !inclusive)) break;
                    if (left == 0) { full = true; break; }
                    left--;
                    if (!item.Out || !any && !assemble) continue;
                    drawn++;
                    if (!item.Scatter) continue;
                    expected[item.Id] = new Vector3(drawn + 1, drawn + 2, drawn);
                    drawn += 2;
                }
                var args = new object[] { time, floor, inclusive, budget };
                advance.Invoke(s, args);
                Check((int)args[3] == left && capped(s) == full && draws == drawn, $"schedule budget {round} at {time}");
                if (full) caps++;
                var pending = new HashSet<(int, bool)>();
                foreach (object stream in (System.Collections.IEnumerable)streams.GetValue(s))
                    for (int i = (int)id.GetValue(stream); i < (int)end.GetValue(stream); i++) pending.Add((i, (bool)departs.GetValue(stream)));
                Check(pending.Count == items.Count - at, "schedule position");
                for (int i = at; i < items.Count; i++) Check(pending.Contains((items[i].Id, items[i].Out)), "schedule order");
            }
            foreach (var pair in expected) Check(random(s)[pair.Key] == pair.Value, "scatter random order");
        }
        Check(caps > 50, "schedule never capped");

        // Infinite speed used to make a NaN start that never left the scatter loop.
        using (var s = Tiny(new float[8]))
        {
            s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = TrackAnimationType.Fade,
                ["trackDisappearAnimation"] = TrackAnimationType2.Scatter, ["beatsAhead"] = 0f, ["beatsBehind"] = 0f }), 0);
            for (int i = 0; i < 100; i++)
                s.Add(Event(3, E.SetSpeed, new() { ["speedType"] = SpeedType.Multiplier, ["bpmMultiplier"] = 128f }), i + 1);
            Build(s);
            Live.SetValue(s, true);
            s.Seek(0, 0, new VirtualFixture(), 0);
            for (int i = 0; i < 100; i++)
            {
                Show(s, i * .1, i * .1, 1, 0);
                for (int tile = 0; tile < s.Count; tile++)
                {
                    s.Eval(tile, i * .1, out var p);
                    Check(!float.IsNaN(p.Opacity) && !float.IsNaN(p.Position.x) && !float.IsNaN(p.Scale.x), "NaN pose");
                }
            }
        }
        Console.WriteLine($"4.5 animation schedule: {steps} updates, {caps} capped, random order and infinite speed PASS");
    }

    private static void PoseOracle()
    {
        var rng = new System.Random(4501);
        long checks = 0, accepted = 0, dirtied = 0, tinted = 0, changed = 0, tiles = 0, bytes = 0;
        Ease[] eases = { Ease.Linear, Ease.OutSine, Ease.InOutFlash, Ease.OutBack, Ease.InExpo };
        for (int round = 0; round < 90; round++)
        {
            using var s = Mixed(rng, 120, true, round % 7 == 0);
            // Alternate dense charts with ones that leave most tiles alone.
            int k = 1000, ranges = round % 3 * 12;
            for (int i = 0; i < ranges; i++)
            {
                int first = rng.Next(1, 100);
                bool move = rng.Next(2) == 0;
                var data = move ? new Dictionary<string, object>() : new() { ["trackColorType"] = (TrackColorType)rng.Next(7),
                    ["trackColor"] = "ff804020", ["secondaryTrackColor"] = "10f02080", ["trackColorAnimDuration"] = (float)rng.Next(3),
                    ["trackColorPulse"] = (TrackColorPulse)rng.Next(3), ["trackPulseLength"] = 10 };
                if (move && rng.Next(2) == 0) data["opacity"] = (float)rng.Next(100);
                if (move && rng.Next(2) == 0) data["rotationOffset"] = (float)rng.Next(360);
                if (move && rng.Next(2) == 0) data["scale"] = new Vector2(rng.Next(200), rng.Next(200));
                if (move && rng.Next(2) == 0) data["positionOffset"] = new Vector2(rng.Next(5), rng.Next(3) == 0 ? float.NaN : rng.Next(5));
                if (!move && rng.Next(2) == 0) data["trackGlowIntensity"] = (float)rng.Next(100);
                data["gapLength"] = rng.Next(3);
                data["angleOffset"] = (float)rng.Next(-360, 360);
                if (rng.Next(5) == 0) data["eventTag"] = "manual";
                s.Add(Range(move ? E.MoveTrack : E.RecolorTrack, rng.Next(0, 100), rng.Next(3) == 0 ? 0 : (float)rng.NextDouble() * 6,
                    data, eases[rng.Next(eases.Length)], first, first + rng.Next(1, 20)), k++);
            }
            s.SetHitboxTags(null);
            float pitch = round % 2 == 0 ? 1 : 1.5f, cal = round % 4 < 2 ? 0 : .1f;
            s.Seal();
            s.BuildPath(1);
            s.Apply(240, pitch, pitch, 1, .25);
            Live.SetValue(s, true);
            var manual = new List<long>();
            foreach (var c in s.Commands) if (c.Manual) manual.Add(c.Key);
            double real = 5;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int current = attempt == 0 ? 0 : rng.Next(1, 100);
                s.Read(current, out var f);
                double raw = attempt == 0 ? 0 : f.EntryTime;
                s.Seek(current, raw, new VirtualFixture(), cal, (float)real);
                int held = rng.Next(20);
                double origin = raw - .1;
                var poses = new Queue<(PoseStamp Stamp, TilePose[] Poses)>();
                for (int frame = 0; frame < 120; frame++)
                {
                    double dt = rng.Next(12) == 0 ? rng.NextDouble() * .8 : rng.Next(8) == 0 ? 0 : 1 / 120d;
                    real += dt;
                    if (frame >= held) origin += dt * pitch;
                    if (manual.Count != 0 && rng.Next(10) == 0 && frame > held)
                        s.Fire(manual[rng.Next(manual.Count)], s.VisualTime(origin, true), new VirtualFixture());
                    while (current + 1 < s.Count && s.LowerBound(origin) > current + 1) current++;
                    double song = Show(s, frame < held ? 9000 + real : origin, real, pitch, cal, frame >= held, (float)rng.NextDouble(), current);
                    var now = new TilePose[s.Count];
                    foreach (var (stamp, before) in poses)
                    {
                        int first = rng.Next(s.Count - 1), last = Math.Min(s.Count, first + rng.Next(1, 257));
                        Span<uint> dirty = stackalloc uint[8], tint = stackalloc uint[8];
                        dirty.Fill(uint.MaxValue);
                        tint.Fill(uint.MaxValue);
                        long start = GC.GetAllocatedBytesForCurrentThread();
                        bool known = s.TryPoseChanges(in stamp, song, first, last, dirty, tint);
                        // The first call also pays for JIT.
                        if (checks != 0) bytes += GC.GetAllocatedBytesForCurrentThread() - start;
                        checks++;
                        if (!known) continue;
                        accepted++;
                        for (int i = first; i < last; i++)
                        {
                            s.Eval(i, song, out now[i]);
                            bool bit = (dirty[(i - first) >> 5] >> ((i - first) & 31) & 1) != 0;
                            bool colored = !bit && (tint[(i - first) >> 5] >> ((i - first) & 31) & 1) != 0;
                            var old = before[i];
                            if (colored)
                            {
                                if (!old.Color.Equals(now[i].Color)) tinted++;
                                (old.Color, old.TopGlow, old.BottomGlow) = (now[i].Color, now[i].TopGlow, now[i].BottomGlow);
                            }
                            bool same = System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref old, 1)).SequenceEqual(
                                System.Runtime.InteropServices.MemoryMarshal.AsBytes(now.AsSpan(i, 1)));
                            tiles++;
                            if (bit) dirtied++;
                            if (!same) changed++;
                            Check(same || bit, $"missed pose change: round {round}, attempt {attempt}, frame {frame}, tile {i}");
                        }
                    }
                    for (int i = 0; i < s.Count; i++) s.Eval(i, song, out now[i]);
                    poses.Enqueue((s.StampPose(song), now));
                    if (poses.Count > 3) poses.Dequeue();
                }
            }
        }
        Check(accepted > checks / 2 && dirtied < tiles / 2 && changed > 1000 && tinted > 1000 && bytes == 0,
            $"pose changes: {accepted}/{checks} accepted, {dirtied}/{tiles} dirty, {changed} changed, {bytes} B");
        Console.WriteLine($"4.5 pose changes: {accepted}/{checks} calls, {tiles} tiles, {dirtied} dirty, {changed} changed, {tinted} by colour alone, 0 missed, 0 B PASS");
    }

    private static void Bursts()
    {
        var rng = new System.Random(2);
        var angles = new float[4200];
        for (int i = 0; i < angles.Length; i++) angles[i] = i % 9 == 4 ? 999 : rng.Next(1, 12) * 30 + rng.Next(3) * .1f;
        using var s = Tiny(angles);
        int k = 0;
        for (int i = 5; i < angles.Length; i += rng.Next(3, 40))
        {
            s.Add(Event(i, E.Twirl, new()), k++);
            if (rng.Next(3) == 0)
                s.Add(Event(i, E.SetSpeed, new() { ["speedType"] = SpeedType.Bpm, ["beatsPerMinute"] = 100f * rng.Next(1, 40) }), k++);
        }
        Build(s, 1000);
        const double beat = .06;
        try
        {
            VirtualAttachmentsBridge.Index(s, 1, new() { 100, 2000 }, blocking: new());
            for (int size = 2; size <= 1000; size += size < 40 ? 1 : 37)
                for (int start = 1; start < 3000; start += 731)
                {
                    s.Read(start, out var prior);
                    double snapped = prior.EntryAngle, target = snapped + prior.AngleLength * (prior.CCW ? -1 : 1), last = prior.EntryTime;
                    float exit = (float)target;
                    double origin = last + VirtualGameplayStep.HitTime(exit, snapped, !prior.CCW, beat, prior.Speed);
                    s.Read(start + size, out var a); s.Read(start + size + 1, out var b); s.Read(start + 1, out var c);
                    double song = origin + (a.EntryTime + b.EntryTime) / 2 - c.EntryTime;
                    int native = start;
                    Vector3 position = Vector3.zero, walked = Vector3.zero;
                    while (native + 1 < s.Count)
                    {
                        double angle = snapped + (song - last) / beat * 3.1415927410125732 * prior.Speed * (prior.CCW ? -1 : 1);
                        if (!VirtualGameplayStep.Due(!prior.CCW, angle, target)) break;
                        float leave = (float)target;
                        s.Read(++native, out var floor);
                        StockHit(snapped, leave, prior.Speed, !prior.CCW, beat, prior, floor, ref last, out snapped, out target);
                        position += new Vector3(Mathf.Sin(leave), Mathf.Cos(leave), 0f) * 1f * floor.RadiusScale;
                        prior = floor;
                    }
                    for (int count = 2; count < 12; count++)
                        Check(s.RunDue(count, start, exit, origin, song, beat) == (native >= start + count) || native == start, "run gate");
                    int landing = s.FindLanding(start, song, origin, 1, exit, beat);
                    if (native == start) continue;
                    Check(landing == native, $"burst landing {start} + {size}: {landing} != {native}");
                    double time = VirtualGameplayStep.Tail(s, landing, out _, out double x, out double y);
                    Check(time == last && x == snapped && y == target, "burst tail");
                    Check(s.Walk(start, landing, exit, 0, ref walked) && walked == position && walked.x == position.x &&
                        walked.y == position.y, "burst position");
                }
            VirtualAttachmentsBridge.Index(s, 1, new() { 100 }, blocking: new() { 100 });
            Check(VirtualAttachmentsBridge.BurstEnd(1, 4000) == 100 && VirtualAttachmentsBridge.BurstEnd(100, 4000) == 4000, "burst barriers");
        }
        finally { VirtualAttachmentsBridge.ReleaseIndex(); }
        Console.WriteLine("4.5 bursts of 2..1000 tiles: gate, landing, angles, clock, position and pinned anchors PASS");
    }

    private static void Tracks45()
    {
        foreach (float pitch in new[] { 1f, 1.5f })
            foreach (float cal in new[] { 0f, .1f }) Animations(pitch, cal);
        Eases();
        Console.WriteLine("4.5 track animation: held start, checkpoint window, setup order, scale, eases and recolour PASS");
        Schedule();
        PoseOracle();
        Bursts();
    }
}
