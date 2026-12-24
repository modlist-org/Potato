using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ADOFAI;
using DG.Tweening;
using Potato;
using UnityEngine;
using E = ADOFAI.LevelEventType;

internal sealed partial class VirtualFixture
{
    static void Row(string name, double ms, long bytes) =>
        Console.WriteLine($"| 3.0 {name} | — | {ms:F3} / {bytes:N0} | — | PASS |");

    static void Warm(string name, Action run, int count, Action prepare = null)
    {
        prepare?.Invoke();
        run();
        var sw = new Stopwatch();
        long bytes = 0;
        for (int i = 0; i < count; i++)
        {
            prepare?.Invoke();
            long before = GC.GetAllocatedBytesForCurrentThread();
            sw.Start();
            run();
            sw.Stop();
            bytes += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Check(bytes == 0, $"{name}: {bytes} bytes");
        Row(name, sw.Elapsed.TotalMilliseconds / count, bytes);
    }

    internal static void Seedbean()
    {
        var tween = new VirtualTween { Start = 1, Duration = 2, To = Vector4.one, Ease = Ease.InQuad };
        Check(tween.Sample(3, out bool done).x == 1 && done && tween.Sample(2, out done).x == .25f && !done, "seek phase");
        Warm("VFX 100,000 eased lane samples", () =>
        {
            float sum = 0;
            for (int i = 0; i < 100000; i++) sum += tween.Sample(1 + i / 50000d, out _).x;
            Check(Math.Abs(sum - 33333) < 2, "eased samples");
        }, 10);
        string path = SeedbeanPath;
        Check(new FileInfo(path).Length == 640872701, "Seedbean primary file length");
        GC.Collect();
        var sw = new Stopwatch();
        long before = GC.GetAllocatedBytesForCurrentThread();
        sw.Start();
        using var draft = StreamingChartLoader.Scan(path, CancellationToken.None);
        sw.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(!draft.UseStock && draft.Status == LoadResult.Successful && draft.Version == 15 &&
            draft.LogicalFloorCount == 6770913 && draft.TwirlCount == 6155053 && draft.Actions.Count == 26986, draft.Reason ?? "primary counts");
        Row("Seedbean scan 611.18 MiB / 6,155,053 Twirls", sw.Elapsed.TotalMilliseconds, bytes);
        before = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        using var s = new VirtualFloorStore(draft);
        foreach (var row in draft.Actions)
        {
            var data = draft.Decode(row);
            E type = (E)row.TypeId;
            foreach (var key in new[] { "scale", "rotation", "opacity", "angleOffset", "beatsPerMinute", "bpmMultiplier" })
                if (data.TryGetValue(key, out var value)) data[key] = Convert.ToSingle(value);
            if (type == E.MultiPlanet) data["planets"] = (string)data["planets"] == "ThreePlanets" ? 3 : 2;
            if (type == E.SetSpeed) data["speedType"] = Enum.Parse(typeof(SpeedType), (string)data["speedType"]);
            if (type == E.PositionTrack)
            {
                var p = (List<object>)data["positionOffset"];
                data["positionOffset"] = new Vector2(Convert.ToSingle(p[0]), Convert.ToSingle(p[1]));
                var r = (List<object>)data["relativeTo"];
                data["relativeTo"] = Tuple.Create((int)r[0], (TileRelativeTo)Enum.Parse(typeof(TileRelativeTo), (string)r[1]));
            }
            s.Add(Event(row.Floor, type, data), row.Ordinal);
        }
        s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = TrackAnimationType.Fade, ["beatsAhead"] = 32f,
            ["trackDisappearAnimation"] = TrackAnimationType2.Fade, ["beatsBehind"] = 0f }), -1);
        s.Seal();
        draft.Dispose();
        sw.Stop();
        Row("Seedbean store + 26,986 typed action fixtures", sw.Elapsed.TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before);
        before = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        s.BuildPath(1);
        var geometry = sw.Elapsed.TotalMilliseconds;
        s.Apply(1000, 1, 1, 4, 60f / 1000);
        sw.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        s.Read(27473, out var speed);
        s.Read(s.Count - 1, out var last);
        Check(s.Count == 6770913 && s.PlayerHitCount == 6770901 && s.DenseBytes == 461268448 &&
            speed.Speed == 16 && s.HighestBPM == 32768000 && Math.Abs(last.EntryTime - 264.21416784033983) < 1e-8, "primary timing");
        int id = s.LowerBound(120);
        s.Read(id, out var sample);
        s.Eval(id, sample.EntryTime, out var pose);
        s.GetBounds(id, id + 1024, out var b, out var first, out var end);
        Check(id == 105333 && sample.EntryTime >= 120 && first <= sample.EntryTime && end >= sample.EntryTime && b.min.x <= pose.Position.x &&
            b.max.x >= pose.Position.x && b.min.y <= pose.Position.y && b.max.y >= pose.Position.y, "bounds");
        Row($"Seedbean 6,770,913 floors: geometry {geometry:F3} ms + timing {sw.Elapsed.TotalMilliseconds - geometry:F3} ms",
            sw.Elapsed.TotalMilliseconds, bytes);
        before = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        var tree = new BoundsHierarchy(s);
        sw.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(tree.NodeCount == 52897, "Seedbean BVH");
        Row("Seedbean BVH / 52,897 nodes", sw.Elapsed.TotalMilliseconds, bytes);
        Check(s.SimpleBounds, "Seedbean fast bounds disabled");
        for (int i = 0; i < s.Count; i += BoundsHierarchy.LeafSize)
        {
            int stop = Math.Min(i + BoundsHierarchy.LeafSize, s.Count);
            s.RenderBounds(i, stop, out var box, out var lo, out var hi);
            s.GetBounds(i, stop, out var expected, out var low, out var high);
            Check(box.Equals(expected) && lo == low && hi == high, "fast bounds or fade interval");
        }
        Warm("Seedbean BVH retime / 26,449 exact leaves", () => tree.Retime(s), 10);
        const int focus = 4700000;
        s.Read(focus, out var center);
        double time = center.EntryTime;
        s.Eval(focus, time, out var origin);
        var vp = Matrix4x4.identity;
        vp.m00 = vp.m11 = .05f;
        vp.m03 = -origin.Position.x * vp.m00;
        vp.m13 = -origin.Position.y * vp.m11;
        void Frame()
        {
            tree.Begin(vp, time, focus);
            bool found = false;
            while (tree.Next(out var tile, out _))
            {
                s.Read(tile, out var f);
                s.Eval(tile, time, out var p);
                Check(f.Id == tile && float.IsFinite(p.Position.x + p.Position.y + p.Opacity), "Seedbean sample");
                if (tile == focus) found = p.Position.Equals(origin.Position);
            }
            Check(found && tree.NodesVisited <= 4096 && tree.Samples <= 8192, "Seedbean focus not visible");
        }
        Frame();
        Warm($"Seedbean query + Read/Eval / {tree.Samples} samples at 4.7M", Frame, 100);
        var peak = long.Parse(File.ReadLines("/proc/self/status").Single(line => line.StartsWith("VmHWM:"))
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[1]);
        Check(peak < 1024 * 1024, "Seedbean peak RSS >= 1 GiB");
        Console.WriteLine($"| 3.0 Seedbean peak RSS through BVH query | < 1 GiB | {peak:N0} KiB | — | PASS |");
        Burst(s);
        using var straight = Tiny(new float[100010]);
        Build(straight, 10000000);
        Burst(straight, 1);
    }

    internal static void EventRoutes()
    {
        var types = (E[])Enum.GetValues(typeof(E));
        Warm("EventRouteTable / 66 types × 10,000", () =>
        {
            for (int i = 0; i < 10000; i++) CheckRoutes(types);
        }, 5);
    }

    internal static void BakePages()
    {
        var edge = new Vector2[84];
        var local = new Vector2[84];
        var uv = new Vector4[256 * edge.Length];
        var uv2 = new Vector4[uv.Length];
        edge[0] = new Vector2(1, 2);
        local[0] = new Vector2(3, 4);
        Warm("4.1 UV packing / 256 floors × 84 vertices", () =>
        {
            for (int i = 0; i < 256; i++)
            {
                int first = i * edge.Length;
                FloorTextureOffsets.Bake(edge, local, uv, uv2, first, new Vector4(.1f, .2f, .3f, .4f), i);
                Check(uv[first].Equals(new Vector4(1, 2, .3f, i)) &&
                    uv2[first].Equals(new Vector4(3, 4, .1f, .2f)), "packed angle / slot / translation");
            }
        }, 300);
    }

    internal static void EditorSeedbean()
    {
        var h = new HarmonyLib.Harmony("bench.editor");
        try
        {
            Metadata(h);
            var loader = new EditorLoader();
            var path = Path.Combine(Path.GetTempPath(), "tiny.adofai");
            File.WriteAllText(path, "{\"settings\":{\"version\":19},\"angleData\":[]}");
            var routeTimer = Stopwatch.StartNew();
            for (int i = 0; i < 10000; i++)
                Check(loader.Probe(path, VirtualTileMode.On, out _) == OpenRoute.Virtual &&
                    loader.Probe(path, VirtualTileMode.Off, out _) == OpenRoute.Stock, "one-floor toggle");
            routeTimer.Stop();
            Console.WriteLine($"| 4.1 one-floor On/Off × 10000 | — | {routeTimer.Elapsed.TotalMilliseconds:F3} ms | — | PASS |");
            GC.Collect();
            var sw = Stopwatch.StartNew();
            using var cold = StreamingChartLoader.Scan(SeedbeanPath, default, true);
            void Report(string name) => Console.WriteLine($"| 4.0 {name} | — | {sw.Elapsed.TotalMilliseconds:F3} ms | — | PASS |");
            Check(cold.Status == LoadResult.Successful, "cold scan");
            Report("editor scan cold");
            WaitForCache(SeedbeanPath);
            sw.Restart();
            using var draft = StreamingChartLoader.Scan(SeedbeanPath, default, true);
            Check(draft.Status == LoadResult.Successful && draft.LogicalFloorCount == 6770913, draft.Reason ?? "scan");
            Report("editor scan cached");
            Check(cold.SettingsSource.SequenceEqual(draft.SettingsSource) &&
                cold.Angles.AsSpan().SequenceEqual(draft.Angles) && cold.TwirlBits.AsSpan().SequenceEqual(draft.TwirlBits) &&
                cold.Presence.AsSpan().SequenceEqual(draft.Presence) && cold.Actions.SequenceEqual(draft.Actions) &&
                cold.Actions.All(row => cold.Source(row).SequenceEqual(draft.Source(row))), "cached chart parity");
            cold.Dispose();
            var rowFloors = draft.Actions.Select(row => row.Floor).ToArray();
            sw.Restart();
            using var d = new EditorDocument();
            Run(d.Bind(draft, default));
            draft.Dispose();
            Check(d.Count == 6770913 && d.Search("type:Twirl", 0, null) == 6155053 && d.Search("type:SetSpeed", 0, null) == 315 &&
                d.Search("type:PositionTrack", 0, null) == 26480 && d.Search("type:Bookmark", 0, null) == 133, "editor bind");
            Report("editor bind");
            sw.Restart();
            Project(d);
            Check(!d.Store.AnimatedTrack && d.Store.SimpleBounds, "Seedbean bounded overview eligibility");
            d.Store.Read(27473, out var speed);
            Check(speed.Speed == 16 && d.Store.HighestBPM == 32768000, "editor speed");
            Report("editor projection");
            sw.Restart();
            var tree = new BoundsHierarchy(d);
            Check(tree.RefitLeaves == (d.Count + 255) / 256, "editor BVH");
            Report("editor BVH");
            foreach (int direction in new[] { 1, -1 })
            {
                int start = direction == 1 ? 3000000 : 3001000;
                Warm($"4.0.1 selection + history × 1000 {(direction == 1 ? "right" : "left")}", () =>
                {
                    long revision = d.Revision, state = d.StateId;
                    var current = LogicalSelection.Range(start, start);
                    for (int i = 1; i <= 1000; i++)
                    {
                        int id = start + i * direction;
                        var next = LogicalSelection.Range(id, id);
                        d.RecordSelection(current, next);
                        current = next;
                    }
                    Check(current.Focus == start + 1000 * direction && current.Anchor == current.Focus &&
                        current.Count == 1 && d.Revision == revision + 1000 && d.StateId == state, "navigation");
                }, 50);
            }
            var clock = Clock(d);
            clock.GameWorld = true;
            sw.Restart();
            Check(d.TryPlayProjection(clock), "fast play projection refused");
            Report("shared play projection");
            d.Store.Read(3000000, out var shared);
            Project(d, true);
            d.Store.Read(3000000, out var rebuilt);
            Check(shared.Equals(rebuilt), "shared vs rebuilt play");
            Project(d);
            foreach (int floor in new[] { 1, 3000000, d.Count - 8 })
            {
                var ms = new double[10];
                float original = d.AngleOf(floor);
                int first = (floor - 1) / 4096 * 4096;
                int rows = rowFloors.Count(id => id >= first);
                // One copy-on-write page and its projection. Page zero has no angle for floor zero.
                int page = floor / 4096 * 4096;
                int bytes = (2 * Math.Min(4096, d.Count - page) - (page == 0 ? 1 : 0)) * sizeof(float);
                for (int i = -1; i < ms.Length; i++)
                {
                    sw.Restart();
                    var edit = d.Begin(d.Revision, default, true);
                    edit.SetAngle(floor, (i & 1) == 0 ? original : original + 15);
                    var impact = Commit(d, edit);
                    tree.Refit(d, impact.First, impact.End);
                    if (i >= 0) ms[i] = sw.Elapsed.TotalMilliseconds;
                    int count = d.Store.RecomputedFloors;
                    Check(count == d.Count - first && impact.First == first && tree.RefitLeaves == (count + 255) / 256,
                        "unexpected dependency or BVH refit");
                    if (floor == d.Count - 8) Check(count <= 8192 && tree.RefitParents <= tree.RefitLeaves + 15, "tail");
                }
                Array.Sort(ms);
                Console.WriteLine($"| 3.1 angle {floor} from {first}: {d.Store.RecomputedFloors} floors, {rows} indexed rows, " +
                    $"{bytes} angle bytes, {tree.RefitLeaves} leaves, " +
                    $"{tree.RefitParents} parents | 10 warm | p50 {(ms[4]+ms[5])*.5:F3} ms / p95 {ms[9]:F3} ms | — | " +
                    (floor == 1 && ms[9] >= 2000 ? "MISS <2s" : "PASS") + " |");
            }
            Console.WriteLine("| 3.1 editor process peak | — | " + File.ReadLines("/proc/self/status")
                .Single(line => line.StartsWith("VmHWM:")) + " | — | measured |");
        }
        finally { h.UnpatchAll(h.Id); }
    }

    internal static void Overlap()
    {
        var tile = new Bounds(new Vector3(.12f, .05f, 0), new Vector3(.017f, .017f, 0));
        void Leaf(int start, int end, out Bounds b, out double first, out double last)
        { b = tile; first = 0; last = 10; }
        var tree = new BoundsHierarchy(2060000, Leaf);
        var grid = new OverdrawBudgetGrid();
        tree.PriorityIds[0] = 1000000;
        tree.PriorityIds[1] = 2059999;
        Warm("2,060,000 coincident tiles / BVH + 32×18 LOD", () =>
        {
            grid.Reset();
            tree.Begin(Matrix4x4.identity, 4, 1000000, 2);
            while (tree.Next(out _, out bool priority))
            {
                Check(tree.Frustum.Project(tile, out var rect), "Overlap projection");
                grid.Admit(rect, priority);
            }
            Check(tree.Samples == 8192 && tree.LodEngaged && grid.BodiesSubmitted == 10 &&
                grid.BodiesCulledByOverdraw == 8182, "Overlap budget");
        }, 100);
        var rect = new Rect(.55f, .52f, .009f, .009f);
        Warm("32×18 grid only / all 2,060,000 submissions", () =>
        {
            grid.Reset();
            for (int i = 0; i < 2060000; i++) grid.Admit(rect);
            Check(grid.BodiesSubmitted == 8 && grid.BodiesCulledByOverdraw == 2059992, "Direct overdraw");
        }, 5);
    }

    internal static void MoveTrack()
    {
        using var s = Tiny(new float[99999]);
        s.Add(Event(0, E.MoveTrack, new() { ["startTile"] = Tuple.Create(0, TileRelativeTo.Start),
            ["endTile"] = Tuple.Create(0, TileRelativeTo.End), ["duration"] = 2f, ["ease"] = Ease.Linear,
            ["angleOffset"] = 90f, ["positionOffset"] = new Vector2(10, float.NaN) }), 0);
        Build(s);
        var sink = new VirtualFixture();
        Warm("MoveTrack / 100,000 tiles, single range dispatch", () =>
        {
            s.Advance(.25, sink);
            Check(s.RangeActivationCount == 1 && s.Ranges.Count == 1 && s.Ranges[0].Hi == 99999, "Range activation");
        }, 100, () => s.Seek(0, 0, sink));
        Warm("MoveTrack / 100,000 Eval", () =>
        {
            for (int i = 0; i < s.Count; i++)
            {
                s.Eval(i, .75, out var p);
                Check(p.Position.x == i + 5, "MoveTrack position");
            }
        }, 5);
    }
}
