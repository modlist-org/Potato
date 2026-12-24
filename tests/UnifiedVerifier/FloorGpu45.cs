using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityEngine.Rendering;
using E = ADOFAI.LevelEventType;
using Light = Potato.VirtualFloorRenderer.LightState;

internal sealed partial class VirtualFixture
{
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Native45 callback);
    private delegate void Native45(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    // Mono resolves these when it compiles the tilted-tile branch, which no fixture reaches.
    private static readonly Native45 Unreachable45 = (_, _, _, _) => throw new InvalidOperationException("tilted tile");

    internal static void FloorGpu45()
    {
        mono_add_internal_call("UnityEngine.Matrix4x4::Internal_TRS_Injected", Unreachable45);
        mono_add_internal_call("UnityEngine.Quaternion::Internal_FromEulerRad_Injected", Unreachable45);
        var offsets = scrFloor.randomOffsets;
        var random = new System.Random(45);
        float F() => (float)random.NextDouble();
        try
        {
            scrFloor.randomOffsets = Enumerable.Range(0, 4096).Select(_ => new Vector4(F(), F(), F(), F())).ToList();
            Ranges45();
            Runs45();
            Submeshes45();
            Cache45();
            Retract45();
            Scatter45();
            Exceptions45();
            Seam45();
            Sparse45();
        }
        finally { scrFloor.randomOffsets = offsets; }
    }

    // The renderer's managed half: no scene, camera or native mesh.
    private sealed class Pages45
    {
        internal readonly VirtualFloorRenderer Renderer;
        internal readonly FloorInstances Data = new();
        internal readonly BoundsHierarchy Tree;
        internal readonly Color Initial = new(.2f, .3f, .4f, .5f);
        private readonly VirtualFloorStore store;
        private readonly System.Reflection.MethodInfo range = AccessTools.Method(typeof(VirtualFloorRenderer), "InstanceRange");
        internal int Frame;

        internal static T Get<T>(object o, string name) => (T)AccessTools.Field(o.GetType(), name).GetValue(o);
        internal void Set(string name, object value) => AccessTools.Field(typeof(VirtualFloorRenderer), name).SetValue(Renderer, value);

        internal Pages45(VirtualFloorStore store)
        {
            this.store = store;
            Renderer = new VirtualFloorRenderer(store, 0);
            var constants = (RDConstants)FormatterServices.GetUninitializedObject(typeof(RDConstants));
            foreach (var field in typeof(RDConstants).GetFields())
                if (field.FieldType == typeof(Texture2D) || field.FieldType == typeof(Texture))
                    field.SetValue(constants, FormatterServices.GetUninitializedObject(typeof(Texture2D)));
            Set("gc", constants);
            Set("instances", Data);
            Set("tree", Tree = new BoundsHierarchy(store) { FullDetail = true });
            var templates = new FloorTemplateCache();
            templates.BeginPass();
            Set("templates", templates);
            Set("dimensions", new Vector2(.75f, .4125f));
            Set("mask", -1);
            Set("bpm", 120f);
            Set("sampler", (VirtualFloorRenderer.Sampler)store.ReadSample);
            Set("evict", (Action<FloorPage>)AccessTools.Method(typeof(VirtualFloorRenderer), "Retire")
                .CreateDelegate(typeof(Action<FloorPage>), Renderer));
            var top = AccessTools.Field(typeof(VirtualFloorRenderer), "top");
            var local = Matrix4x4.identity;
            local.m03 = .1f;
            local.m13 = .2f;
            object glow = Activator.CreateInstance(top.FieldType);
            AccessTools.Field(top.FieldType, "Mesh").SetValue(glow,
                FloorTemplateCache.Quad(new Rect(-1, -1, 2, 2), new Rect(0, 0, 1, 1)));
            AccessTools.Field(top.FieldType, "Initial").SetValue(glow, Initial);
            AccessTools.Field(top.FieldType, "Local").SetValue(glow, local);
            top.SetValue(Renderer, glow);
        }

        internal static Matrix4x4 View(float x, float half)
        {
            var m = Matrix4x4.identity;
            m.m00 = 1 / half;
            m.m03 = -x / half;
            m.m11 = 1 / half;
            m.m22 = .001f;
            return m;
        }

        // One camera pass over every leaf, as DrawInstances does after its bounds query.
        internal List<FloorPage> Draw(double song, in Matrix4x4 view, bool advance = true)
        {
            if (advance) Frame++;
            Tree.Begin(view, song, 0);
            Data.BeginPass();
            Set("pageFrame", Frame);
            Set("packedCount", 0);
            Set("lightPass", Get<int>(Renderer, "lightPass") + 1);
            Get<Dictionary<int, ulong>>(Renderer, "packedByLeaf").Clear();
            for (int first = 0; first < store.Count; first += 256)
                range.Invoke(Renderer, new object[] { first, Math.Min(first + 256, store.Count), song, 0 });
            AccessTools.Method(typeof(VirtualFloorRenderer), "Remember").Invoke(Renderer, new object[] { view, Frame });
            var packed = Get<(int, int, FloorPage Page)[]>(Renderer, "packedRanges");
            return packed.Take(Get<int>(Renderer, "packedCount")).Select(p => p.Page).ToList();
        }

        internal void Invalidate() => Set("paintEpoch", Get<int>(Renderer, "paintEpoch") + 1);
        internal FloorInstance Body(FloorPage page, int id) => Data.At(page, id - page.First);
        internal FloorInstance Lamp(FloorPage page, int id) => Data.At(page, FloorInstances.LightBase + id - page.First);
    }

    private static LevelEvent Animate45(int id, TrackAnimationType arrive, TrackAnimationType2 leave, float ahead = 4, float behind = 1) =>
        Event(id, E.AnimateTrack, new() { ["trackAnimation"] = arrive, ["beatsAhead"] = ahead,
            ["trackDisappearAnimation"] = leave, ["beatsBehind"] = behind });

    private static LevelEvent Move45(int id, int first, int last, Vector2 offset, float duration, Ease ease = Ease.Linear) =>
        Event(id, E.MoveTrack, new() { ["startTile"] = Tuple.Create(first, TileRelativeTo.Start),
            ["endTile"] = Tuple.Create(last, TileRelativeTo.Start), ["positionOffset"] = offset,
            ["duration"] = duration, ["ease"] = ease });

    private static LevelEvent Recolor45(int id, int first, int last, string color, TrackStyle style, float duration) =>
        Event(id, E.RecolorTrack, new() { ["startTile"] = Tuple.Create(first, TileRelativeTo.Start),
            ["endTile"] = Tuple.Create(last, TileRelativeTo.Start), ["trackColor"] = color, ["secondaryTrackColor"] = color,
            ["trackGlowIntensity"] = 50f, ["trackColorType"] = TrackColorType.Single, ["trackStyle"] = style,
            ["duration"] = duration, ["ease"] = Ease.Linear });

    private static LevelEvent Pulse45(int id, int first, int last) =>
        Event(id, E.RecolorTrack, new() { ["startTile"] = Tuple.Create(first, TileRelativeTo.Start),
            ["endTile"] = Tuple.Create(last, TileRelativeTo.Start), ["trackColor"] = "ff8000", ["secondaryTrackColor"] = "0040ff",
            ["trackColorType"] = TrackColorType.Glow, ["trackColorAnimDuration"] = 1f, ["trackColorPulse"] = TrackColorPulse.Forward,
            ["trackPulseLength"] = 10, ["trackStyle"] = TrackStyle.Standard, ["duration"] = 0f, ["ease"] = Ease.Linear });

    private static void Step45(VirtualFloorStore s, double song, int current = 0)
    {
        s.SetFrame(song, (float)song, (float)song, 1, 0, 0, current, false);
        s.Advance(song, new VirtualFixture());
    }

    private static void Ranges45()
    {
        Check(Marshal.SizeOf<FloorInstance>() == FloorInstances.Stride && FloorInstances.Stride == 144, "record size");
        var random = new System.Random(1);
        var ranges = new (int First, int Count)[FloorInstances.MaxRanges];
        int most = 0;
        for (int round = 0; round < 20000; round++)
        {
            var bits = new uint[(FloorInstances.PageRecords + 31) / 32];
            // The last rounds place bits just too far apart to merge, which needs the most ranges.
            int step = round > 19990 ? FloorInstances.Gap + 2 : random.Next(1, 40), total = 0;
            for (int i = 0; i < FloorInstances.PageRecords; i += round > 19990 ? step : random.Next(1, step + 1))
            {
                bits[i >> 5] |= 1u << i;
                total++;
            }
            int n = FloorInstances.Coalesce(bits, FloorInstances.PageRecords, ranges);
            most = Math.Max(most, n);
            if (total * 2 > FloorInstances.PageRecords)
            {
                Check(n == 1 && ranges[0] == (0, FloorInstances.PageRecords), "mostly dirty page");
                continue;
            }
            bool Bit(int i) => (bits[i >> 5] & (1u << i)) != 0;
            var covered = new bool[FloorInstances.PageRecords];
            for (int i = 0; i < n; i++)
            {
                int first = ranges[i].First, end = first + ranges[i].Count;
                Check(Bit(first) && Bit(end - 1) && (i == 0 || first - (ranges[i - 1].First + ranges[i - 1].Count) > FloorInstances.Gap),
                    "range ends or unmerged neighbours");
                for (int j = first, clean = 0; j < end; j++)
                {
                    covered[j] = true;
                    clean = Bit(j) ? 0 : clean + 1;
                    Check(clean <= FloorInstances.Gap, "merged a large gap");
                }
            }
            for (int i = 0; i < covered.Length; i++) Check(covered[i] || !Bit(i), "lost record");
        }
        Check(most == FloorInstances.MaxRanges && FloorInstances.Coalesce(new uint[17], FloorInstances.PageRecords, ranges) == 0,
            "range bound " + most);
        Console.WriteLine("4.5 record ranges: 20,000 masks, gap 4, half-page collapse PASS");
    }

    private static void Runs45()
    {
        using var s = Tiny(new float[299]);
        s.Add(Animate45(0, TrackAnimationType.Fade, TrackAnimationType2.None, 10000), 0);
        // A/B/A: 100–119 share Neon's textures and split the page around them.
        s.Add(Recolor45(0, 100, 119, "00ff00", TrackStyle.Neon, 0), 1);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        for (int i = 1; i <= 120; i++) Step45(s, i / 60d);
        var pages = new Pages45(s);
        var view = Pages45.View(0, 10000);
        var drawn = pages.Draw(2, view);
        Check(drawn.Count == 2 && drawn[0].Bodies == 256 && drawn[1].Bodies == 44, "leaf pages");
        var page = drawn[0];
        Check(page.RunCount == 3, "A/B/A submeshes " + page.RunCount);
        Check(page.Runs[0].Main == page.Runs[2].Main && page.Runs[0].Main != page.Runs[1].Main, "A/B/A textures");
        Check(page.Runs[0].Start == 0 && page.Runs[0].End == page.Slots[119].Start && page.Runs[1].End == page.Slots[99].Start &&
            page.Runs[2].End == page.Indices, "A/B/A ranges");
        for (int i = 1; i < 256; i++) Check(page.Slots[i].Start < page.Slots[i - 1].Start, "painter order");
        Check(page.Low == (100 + 300 - 255) * 5 && page.LightEnd == 258 && drawn[1].LightEnd == 300, "page order and boundary lights");
        Check(drawn[1].RunCount == 1 && page.Vertices >= 256 * 8, $"plain page {drawn[1].RunCount} {page.Vertices}");
        // Unrelated colours never split a run, but an equal key past a different one stays separate.
        var a = new FloorPage.Slot { Main = page.Runs[0].Main };
        var b = a;
        b.Icon = page.Runs[1].Main;
        var run = new FloorPage.Run(a, 0);
        Check(run.Join(b) && run.Covers(a) && run.Covers(b), "a floor without an icon must join");
        var c = a;
        c.Icon = page.Runs[0].Main;
        Check(!run.Join(c) && !run.Covers(c) && run.Covers(b), "second icon must split");
        Console.WriteLine("4.5 page submeshes: A/B/A order, boundary lights and icon runs PASS");
    }

    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, GetCount45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, SetCount45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, SetSubmesh45 callback);
    private delegate int GetCount45(IntPtr mesh);
    private delegate void SetCount45(IntPtr mesh, int count);
    private delegate void SetSubmesh45(IntPtr mesh, int index, ref SubMeshDescriptor value, MeshUpdateFlags flags);
    private static readonly List<(int Start, int Count)> submeshes45 = new() { (0, 0) };
    private static int indices45, overlaps45;
    private static readonly GetCount45 GetCount = _ => submeshes45.Count;
    // Unity cuts the index buffer at the first removed submesh.
    private static readonly SetCount45 SetCount = (_, count) =>
    {
        if (count < submeshes45.Count)
        {
            indices45 = Math.Min(indices45, submeshes45[count].Start);
            submeshes45.RemoveRange(count, submeshes45.Count - count);
        }
        while (submeshes45.Count < count) submeshes45.Add((0, 0));
    };
    private static readonly SetSubmesh45 SetSubmesh = (IntPtr _, int index, ref SubMeshDescriptor value, MeshUpdateFlags _) =>
    {
        int start = value.indexStart, end = start + value.indexCount;
        for (int i = 0; i < submeshes45.Count; i++)
            if (i != index && start < submeshes45[i].Start + submeshes45[i].Count && submeshes45[i].Start < end) overlaps45++;
        submeshes45[index] = (start, value.indexCount);
    };

    // An icon frame can merge runs before the page's first draw uploads its indices.
    private static void Submeshes45()
    {
        mono_add_internal_call("UnityEngine.Mesh::get_subMeshCount_Injected", GetCount);
        mono_add_internal_call("UnityEngine.Mesh::set_subMeshCount_Injected", SetCount);
        mono_add_internal_call("UnityEngine.Mesh::SetSubMesh_Injected", SetSubmesh);
        var mesh = (Mesh)FormatterServices.GetUninitializedObject(typeof(Mesh));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(mesh, new IntPtr(1));
        var page = new FloorPage(0) { Indices = 60 };
        indices45 = page.Indices;
        overlaps45 = 0;
        foreach (int count in new[] { 10, 3, 1, 0, 5, 0, 10, 12, 2 })
        {
            page.RunCount = count;
            for (int i = 0; i < count; i++)
            {
                page.Runs[i].Start = page.Indices / count * i;
                page.Runs[i].End = page.Indices / count * (i + 1);
            }
            VirtualDrawBuffers.SetRuns(mesh, page);
            Check(indices45 == page.Indices, $"{count} runs cut the index buffer to {indices45}");
            for (int i = 0; i < submeshes45.Count; i++)
                Check(submeshes45[i] == (i < count ? (page.Runs[i].Start, page.Runs[i].End - page.Runs[i].Start) : (0, 0)),
                    $"submesh {i} of {count} runs");
        }
        Console.WriteLine("4.6 page submeshes: fewer runs keep every index and empty the rest PASS");

        // The same run count with moved boundaries, as when a recolour crosses a page. Equal boundaries leave a run empty.
        page.RunCount = 3;
        foreach (var (a, b) in new[] { (10, 20), (30, 50), (5, 10), (45, 55), (20, 20), (0, 30), (20, 40) })
        {
            (page.Runs[0].Start, page.Runs[0].End) = (0, a);
            (page.Runs[1].Start, page.Runs[1].End) = (a, b);
            (page.Runs[2].Start, page.Runs[2].End) = (b, page.Indices);
            VirtualDrawBuffers.SetRuns(mesh, page);
        }
        Check(overlaps45 == 0, $"{overlaps45} submesh writes overlapped a stale range");
        Console.WriteLine("page submeshes: moved boundaries never overlap a stale range PASS");
    }

    private static void Cache45()
    {
        var data = new FloorInstances();
        int evicted = 0;
        FloorPage Find(int leaf, int frame) => data.Find(leaf * 256, leaf * 256 + 256, 1 << 20, frame, _ => evicted++);
        data.BeginPass();
        for (int i = 0; i < 16; i++) Find(i, 1).LastFrame = 1;
        var kept = Find(3, 1);
        Check(data.Pages.Length == 16 && evicted == 0, "resident pages");
        data.BeginPass();
        // An unused old page is recycled. A visible working set grows instead, up to the limit.
        Check(Find(100, 50).First == 100 * 256 && evicted == 1 && data.Pages.Length == 16, "least recently used page");
        Check(ReferenceEquals(kept, Find(3, 50)) && evicted == 1, "resident page moved");
        data.BeginPass();
        for (int i = 200; i < 264; i++) Check(Find(i, 51) is { } p && (p.LastFrame = 51) == 51, "page " + i);
        Check(data.Pages.Length == FloorInstances.MaxPages && Find(300, 51) == null, "page limit");
        Check(data.Records.Length * FloorInstances.Stride < 5_000_000, "record memory");
        data.Invalidate();
        Check(data.Pages.All(p => p.First < 0 && !p.Ready), "invalidation");
        Console.WriteLine($"4.5 page cache: reuse, eviction, growth to {data.Pages.Length} and invalidation PASS");
    }

    private static void Retract45()
    {
        using var s = Tiny(new float[511]);
        s.Add(Animate45(0, TrackAnimationType.None, TrackAnimationType2.None), 0);
        s.Add(Animate45(100, TrackAnimationType.None, TrackAnimationType2.Retract), 1);
        s.Add(Animate45(104, TrackAnimationType.None, TrackAnimationType2.None), 2);
        s.Add(Animate45(254, TrackAnimationType.None, TrackAnimationType2.Retract), 3);
        s.Add(Animate45(256, TrackAnimationType.None, TrackAnimationType2.None), 4);
        Build(s);
        // The 4.4 path excludes the neighbours for the whole song.
        for (int id = 95; id < 110; id++)
            Check(s.Packable(id) == (id < 100 || id > 106), "static page neighbour " + id);
        for (int id = 254; id < 262; id++) Check(s.Packable(id) == id > 258, "neighbours in the next leaf " + id);
        s.Seek(0, 0, new VirtualFixture());
        var pages = new Pages45(s);
        var view = Pages45.View(0, 10000);
        int split = 0, whole = 0;
        for (int frame = 1; frame < 8200; frame++)
        {
            double song = frame / 60d;
            Step45(s, song);
            // Sample the quiet stretches lightly and every frame near a departure.
            if (frame % 50 != 0 && !(song > 50 && song < 53) && !(song > 127 && song < 130)) continue;
            var drawn = pages.Draw(song, view);
            var held = new HashSet<int>(drawn.SelectMany(p => Enumerable.Range(p.First, p.Bodies)));
            bool any = false;
            for (int id = 0; id < s.Count; id++)
            {
                s.Eval(id, song, out var pose);
                if (pose.Order == (100 + s.Count - id) * 5 || !(pose.Opacity > 0) || pose.Scale.x == 0 || pose.Scale.y == 0) continue;
                any = true;
                for (int j = id; j <= Math.Min(id + 3, s.Count - 1); j++)
                {
                    if (!held.Contains(j)) continue;
                    var page = drawn.First(p => j >= p.First && j < p.End);
                    // Below the whole page the tile is a hole and sorts on its own.
                    Check(j == id && page.Slots[j - page.First].Hole && (short)(pose.Order + 10) < (short)page.Low,
                        $"retracting {id} is inside a page with {j}");
                }
            }
            if (any) split++;
            else { whole++; Check(held.Count == s.Count && drawn.Count == 2, $"idle page did not recover at {song}: {drawn.Count}"); }
        }
        Check(split > 20 && whole > 100, $"retract coverage {split}/{whole}");
        Console.WriteLine($"4.5 Retract: the next three floors stay out of the page for {split} frames and return after PASS");
    }

    private static void Scatter45()
    {
        using var s = Tiny(new float[511]);
        s.Add(Animate45(0, TrackAnimationType.None, TrackAnimationType2.Scatter), 0);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        AccessTools.Field(typeof(VirtualFloorStore), "scatter").SetValue(s, false); // Random.Range is native.
        var pages = new Pages45(s);
        for (int frame = 1; frame <= 1200; frame++)
        {
            Step45(s, frame / 60d);
            if (frame % 20 != 0) continue;
            var drawn = pages.Draw(frame / 60d, Pages45.View(0, 10000));
            Check(drawn.Count == 2, "scattered floors split the page");
            foreach (var page in drawn)
                for (int id = page.First; id < page.End; id++)
                {
                    s.Eval(id, frame / 60d, out var pose);
                    bool hole = pose.Order == 97;
                    Check(page.Slots[id - page.First].Hole == hole && hole == ((page.Holes[(id - page.First) >> 5] & (1u << id)) != 0) &&
                        ((int)pages.Body(page, id).Paint.z & 1) == (hole ? 0 : 1), "scatter hole " + id);
                }
        }
        Check(pages.Data.Pages.Sum(p => p.Holes.Sum(Bits45)) > 20, "no scattered floor");
        Console.WriteLine("4.5 Scatter: floors at order 97 leave holes, pages stay whole PASS");
    }

    private static int Bits45(uint value)
    {
        int n = 0;
        for (; value != 0; value &= value - 1) n++;
        return n;
    }

    private static void Exceptions45()
    {
        using var s = Tiny(new float[767]);
        s.Add(Animate45(0, TrackAnimationType.Fade, TrackAnimationType2.None, 10000), 0);
        s.Add(Event(300, E.Multitap, new() { ["taps"] = 2f }), 1);
        s.Add(Event(520, E.Hold, new() { ["duration"] = 1, ["distanceMultiplier"] = 100, ["landingAnimation"] = false }), 2);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        for (int i = 1; i <= 120; i++) Step45(s, i / 60d);
        var exceptions = Enumerable.Range(0, s.Count).Where(s.Interleaves).ToArray();
        Check(exceptions.Contains(300) && exceptions.Contains(520), "exception fixture: " + string.Join(",", exceptions));
        var pages = new Pages45(s);
        for (int round = 0; round < 3; round++)
        {
            var drawn = pages.Draw(2, Pages45.View(0, 10000));
            foreach (int id in exceptions)
                Check(!drawn.Any(p => id >= p.First && id < p.LightEnd), "exception inside a page " + id);
            int bodies = drawn.Sum(p => p.Bodies);
            Check(drawn.Any(p => p.Bodies == 256) && bodies >= s.Count - 32 * 3 * exceptions.Length &&
                drawn.All(p => p.First % 32 == 0), "exception split " + bodies);
        }
        // Orders are signed 16-bit in Unity. A page across the wrap would sort as one end or the other.
        using var large = Tiny(new float[9999]);
        large.Add(Animate45(0, TrackAnimationType.Fade, TrackAnimationType2.None, 100000), 0);
        Build(large);
        large.Seek(0, 0, new VirtualFixture());
        Step45(large, .1);
        while (scrFloor.randomOffsets.Count < large.Count) scrFloor.randomOffsets.Add(Vector4.one);
        var wrapped = new Pages45(large).Draw(.1, Pages45.View(0, 1e6f));
        foreach (var page in wrapped)
            Check((short)((100 + large.Count - page.First) * 5 + 10) - (short)page.Low == (page.Bodies - 1) * 5 + 10, "wrapped page order");
        Check(wrapped.Count >= large.Count / 256 - 2 && wrapped.Sum(p => p.Bodies) < large.Count, "order wrap coverage");
        Console.WriteLine("4.5 fallback: taps, holds and 16-bit order wrap stay on the dynamic path PASS");
    }

    // Two pages hold the lights at their seam. Each pass may advance such a light only once.
    private static void Seam45()
    {
        using var s = Tiny(new float[511]);
        s.Add(Event(0, E.MoveTrack, new() { ["startTile"] = Tuple.Create(250, TileRelativeTo.Start),
            ["endTile"] = Tuple.Create(262, TileRelativeTo.Start), ["opacity"] = 10f, ["duration"] = 40f, ["ease"] = Ease.Linear }), 0);
        Build(s);
        s.Seek(0, 0, new VirtualFixture());
        var pages = new Pages45(s);
        var reference = new Light[512];
        int late = 0;
        for (int frame = 1; frame < 1000; frame++)
        {
            double song = frame / 60d;
            Step45(s, song);
            s.Eval(256, song, out var centre);
            bool on = frame % 10 < 7;
            var drawn = pages.Draw(song, Pages45.View(centre.Position.x + (on ? 0 : 5000), 20));
            for (int id = 254; id < 260; id++)
            {
                s.ReadSample(id, song, out _, out var pose);
                reference[id].Sample(pages.Initial, pages.Frame, on, false, pose.Opacity, pose.Glow);
                if (!on) continue;
                if (reference[id].Top.a != pose.Opacity * pose.Glow * .8f) late++;
                foreach (var page in drawn)
                    if (id >= page.First && id < page.LightEnd)
                        Check(pages.Lamp(page, id).Color == (Vector4)reference[id].Top, $"seam light {id} in page {page.First} at {frame}");
            }
        }
        Check(late > 100, "seam coverage " + late);
        Console.WriteLine("4.5 page seam: shared lights advance once per camera PASS");
    }

    // Three renderers see the same frames: sparse, everything dirty, and a per-floor LightState reference.
    private static void Sparse45()
    {
        const int n = 640;
        var random = new System.Random(4545);
        using var s = Tiny(Enumerable.Range(0, n - 1).Select(i => i % 7 == 3 ? 45f : 0f).ToArray());
        s.Add(Animate45(0, TrackAnimationType.Fade, TrackAnimationType2.Fade, 12, 4), 0);
        s.Add(Animate45(200, TrackAnimationType.Grow_Spin, TrackAnimationType2.Shrink, 12, 4), 1);
        s.Add(Animate45(400, TrackAnimationType.Extend, TrackAnimationType2.Retract, 12, 4), 2);
        for (int i = 0; i < 60; i++)
        {
            int at = random.Next(n / 2), first = random.Next(n), last = Math.Min(n - 1, first + random.Next(1, 80));
            s.Add(Move45(at, first, last, new Vector2(random.Next(-3, 4), random.Next(-3, 4)), random.Next(0, 5) * .5f,
                i % 2 == 0 ? Ease.InOutSine : Ease.OutBack), 10 + 2 * i);
            if (i % 5 == 4) s.Add(Pulse45(at, first, last), 11 + 2 * i);
            else s.Add(Recolor45(at, first, last, i % 3 == 0 ? "ff0000" : "00ff7f80", i % 4 == 0 ? TrackStyle.Neon : TrackStyle.Standard,
                random.Next(0, 3) * .5f), 11 + 2 * i);
        }
        Build(s);
        Pages45 sparse = null, full = null;
        Dictionary<int, Light> reference = null;
        long sparseSamples = 0, fullSamples = 0, compared = 0, lamps = 0, deferred = 0;
        int splits = 0;
        void Restart(double song)
        {
            s.Seek(0, song, new VirtualFixture());
            sparse = new Pages45(s);
            full = new Pages45(s);
            reference = new Dictionary<int, Light>();
        }
        void Frame(double song, float unity, double view, float half, int current, bool advance)
        {
            if (advance)
            {
                s.SetFrame(song, unity, unity, 1, 0, 0, current, false);
                s.Advance(song, new VirtualFixture());
            }
            var matrix = Pages45.View((float)view, half);
            FloorGpuStats.Begin();
            var a = sparse.Draw(song, matrix, advance);
            sparseSamples += FloorGpuStats.Sampled;
            FloorGpuStats.Begin();
            full.Invalidate();
            var b = full.Draw(song, matrix, advance);
            fullSamples += FloorGpuStats.Sampled;
            Check(a.Select(p => (p.First, p.End)).SequenceEqual(b.Select(p => (p.First, p.End))),
                $"page set at {song}: {string.Join(",", a.Select(p => p.First))} / {string.Join(",", b.Select(p => p.First))}");
            if (a.Any(p => p.Bodies != 256 && p.Bodies != n % 256)) splits++;
            var seen = new HashSet<int>();
            for (int k = 0; k < a.Count; k++)
            {
                var (p, q) = (a[k], b[k]);
                Check(p.Bounds.Equals(q.Bounds) || p.Empty && q.Empty, "page bounds at " + song);
                for (int id = p.First; id < p.LightEnd; id++)
                {
                    int i = id - p.First;
                    s.ReadSample(id, song, out _, out var pose);
                    if (id < p.End)
                    {
                        var x = sparse.Body(p, id);
                        var y = full.Body(q, id);
                        bool shown = ((int)x.Paint.z & 1) != 0;
                        // Only the colour of a tile outside this camera may be old.
                        if (shown && (p.Deferred[i >> 5] & (1u << i)) != 0)
                        {
                            ref var tile = ref p.Slots[i];
                            Check(!sparse.Tree.Frustum.Project(new Bounds(tile.BodyCenter, 2 * tile.BodyExtent), out _), $"old colour on screen {id} at {song}");
                            if (!x.Color.Equals(y.Color)) deferred++;
                            x.Color = y.Color;
                        }
                        Check(shown == ((int)y.Paint.z & 1) > 0 && shown == (pose.Opacity > 0 && pose.Scale.x != 0 && pose.Scale.y != 0) &&
                            (!shown || x.Equals(y)), $"stale record {id} at {song}");
                        if (shown)
                        {
                            Check(x.Row0.w == pose.Position.x && x.Row1.w == pose.Position.y && x.Color == (Vector4)pose.Color &&
                                x.Offset.w == pose.Opacity && p.Runs[p.Slots[i].Run].Covers(p.Slots[i]), $"record {id} at {song}");
                            compared++;
                        }
                    }
                    if (!(pose.Opacity > 0) || !seen.Add(id)) continue;
                    // Reference: 4.4's test of every floor, every frame.
                    ref var slot = ref p.Slots[i];
                    bool exposed = slot.Shown && sparse.Tree.Frustum.Project(new Bounds(slot.BodyCenter, 2 * slot.BodyExtent), out _) ||
                        slot.LightOn && sparse.Tree.Frustum.Project(new Bounds(slot.LightCenter, 2 * slot.LightExtent), out _);
                    if (pose.Scale.x == 0 || pose.Scale.y == 0) continue;
                    if (!reference.TryGetValue(id, out var light) && !exposed) continue;
                    light.Sample(sparse.Initial, sparse.Frame, exposed, false, pose.Opacity, pose.Glow);
                    reference[id] = light;
                    if (!exposed || !slot.LightOn) continue;
                    var lamp = sparse.Lamp(p, id);
                    Check((((int)lamp.Paint.z & 1) != 0) == (light.Top.a != 0) && (light.Top.a == 0 || lamp.Color == (Vector4)light.Top),
                        $"light {id} at {song}: {lamp.Color} instead of {(Vector4)light.Top}");
                    lamps++;
                }
            }
            // Fading floors are written once more with zero opacity.
            foreach (int id in reference.Keys.ToArray())
            {
                s.ReadSample(id, song, out _, out var pose);
                if (pose.Opacity > 0 || pose.Scale.x == 0 || pose.Scale.y == 0) continue;
                var light = reference[id];
                light.Sample(sparse.Initial, sparse.Frame, false, false, pose.Opacity, pose.Glow);
                reference[id] = light;
            }
        }
        // Dynamic splits hand LightState back to Emit, which this harness doesn't run. Keep Retract out of the light oracle.
        Restart(0);
        double time = 0;
        for (int i = 0; i < 6000; i++)
        {
            time += random.Next(20) == 0 ? .25 : random.NextDouble() / 40;
            if (time > 95) break;
            if (random.Next(50) == 0) AccessTools.Method(typeof(VirtualFloorRenderer), "InvalidatePages").Invoke(sparse.Renderer, null);
            // The camera jumps, zooms and sometimes renders the same frame twice from another place.
            double x = time * 2 + (random.Next(60) == 0 ? random.Next(-40, 40) : 0);
            float half = random.Next(40) == 0 ? 60 : 6;
            Frame(time, (float)time, x, half, (int)(time * 2), true);
            if (random.Next(8) == 0) Frame(time, (float)time, x + random.Next(-6, 6), half, (int)(time * 2), false);
        }
        long forward = compared;
        Check(forward > 50000 && lamps > 10000 && deferred > 10000, $"sparse coverage {forward} bodies, {lamps} lights, {deferred} deferred");
        Console.WriteLine($"4.5 sparse records: {forward:N0} bodies and {lamps:N0} lights equal fresh samples, {deferred:N0} colours waited off screen; " +
            $"{sparseSamples:N0} of {fullSamples:N0} samples PASS");
        // Checkpoint: the song is held at the seek time while tweens and Unity time run on.
        Restart(20);
        compared = 0;
        for (int i = 0; i < 90; i++) Frame(20, 50 + i / 60f, 40, 8, 40, true);
        for (int i = 1; i < 200; i++) Frame(20 + i / 60d, 51.5f + i / 60f, 40, 8, 40, true);
        // Backwards scrub without a new renderer.
        s.Seek(0, 5, new VirtualFixture());
        sparse.Data.Invalidate();
        full.Data.Invalidate();
        Pages45.Get<Dictionary<int, Light>>(sparse.Renderer, "lights").Clear();
        Pages45.Get<Dictionary<int, Light>>(full.Renderer, "lights").Clear();
        reference.Clear();
        for (int i = 0; i < 200; i++) Frame(5 + i / 60d, 60 + i / 60f, 10, 8, 10, true);
        Check(compared > 2000, "held and scrubbed coverage " + compared);
        Console.WriteLine($"4.5 sparse records after a held start and a scrub: {compared:N0} bodies PASS");
    }
}
