using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;
using E = ADOFAI.LevelEventType;
using State = Potato.VirtualDrawBuffers.State;
using Template = Potato.FloorTemplateCache.Template;

internal sealed partial class VirtualFixture
{
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Id45 callback);
    private delegate int Id45(IntPtr name);
    private static int ids45;
    private static readonly Id45 NextId45 = _ => ++ids45;

    private const int Floors45 = 4096;

    // The managed half of both paths: no scene, camera or native mesh. Native uploads are not timed on either side.
    private sealed class Floor45
    {
        private delegate void EmitCall(in FloorSample floor, in TilePose pose, bool priority, float song);
        internal delegate State PaintCall(in FloorSample floor, in TilePose pose, int layer, float song);
        internal delegate void PagePaintCall(in FloorSample floor, in TilePose pose, int layer, float song, FloorPage page, int slot, out State state);
        internal delegate void RecordCall(in State state, ref FloorInstance record);
        internal delegate void WriteCall(Template mesh, in Matrix4x4 matrix, bool baked, bool topology, int streams);
        private delegate bool RangeCall(int first, int end, double song, int depth);
        private delegate void RememberCall(in Matrix4x4 view, int frame);

        internal readonly VirtualFloorRenderer Renderer;
        internal readonly VirtualFloorStore Store;
        internal readonly VirtualDrawBuffers Buffers = (VirtualDrawBuffers)FormatterServices.GetUninitializedObject(typeof(VirtualDrawBuffers));
        internal readonly FloorInstances Data = new();
        internal readonly PaintCall BodyState;
        internal readonly PagePaintCall BodyPaint;
        internal readonly RecordCall Record;
        internal readonly WriteCall Vertices;
        internal readonly Action Sort;
        private readonly BoundsHierarchy tree;
        private readonly EmitCall emit;
        private readonly RangeCall range;
        private readonly RememberCall remember;
        private readonly Dictionary<int, ulong> byLeaf;
        private readonly AccessTools.FieldRef<VirtualFloorRenderer, int> frame, pass, light, packed, epoch;
        private readonly AccessTools.FieldRef<VirtualDrawBuffers, int> queued, vertex, index, sorted;
        private readonly Matrix4x4 view;
        private readonly (int First, int Count)[] ranges = new (int, int)[FloorInstances.MaxRanges];
        internal int Frame;

        private static void Set(object o, string name, object value) => AccessTools.Field(o.GetType(), name).SetValue(o, value);
        private static T Get<T>(object o, string name) => (T)AccessTools.Field(o.GetType(), name).GetValue(o);
        private T Call<T>(object o, string name) where T : Delegate => (T)AccessTools.Method(o.GetType(), name).CreateDelegate(typeof(T), o);

        internal Floor45(VirtualFloorStore store)
        {
            Store = store;
            Renderer = new VirtualFloorRenderer(store, 0);
            var constants = Shell45<RDConstants>();
            foreach (var field in typeof(RDConstants).GetFields())
                if (field.FieldType == typeof(Texture2D) || field.FieldType == typeof(Texture))
                    field.SetValue(constants, Shell45<Texture2D>());
            var templates = new FloorTemplateCache();
            templates.BeginPass();
            Set(Renderer, "gc", constants);
            Set(Renderer, "instances", Data);
            Set(Renderer, "tree", tree = new BoundsHierarchy(store) { FullDetail = true });
            Set(Renderer, "templates", templates);
            Set(Renderer, "dimensions", new Vector2(.75f, .4125f));
            Set(Renderer, "mask", -1);
            Set(Renderer, "bpm", 120f);
            Set(Renderer, "sampler", (VirtualFloorRenderer.Sampler)store.ReadSample);
            Set(Renderer, "evict", Call<Action<FloorPage>>(Renderer, "Retire"));
            var top = AccessTools.Field(typeof(VirtualFloorRenderer), "top");
            object glow = Activator.CreateInstance(top.FieldType);
            AccessTools.Field(top.FieldType, "Mesh").SetValue(glow, FloorTemplateCache.Quad(new Rect(-1, -1, 2, 2), new Rect(0, 0, 1, 1)));
            AccessTools.Field(top.FieldType, "Initial").SetValue(glow, Color.white);
            AccessTools.Field(top.FieldType, "Local").SetValue(glow, Matrix4x4.identity);
            top.SetValue(Renderer, glow);

            foreach (var field in typeof(VirtualDrawBuffers).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
                if (field.Name is "items" or "keys" or "incoming" or "vertices" or "colors" or "uv0" or "uv1" or "indices")
                    field.SetValue(Buffers, Array.CreateInstance(field.FieldType.GetElementType(), field.Name switch
                    {
                        "items" or "keys" or "incoming" => 4 * Floors45,
                        "indices" => ushort.MaxValue * 6,
                        _ => ushort.MaxValue
                    }));
            Buffers.FullDetail = true;
            Set(Renderer, "buffers", Buffers);

            BodyState = Call<PaintCall>(Renderer, "BodyState");
            BodyPaint = Call<PagePaintCall>(Renderer, "BodyPaint");
            Record = (RecordCall)AccessTools.Method(typeof(VirtualFloorRenderer), "Paint").CreateDelegate(typeof(RecordCall), Renderer);
            emit = Call<EmitCall>(Renderer, "Emit");
            range = Call<RangeCall>(Renderer, "InstanceRange");
            remember = Call<RememberCall>(Renderer, "Remember");
            Sort = Call<Action>(Buffers, "SortSubmissions");
            Vertices = Call<WriteCall>(Buffers, "Write");
            byLeaf = Get<Dictionary<int, ulong>>(Renderer, "packedByLeaf");
            frame = AccessTools.FieldRefAccess<VirtualFloorRenderer, int>("pageFrame");
            pass = AccessTools.FieldRefAccess<VirtualFloorRenderer, int>("activeFrame");
            light = AccessTools.FieldRefAccess<VirtualFloorRenderer, int>("lightPass");
            packed = AccessTools.FieldRefAccess<VirtualFloorRenderer, int>("packedCount");
            epoch = AccessTools.FieldRefAccess<VirtualFloorRenderer, int>("paintEpoch");
            queued = AccessTools.FieldRefAccess<VirtualDrawBuffers, int>("queued");
            vertex = AccessTools.FieldRefAccess<VirtualDrawBuffers, int>("v");
            index = AccessTools.FieldRefAccess<VirtualDrawBuffers, int>("ix");
            sorted = AccessTools.FieldRefAccess<VirtualDrawBuffers, int>("sortedCount");
            view = Matrix4x4.identity;
            view.m00 = view.m11 = 1e-5f;
            view.m22 = .001f;
        }

        private static T Shell45<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

        // 4.4: sample and emit every floor, sort, and transform vertices when a run changed.
        internal void Dynamic(double song, bool write)
        {
            pass(Renderer) = ++Frame;
            light(Renderer)++;
            packed(Renderer) = 0;
            Begin();
            tree.Begin(view, song, 0);
            for (int id = 0; id < Store.Count; id++)
            {
                Store.ReadSample(id, song, out var floor, out var pose);
                emit(floor, pose, false, (float)song);
                if (write && Bodies[id] is { } mesh) Add(mesh, At(pose));
            }
            Sort();
        }

        internal readonly Template[] Bodies = new Template[Floors45];
        internal void Begin()
        {
            queued(Buffers) = 0;
            Zero();
        }
        private void Zero() => vertex(Buffers) = index(Buffers) = 0;
        internal int Queued => queued(Buffers);
        internal bool Sorted => sorted(Buffers) == queued(Buffers);

        internal static Matrix4x4 At(in TilePose p)
        {
            var m = Matrix4x4.identity;
            m.m00 = p.Scale.x;
            m.m11 = p.Scale.y;
            m.m03 = p.Position.x;
            m.m13 = p.Position.y;
            return m;
        }

        // Runs hold up to 32 tiles; the native upload that would follow each one is not counted.
        internal void Add(Template mesh, in Matrix4x4 matrix)
        {
            if (vertex(Buffers) + mesh.Vertices.Length > 32 * 84) Zero();
            Vertices(mesh, matrix, false, true, 7);
        }

        internal void Pages(double song, bool all = false)
        {
            Frame++;
            if (all) epoch(Renderer)++;
            light(Renderer)++;
            FloorGpuStats.Begin();
            tree.Begin(view, song, 0);
            Data.BeginPass();
            frame(Renderer) = Frame;
            packed(Renderer) = 0;
            byLeaf.Clear();
            for (int first = 0; first < Store.Count; first += 256) range(first, Math.Min(first + 256, Store.Count), song, 0);
            for (int i = 0; i < Data.Pages.Length; i++) Data.Collect(i, ranges);
            remember(view, Frame);
        }

        internal FloorPage[] Drawn => Get<(int, int, FloorPage Page)[]>(Renderer, "packedRanges").Take(packed(Renderer)).Select(p => p.Page).ToArray();

        // Separate draws under 4.4's rule: consecutive orders within 160 and identical paint.
        internal int Runs()
        {
            var items = Get<Array>(Buffers, "items");
            var keys = Get<long[]>(Buffers, "keys");
            var state = AccessTools.Field(items.GetType().GetElementType(), "State");
            int runs = 0;
            State first = default;
            for (int i = 0; i < Queued; i++)
            {
                var next = (State)state.GetValue(items.GetValue((int)(keys[i] & ((1L << 30) - 1))));
                if (i > 0 && first.Order / 160 == next.Order / 160 && first.SamePaint(next)) continue;
                first = next;
                runs++;
            }
            return runs;
        }

        internal void Fresh(double song, string name)
        {
            int seen = 0;
            foreach (var page in Drawn)
                for (int id = page.First; id < page.End; id++, seen++)
                {
                    Store.ReadSample(id, song, out _, out var pose);
                    ref var r = ref Data.At(page, id - page.First);
                    bool shown = ((int)r.Paint.z & 1) != 0;
                    Check(shown == pose.Opacity > 0 && (!shown || r.Row0.w == pose.Position.x && r.Row1.w == pose.Position.y &&
                        r.Offset.w == pose.Opacity && r.Color == (Vector4)pose.Color), $"{name}: stale floor {id}");
                }
            Check(seen == Store.Count, name + ": floors outside pages " + seen);
        }
    }

    private static LevelEvent Move45(int last, int gap, Vector2 offset, float duration) => Event(0, E.MoveTrack, new()
    {
        ["startTile"] = Tuple.Create(0, TileRelativeTo.Start), ["endTile"] = Tuple.Create(last, TileRelativeTo.Start),
        ["gapLength"] = gap, ["positionOffset"] = offset, ["duration"] = duration, ["ease"] = Ease.Linear
    });

    private static Floor45 Chart45(bool fade, params LevelEvent[] events)
    {
        var s = Tiny(new float[Floors45 - 1]);
        if (fade)
            s.Add(Event(0, E.AnimateTrack, new() { ["trackAnimation"] = TrackAnimationType.Fade, ["beatsAhead"] = 100000f,
                ["trackDisappearAnimation"] = TrackAnimationType2.None, ["beatsBehind"] = 0f }), 0);
        for (int i = 0; i < events.Length; i++) s.Add(events[i], i + 1);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        return new Floor45(s);
    }

    private static readonly VirtualFixture sink45 = new();
    private static void Tick45(Floor45 f, int frame)
    {
        double song = 1 + frame / 240d;
        f.Store.SetFrame(song, (float)song, (float)song, 1, 0, 0, 0, false);
        f.Store.Advance(song, sink45);
    }

    // Median frame time. Clock and event work is outside the timer on both sides.
    private static double Time45(string name, Floor45 f, int count, Action<double> run, Action<double> after = null)
    {
        var ms = new double[count];
        for (int i = -400; i < count; i++)
        {
            int frame = i + 400;
            Tick45(f, frame);
            double song = 1 + frame / 240d;
            long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            run(song);
            long ticks = Stopwatch.GetTimestamp() - start;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (i < 0) continue;
            Check(bytes == 0, $"{name}: allocated {bytes} B");
            ms[i] = ticks * 1000d / Stopwatch.Frequency;
            after?.Invoke(song);
        }
        Array.Sort(ms);
        return ms[count / 2];
    }

    private static void FloorRow45(string name, double old, double now, double gate, string detail)
    {
        Console.WriteLine($"| 4.5 floor {name} | {old:F4} / 0 | {now:F4} / 0 | {old / now:F2}× | PASS{detail} |");
        Check(old >= now * gate, $"4.5 floor {name}: {old / now:F2}× is below {gate}×");
    }

    internal static void FloorGpu45()
    {
        mono_add_internal_call("UnityEngine.Shader::PropertyToID_Injected", NextId45);
        var offsets = scrFloor.randomOffsets;
        var random = new System.Random(45);
        try
        {
            scrFloor.randomOffsets = Enumerable.Range(0, Floors45).Select(_ => new Vector4((float)random.NextDouble(),
                (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble())).ToList();
            Build45();
            Sparse45(1, 0);
            Sparse45(256, 15);
            Idle45(false);
            Idle45(true);
            Colours45();
            Dirty45();
            Seek45();
        }
        finally { scrFloor.randomOffsets = offsets; }
    }

    private static void Build45()
    {
        const int n = 512, points = 84;
        var f = Chart45(true);
        Tick45(f, 0);
        var mesh = new Template(points, new Vector2[4], Enumerable.Range(0, 240).Select(i => i % points).ToArray());
        for (int i = 0; i < points; i++) mesh.Set(i, new Vector2(i % 9 * .1f, i % 7 * .1f), new Vector2(.5f, i % 3 * .4f));
        var floors = new FloorSample[n];
        var poses = new TilePose[n];
        for (int i = 0; i < n; i++) f.Store.ReadSample(i, 1, out floors[i], out poses[i]);
        var data = f.Data;
        var pages = new[] { data.Find(0, 256, Floors45, 1, null), data.Find(256, 512, Floors45, 1, null) };
        for (int i = 0; i < n; i++) pages[i >> 8].Slots[i & 255].Uv = FloorTextureOffsets.Get(i);
        var ranges = new (int, int)[FloorInstances.MaxRanges];
        int shift = 0;
        double old = Time45("dynamic build", f, 400, _ =>
        {
            shift++;
            f.Begin();
            for (int i = 0; i < n; i++)
            {
                poses[i].Position.y = shift;
                var state = f.BodyState(floors[i], poses[i], 0, 1);
                var matrix = Floor45.At(poses[i]);
                Check(f.Buffers.Append(mesh, matrix, state), "append");
                f.Add(mesh, matrix);
            }
            f.Sort();
        });
        double now = Time45("dynamic build", f, 400, _ =>
        {
            shift++;
            for (int i = 0; i < n; i++)
            {
                poses[i].Position.y = shift;
                f.BodyPaint(floors[i], poses[i], 0, 1, pages[i >> 8], i & 255, out var state);
                var record = new FloorInstance();
                record.Place(Floor45.At(poses[i]));
                f.Record(state, ref record);
                Check(data.Write(pages[i >> 8], i & 255, record), "record");
            }
            data.Collect(pages[0].Index, ranges);
            data.Collect(pages[1].Index, ranges);
        });
        FloorRow45($"dynamic build / {n} × {points}", old, now, 5, $", {n * points * 44:N0} → {n * 144:N0} B");
    }

    private static void Sparse45(int moving, int gap)
    {
        Floor45 Make() => Chart45(false, Move45(moving == 1 ? 0 : Floors45 - 1, gap, new Vector2(500, 300), 10000));
        long samples = 0, bytes = 0;
        var f = Make();
        const int count = 200;
        double now = Time45("sparse", f, count, song => f.Pages(song), song =>
        {
            samples += FloorGpuStats.Sampled;
            bytes += FloorGpuStats.InstanceBytes;
            f.Fresh(song, "sparse");
        });
        var g = Make();
        long fullSamples = 0;
        double old = Time45("full", g, count, song => g.Pages(song, true), _ => fullSamples += FloorGpuStats.Sampled);
        // A body and a light record per floor.
        long all = 2L * Floors45 * FloorInstances.Stride * count;
        double gate = moving == 1 ? 100 : 10;
        Check(samples > 0 && bytes > 0 && fullSamples >= samples * gate && all >= bytes * gate,
            $"sparse {moving}: samples {fullSamples}/{samples}, bytes {all}/{bytes}");
        FloorRow45($"sparse / {moving} of {Floors45}", old, now, 1,
            $", {fullSamples / count:N0} → {samples / (double)count:N1} samples, {all / count:N0} → {bytes / count:N0} B");
    }

    private static void Idle45(bool fade)
    {
        // Every floor has moved and finished. The second row also keeps an appear animation in the past.
        Floor45 Make() => Chart45(fade, Move45(Floors45 - 1, 0, new Vector2(2, 1), .5f));
        var f = Make();
        double now = Time45("idle", f, 400, song => f.Pages(song), song => Check(FloorGpuStats.Sampled == 0 &&
            FloorGpuStats.InstanceBytes == 0 && FloorGpuStats.Pages == 16, $"idle at {song}: {FloorGpuStats.Sampled} samples, {FloorGpuStats.InstanceBytes} B"));
        f.Fresh(1 + 799 / 240d, "idle");
        var g = Make();
        double old = Time45("idle", g, 100, song => g.Dynamic(song, false));
        Check(g.Queued >= Floors45 && g.Sorted, "4.4 idle frame");
        FloorRow45(fade ? $"idle after appearing / {Floors45}" : $"idle animated / {Floors45}", old, now, fade ? 1 : 100, ", 0 samples, 0 B");
    }

    private static void Colours45()
    {
        const int n = 2048;
        var s = Tiny(new float[n - 1]);
        for (int i = 0; i < n; i++)
            s.Add(Event(i, E.ColorTrack, new() { ["trackColor"] = (i * 4099 + 1).ToString("x6"), ["secondaryTrackColor"] = "ffffff",
                ["trackColorType"] = TrackColorType.Single, ["trackStyle"] = TrackStyle.Standard }), i);
        s.Add(Event(0, E.MoveTrack, new() { ["startTile"] = Tuple.Create(0, TileRelativeTo.Start), ["endTile"] = Tuple.Create(n - 1, TileRelativeTo.Start),
            ["positionOffset"] = Vector2.one, ["duration"] = .5f, ["ease"] = Ease.Linear }), n);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        // Lights would add their own runs between the bodies.
        VirtualFloorRenderer.Sampler unlit = (int id, double song, out FloorSample floor, out TilePose pose) =>
        {
            s.ReadSample(id, song, out floor, out pose);
            pose.Top = false;
        };
        var f = new Floor45(s);
        AccessTools.Field(typeof(VirtualFloorRenderer), "sampler").SetValue(f.Renderer, unlit);
        Tick45(f, 0);
        for (int id = 0; id < n; id++)
        {
            unlit(id, 1, out var floor, out var pose);
            f.Buffers.Append(quad45, Floor45.At(pose), f.BodyState(floor, pose, 0, 1));
        }
        f.Sort();
        int old = f.Runs();
        f.Pages(1);
        int now = f.Drawn.Sum(p => p.RunCount);
        Check(old == n && now <= 8 && f.Drawn.Sum(p => p.Bodies) == n, $"unique colours {old} → {now}");
        Console.WriteLine($"| 4.5 floor unique colours / {n} | {old:N0} draws | {now} draws | {old / now}× | PASS |");
    }

    private static readonly Template quad45 = FloorTemplateCache.Quad(new Rect(-1, -1, 2, 2), new Rect(0, 0, 1, 1));

    private static void Dirty45()
    {
        Floor45 Make() => Chart45(false, Move45(Floors45 - 1, 0, new Vector2(500, 300), 10000));
        var g = Make();
        Tick45(g, 0);
        g.Pages(1);
        foreach (var page in g.Drawn)
            for (int i = 0; i < page.Bodies; i++) g.Bodies[page.First + i] = page.Slots[i].Body;
        double old = Time45("all dirty", g, 100, song => g.Dynamic(song, true));
        var f = Make();
        double now = Time45("all dirty", f, 100, song => f.Pages(song), song => Check(FloorGpuStats.Sampled >= Floors45, "all dirty"));
        f.Fresh(1 + 499 / 240d, "all dirty");
        FloorRow45($"all dirty / {Floors45}", old, now, 1, "");
    }

    private static void Seek45()
    {
        var f = Chart45(false, Move45(Floors45 - 1, 0, new Vector2(500, 300), 20));
        var ms = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            double song = i % 2 == 0 ? 8 + i * .01 : 2 + i * .01;
            f.Store.Seek(0, song, sink45);
            f.Store.SetFrame(song, 100 + i, 100 + i, 1, 0, 0, 0, false);
            f.Store.Advance(song, sink45);
            f.Data.Invalidate();
            long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            f.Pages(song);
            double time = (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (i >= 20) { Check(bytes == 0, $"seek allocated {bytes} B"); ms.Add(time); }
            f.Fresh(song, "seek");
        }
        ms.Sort();
        Console.WriteLine($"| 4.5 floor seek / {Floors45} | — | {ms[ms.Count / 2]:F4} / 0 | — | PASS, no stale record |");
    }
}
