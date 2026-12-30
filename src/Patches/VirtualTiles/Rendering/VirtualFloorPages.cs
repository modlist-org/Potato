using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using Stage = Potato.FloorGpuStats.Stage;
using State = Potato.VirtualDrawBuffers.State;
using static Potato.Scalar;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    // Holds, taps, regions and their children keep their own renderers and sorting orders.
    internal bool Interleaves(int id) => (flags[id] & (HasHold | HasTaps | Free)) != 0;

    internal bool Retracts(int id) => applied && animations[StyleAt(id).Animation].Out == TrackAnimationType2.Retract;

    // A retracting tile sorts 15 lower, between the next three. A page has one order, so it can't hold those.
    internal bool Packable(int id)
    {
        for (int i = Math.Max(0, id - 3); i < id; i++) if (Retracts(i)) return false;
        return StaticBody(id);
    }

    // The floors that each recolour can give another style.
    internal IEnumerable<(int Lo, int Hi, TrackStyle Style)> Restyles()
    {
        foreach (var r in ranges.Values)
            if ((r.Writes & 64 << PaintShift) != 0)
                yield return (Math.Max(0, r.Lo), Math.Min(Count - 1, r.Hi), r.Paint.Style);
    }

    // True when the floor's checkpoint is far behind the activated ranges. The next sample then replays its history.
    internal bool Lags(int id)
    {
        const int slack = 48;
        if (serial <= slack || capped || linked || channelPages[(id >> 5) & 255] is not { } page) return false;
        ref var last = ref page[id & 31];
        return last.Key != id + 1 || last.Epoch != Revision - serial || serial - last.Serial > slack;
    }

    // The colour that Eval gives while the tile's checkpoint is current. False needs a full sample.
    internal bool TryTint(int id, double song, out Color color)
    {
        color = default;
        if (serial == 0 || capped || channelPages[(id >> 5) & 255] is not { } page) return false;
        ref var last = ref page[id & 31];
        if (last.Key != id + 1 || last.Serial != serial || last.Epoch != Revision - serial || song < last.Song ||
            song >= last.NextBoundary || (last.Arrived || last.Departed) && frames.Count != 0 && song > frames[frames.Count - 1].Song) return false;
        ref var s = ref last.Channels;
        color = Pixel(s.Paint, id, -1, unityTime, volume);
        if (s.ColorMix.Duration > 0)
            color = Color.LerpUnclamped(Pixel(s.OldPaint, id, -1, s.OldUnity, s.OldVolume), color, s.ColorMix.At(Clock(song)));
        return true;
    }
}

// Animated floors: one persistent mesh per leaf, one record per changed body or light.
internal sealed partial class VirtualFloorRenderer
{
    internal delegate void Sampler(int id, double song, out FloorSample floor, out TilePose pose);

    private struct Pass
    {
        internal int Frame;
        internal Matrix4x4 View;
        internal FrustumCull Frustum;
    }

    private const int Align = 32, Splits = 3;
    private Sampler sampler = VirtualTileRuntime.Sample;
    private FloorInstances instances;
    private Action<FloorPage> evict;
    private readonly (int First, int End, FloorPage Page)[] packedRanges = new (int, int, FloorPage)[FloorInstances.MaxPages];
    private readonly (int First, int End)[] leaves = new (int, int)[VirtualRenderLimits.Leaves];
    // Recent views tell whether an untouched tile was on screen in the previous frame.
    private readonly Pass[] passes = new Pass[8];
    private int passIndex, paintEpoch, pageFrame, lightPass;
    private bool instancing = true, instanced;
    private float tickBeat;

    private bool CanInstance() => instancing && buffers.CanInstance();

    private bool DrawInstances(in Matrix4x4 view, double song, int frame)
    {
        FloorGpuStats.Enter(Stage.Query);
        tree.Begin(view, song, ADOBase.controller.currentSeqID);
        Side(view);
        int count = 0, built = 0;
        bool complete = true;
        while (tree.ProbeLeaf(out int first, out int end))
        {
            if (count == leaves.Length) { complete = false; break; }
            leaves[count++] = (first, end);
        }
        FloorGpuStats.Leave(Stage.Query);
        instances ??= new FloorInstances(FloorInstances.Buffers);
        evict ??= Retire;
        instances.BeginPass();
        pageFrame = frame;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var (first, end) = leaves[i];
                if (!Fixed(first)) complete &= InstanceRange(first, end, song, 0);
                else if (Stays(first, end, frame, ref built) && !InstanceRange(first, end, song, 0))
                {
                    // One page cannot hold this leaf. Leave it to strips while it stays in view.
                    visits[first / BoundsHierarchy.LeafSize].Streak = int.MinValue;
                    complete = false;
                }
            }
            for (int i = 0; i < packedCount; i++)
            {
                var page = packedRanges[i].Page;
                if (!page.Empty) buffers.Prepare(page, top.Mesh, top.Texture, gc.tex_clear, floorLayer, floorSorting);
            }
            FloorGpuStats.Enter(Stage.Upload);
            instances.Upload(buffers.InstanceMaterial);
            FloorGpuStats.Leave(Stage.Upload);
            for (int i = 0; i < packedCount; i++)
            {
                var page = packedRanges[i].Page;
                if (page.Empty || tree.Frustum.Outside(page.Bounds.min, page.Bounds.max)) continue;
                buffers.Submit(page);
                LastBodiesDrawn += page.Bodies;
            }
        }
        catch (Exception ex)
        {
            Main.Warn($"Using the 4.4 floor path: {ex.Message}");
            instancing = weaving = false;
            for (int i = 0; i < packedCount; i++) Retire(packedRanges[i].Page);
            packedCount = 0;
            packedByLeaf.Clear();
            LastBodiesDrawn = 0;
            instances.Dispose();
            instances = null;
            buffers.Begin();
            return false;
        }
        // Scattered floors share one order. Emit them from the usual traversal, whose sequence decides their ties.
        for (int i = 0; i < packedCount; i++) complete &= !Loose(packedRanges[i].Page);
        double clock = store.ClockAt(song);
        settled = store.SettledBy(clock);
        for (int i = 0; i < count; i++)
            if (Woven(leaves[i].First)) WeaveLeaf(leaves[i].First, leaves[i].End, song, clock);
        LeaveScreen(song);
        Freshen(count, ADOBase.controller.currentSeqID, song);
        Remember(view, frame);
        // The traversal then visits only the leaves that still have floors to draw.
        for (int i = 0; !complete && i < count; i++)
            if (Woven(leaves[i].First) || Whole(leaves[i].First, leaves[i].End)) tree.Drop(leaves[i].First);
        return complete;
    }

    private bool Whole(int first, int end)
    {
        if (!Packed(first, out var page) || page.First != first || page.End != end) return false;
        uint holes = 0;
        foreach (uint bits in page.Holes) holes |= bits;
        return holes == 0;
    }

    private int freshened;
    private double freshSong;

    // One event can dirty every floor of the track. Sample up to 250 lagging floors a second, so that such a frame doesn't
    // replay them all. This moves checkpoints alone. Holds are out, because sampling one asks for its proxy.
    private void Freshen(int count, int current, double song)
    {
        double passed = song - freshSong;
        if (passed >= 0 && passed < .004) return;
        freshSong = song;
        int most = passed > 0 && passed < .016 ? (int)(passed * 250) : 4;
        // Soon new to the screen.
        int ahead = (current / BoundsHierarchy.LeafSize + 1) * BoundsHierarchy.LeafSize;
        for (int looked = 0, done = 0; looked < 16 && done < most; looked++)
        {
            int at = freshened++ & int.MaxValue, leaf = at / BoundsHierarchy.LeafSize % (count + 1);
            int id = (leaf == count ? ahead : leaves[leaf].First) + at % BoundsHierarchy.LeafSize;
            if (id >= store.Count || !store.Lags(id) || store.Interleaves(id) || Fixed(id)) continue;
            SampleTint(id, song);
            done++;
        }
    }

    private bool InstanceRange(int first, int end, double song, int depth)
    {
        if (end - first < 8 || packedCount == packedRanges.Length) return false;
        var page = instances.Find(first, end, store.Count, pageFrame, evict);
        if (page == null) return false;
        if (!(page.Broken && (page.Permanent || Blocked(page, song))) && Refresh(page, song))
        {
            Pack(first, end, page);
            return true;
        }
        if (depth == Splits) return false;
        // The light of the tile at BreakLow is drawn two floors earlier. Aligned cuts let the
        // surviving pages stay resident while a break moves along the track.
        int left = (page.BreakLow - 2) & -Align, right = (page.BreakHigh + Align - 1) & -Align;
        InstanceRange(first, Math.Min(left, end), song, depth + 1);
        InstanceRange(Math.Max(right, first), end, song, depth + 1);
        return false;
    }

    private void Pack(int first, int end, FloorPage page)
    {
        int leaf = first / BoundsHierarchy.LeafSize;
        // The ranges of one leaf are packed in a row: first index in the high half, end in the low half.
        ulong start = packedByLeaf.TryGetValue(leaf, out ulong span) ? span >> 32 : (uint)packedCount;
        packedByLeaf[leaf] = start << 32 | (uint)(packedCount + 1);
        packedRanges[packedCount++] = (first, end, page);
        FloorGpuStats.Pages++;
    }

    // Zero times NaN or an infinity is NaN, which equals nothing.
    private static bool Drawable(in TilePose p) => p.Scale.x != 0 && p.Scale.y != 0 &&
        p.Opacity * 0f + p.Scale.x * 0f + p.Scale.y * 0f + p.Scale.z * 0f + p.Euler.x * 0f + p.Euler.y * 0f + p.Euler.z * 0f == 0f;

    private int Expected(int id) => (100 + store.Count - id) * 5;

    // Unity compares sorting orders as signed 16-bit values.
    private static bool Below(int order, int low) => unchecked((short)(order + 10) < (short)low);

    private bool Interferes(FloorPage page, int id, in TilePose p) => Drawable(p) && p.Opacity > 0 &&
        (p.Layer != 0 || p.SortingLayerId != 0 || p.Order != Expected(id) && !Below(p.Order, page.Low));

    private bool Blocked(FloorPage page, double song)
    {
        sampler(page.BreakId, song, out _, out var pose);
        FloorGpuStats.Sampled++;
        return Interferes(page, page.BreakId, pose);
    }

    private bool Break(FloorPage page, int id, bool permanent, double song)
    {
        page.Broken = true;
        page.Ready = false;
        page.Permanent = permanent;
        page.BreakId = id;
        page.BreakLow = Math.Max(page.First, Math.Min(id, page.End - 1));
        page.BreakHigh = Math.Max(page.First + 1, id + 1);
        if (!permanent)
        {
            // Retracting tiles are consecutive. Leave the whole group and its last three neighbours dynamic.
            int last = id;
            while (last + 1 < page.End)
            {
                sampler(last + 1, song, out _, out var pose);
                if (!Interferes(page, last + 1, pose)) break;
                last++;
            }
            page.BreakHigh = Math.Max(page.First + 1, last + 4);
        }
        Retire(page);
        return false;
    }

    // False leaves the range to smaller pages and the dynamic path.
    internal bool Refresh(FloorPage page, double song)
    {
        bool same = page.Ready && page.Epoch == paintEpoch && page.Version == store.FrameVersion && page.Song == song;
        int count = page.Count, bodies = page.Bodies;
        FloorGpuStats.Visited += bodies;
        Span<uint> dirty = stackalloc uint[FloorPage.Words];
        bool all = !page.Ready || page.Epoch != paintEpoch;
        Span<uint> still = stackalloc uint[FloorPage.Words];
        still.Clear();
        float size = 0;
        int styles = 0;
        if (!all && !same)
        {
            Span<uint> edge = stackalloc uint[1], tint = stackalloc uint[FloorPage.Words], unused = stackalloc uint[1];
            int bodyWords = (bodies + 31) / 32;
            if (bodyWords < FloorPage.Words) dirty.Slice(bodyWords).Clear();
            all = !store.TryPoseChanges(page.Pose, song, page.First, page.End, dirty.Slice(0, bodyWords), tint, still.Slice(0, bodyWords), out size, out styles) ||
                count > bodies && !store.TryPoseChanges(page.Pose, song, page.End, page.LightEnd, edge, unused);
            for (int i = bodies; !all && i < count; i++)
                if ((edge[0] & (1u << (i - bodies))) != 0) dirty[i >> 5] |= 1u << i;
            if (!all)
                for (int word = 0; word < bodyWords; word++) page.Deferred[word] |= tint[word];
        }
        else if (!all) dirty.Clear();
        if (all)
        {
            dirty.Clear();
            for (int i = 0; i < count; i++) dirty[i >> 5] |= 1u << i;
            if (!page.Ready)
            {
                int low = Expected(page.End - 1), high = Expected(page.First) + 10;
                if (unchecked((short)high - (short)low) != high - low)
                {
                    Break(page, page.First, true, song);
                    page.BreakHigh = page.End;
                    return false;
                }
                page.Before = false;
                for (int id = Math.Max(0, page.First - 3); id < page.First; id++) page.Before |= store.Retracts(id);
                for (int i = 0; i < count; i++)
                    if (!page.Slots[i].Shaped) page.Slots[i].Uv = FloorTextureOffsets.Get(page.First + i);
            }
        }
        else
        {
            // With these two styles a hit changes no light. Another style starts the pages afresh.
            if (page.Hit != VirtualTileRuntime.HitRevision && VirtualTileRuntime.Pool != null &&
                lastStyle is not (TileFlashStyle.AlwaysOn or TileFlashStyle.AlwaysBlack)) Hits(page, dirty);
            for (int word = 0; !same && word < FloorPage.Words; word++)
                for (uint bits = page.Ticking[word]; bits != 0; bits &= bits - 1)
                {
                    int i = word * 32 + FloorInstances.Low(bits);
                    ref var s = ref page.Slots[i];
                    if (Phase((float)song, s.Beat) != s.Phase) dirty[word] |= 1u << i;
                }
        }
        if (page.Before && !same)
            for (int id = Math.Max(0, page.First - 3); id < page.First; id++)
            {
                sampler(id, song, out _, out var pose);
                FloorGpuStats.Sampled++;
                if (Interferes(page, id, pose)) return Break(page, id, false, song);
            }
        bool late = Wait(page, dirty, still, size, styles);
        // A colour that changes off screen can wait. The tile's geometry is current, so any camera can test it.
        Span<uint> tinted = stackalloc uint[FloorPage.Words];
        tinted.Clear();
        for (int word = 0; word < FloorPage.Words; word++)
        {
            uint bits = page.Deferred[word] & ~dirty[word];
            if (bits == 0 || tree.Frustum.Outside(page.Min[word], page.Max[word])) continue;
            for (; bits != 0; bits &= bits - 1)
            {
                ref var s = ref page.Slots[word * 32 + FloorInstances.Low(bits)];
                if (s.Shown && !Beyond(s.BodyCenter, s.BodyExtent))
                    tinted[word] |= bits & (0 - bits);
            }
        }
        FloorGpuStats.Enter(Stage.Record);
        for (int word = 0; word < FloorPage.Words; word++)
            for (uint bits = dirty[word]; bits != 0; bits &= bits - 1)
                if (!Update(page, word * 32 + FloorInstances.Low(bits), song)) return false;
        for (int word = 0; late && word < FloorPage.Words; word++)
            for (uint bits; (bits = page.Late[word]) != 0 && (lateLeft > 0 || page.ShapeDirty); lateLeft--)
            {
                page.Late[word] = bits & (bits - 1);
                if (!Update(page, word * 32 + FloorInstances.Low(bits), song)) return false;
            }
        for (int word = 0; word < FloorPage.Words; word++)
            for (uint bits = tinted[word]; bits != 0; bits &= bits - 1) Tint(page, word * 32 + FloorInstances.Low(bits), song);
        if (page.ShapeDirty && !page.Arrange(top.Mesh))
        {
            Break(page, page.First, true, song);
            int middle = (page.First + page.End) / 2 & -Align;
            page.BreakLow = middle + 2;
            page.BreakHigh = middle;
            return false;
        }
        if (page.LayoutDirty) page.Layout();
        if (page.BoundsDirty != 0) page.Measure();
        Settle(page);
        FloorGpuStats.Leave(Stage.Record);
        if (!same) page.Pose = store.StampPose(song);
        page.Song = song;
        page.Version = store.FrameVersion;
        page.Epoch = paintEpoch;
        page.Hit = VirtualTileRuntime.HitRevision;
        page.LastFrame = pageFrame;
        page.Ready = true;
        page.Broken = false;
        return true;
    }

    private const int LatePerFrame = 64;
    private int lateLeft, lateFrame;
    private float lightReach;

    // One event can recolour or hide the whole track. Tiles that stay off screen then follow in the next frames, a few in each.
    // Adds the others to dirty. True when this frame may update some of the rest.
    private bool Wait(FloorPage page, Span<uint> dirty, Span<uint> still, float size, int styles)
    {
        if (lateFrame != pageFrame)
        {
            lateFrame = pageFrame;
            lateLeft = LatePerFrame;
            lightReach = top.Mesh == null ? 0 : Reach(top.Mesh.Bounds, top.Local) * 1.001f + .01f;
        }
        uint some = 0;
        for (int word = 0; word < FloorPage.Words; word++) some |= page.Late[word] | still[word];
        if (some == 0) return false;
        bool can = page.Ready && page.LastFrame >= pageFrame - 1, fresh = false, any = false;
        for (int word = 0; word < FloorPage.Words; word++)
        {
            fresh |= still[word] != 0;
            uint wait = (page.Late[word] | still[word]) & ~dirty[word];
            for (uint bits = wait; bits != 0; bits &= bits - 1)
            {
                int i = word * 32 + FloorInstances.Low(bits);
                ref var s = ref page.Slots[i];
                if (can && (still[word] & bits & (0 - bits)) != 0)
                {
                    if (s.Scale < size) s.Scale = size;
                    if ((styles & ~s.Styles) != 0) Cover(ref s, page.First + i, styles & ~s.Styles);
                }
                if (can && Away(s)) continue;
                dirty[word] |= bits & (0 - bits);
                wait &= ~(bits & (0 - bits));
            }
            page.Late[word] = wait;
            any |= wait != 0;
        }
        return any && !fresh;
    }

    private void Cover(ref FloorPage.Slot s, int id, int styles)
    {
        for (int style = 0; styles >> style != 0; style++)
        {
            if ((styles >> style & 1) == 0) continue;
            var mesh = WarmShape(templates, id, (TrackStyle)style, dimensions, out _, out _);
            if (mesh != null) s.Reach = mesh.Valid ? Math.Max(s.Reach, Reach(mesh.Bounds)) : float.PositiveInfinity;
        }
        s.Styles |= styles;
    }

    private static float Reach(in Bounds bounds) => (bounds.center.magnitude + bounds.extents.magnitude) * 1.001f + .01f;

    // The tile can show nothing in this view, in the earlier ones of this frame and in those of the last.
    private bool Away(in FloorPage.Slot s)
    {
        float reach = s.Reach * s.Scale;
        var extent = new Vector3(reach, reach, reach);
        if (!Beyond(s.Position, extent)) return false;
        foreach (ref var pass in passes.AsSpan())
            if (pass.Frustum != null && pass.Frame >= pageFrame - 1 && pass.Frustum.Visible(in s.Position, in extent)) return false;
        return true;
    }

    // Every hit runs this for each page on screen, so it reads bits instead of the large slots.
    private static void Hits(FloorPage page, Span<uint> dirty)
    {
        var history = VirtualDrawBuffers.History();
        var slots = VirtualTileRuntime.Pool.Slots;
        int start = VirtualTileRuntime.StartId, first = page.First, count = page.Count;
        for (int i = 0, word = 0; i < count; word++)
        {
            uint lit = 0;
            for (int bit = 0; bit < 32 && i < count; bit++, i++)
                if (history[first + i] >= 128 || first + i <= start || slots[first + i] is { hasLit: true }) lit |= 1u << bit;
            dirty[word] |= lit ^ page.Lit[word];
        }
    }

    private static bool Lit(int id) => id <= VirtualTileRuntime.StartId || VirtualDrawBuffers.History()[id] >= 128 ||
        VirtualTileRuntime.Pool.Slots[id] is { hasLit: true };

    private bool Update(FloorPage page, int i, double song)
    {
        int id = page.First + i;
        bool edge = id >= page.End;
        ref var s = ref page.Slots[i];
        if (store.Interleaves(id)) return Break(page, id, true, song);
        FloorGpuStats.Enter(Stage.Sample);
        sampler(id, song, out var floor, out var pose);
        FloorGpuStats.Leave(Stage.Sample);
        FloorGpuStats.Sampled++;
        FloorPage.Set(page.Deferred, i, false);
        page.Idle &= ~(1 << (i >> 5));
        bool drawable = Drawable(pose), visible = drawable && pose.Opacity > 0;
        if (visible && (floor.IsPortal || pose.Icon == FloorIcon.Portal)) return Break(page, id, true, song);
        if (Interferes(page, id, pose)) return Break(page, id, false, song);
        // An order below the whole page doesn't split it. Scattered floors all move there.
        bool hole = visible && pose.Order != Expected(id), tracked = visible && !hole && top.Mesh != null;
        if (s.Opacity != pose.Opacity || s.Glow != pose.Glow || s.Tracked != tracked)
        {
            if (s.Tracked) CatchUp(page, ref s, id);
            else if (lights.TryGetValue(id, out var known)) s.LightFrame = known.Seen;
            FloorPage.Set(page.Unsettled, i, tracked || drawable && !visible);
        }
        s.Tracked = tracked;
        s.Opacity = pose.Opacity;
        s.Glow = pose.Glow;
        s.Position = pose.Position;
        s.Scale = Math.Max(Math.Max(Abs(pose.Scale.x), Abs(pose.Scale.y)), Abs(pose.Scale.z));
        if (s.Hole != hole) FloorPage.Set(page.Holes, i, s.Hole = hole);
        if (VirtualTileRuntime.Pool != null) FloorPage.Set(page.Lit, i, Lit(id));
        if (!s.Shaped || s.Style != pose.Style)
        {
            Dimensions(dimensions, floor, pose.Style, out float width, out float length);
            FloorTemplateCache.Template mesh = null;
            if (width > 0 && length > 0 && float.IsFinite(width + length))
            {
                mesh = BodyTemplate(floor, pose.Style, width, length, true);
                if (mesh == templates.Simple || !mesh.Valid) return Break(page, id, true, song);
            }
            if (!edge) page.Reshape(i, mesh);
            s.Body = mesh;
            s.Reach = mesh == null ? lightReach : Math.Max(Reach(mesh.Bounds), lightReach);
            s.Styles = 1 << (int)pose.Style;
            const int neon = 1 << (int)TrackStyle.Neon | 1 << (int)TrackStyle.NeonLight | 1 << (int)TrackStyle.Basic;
            if ((s.Styles & neon) != 0) s.Styles = neon;
            s.Style = pose.Style;
            s.Shaped = true;
        }
        bool shown = visible && !hole && pose.Body && s.Body != null && Visible(floorLayer);
        bool light = tracked && pose.Top && !pose.DisableGlow && float.IsFinite(pose.Glow) && Visible(top.Layer);
        Matrix4x4 matrix = default, glow = default;
        if (shown || light) matrix = Transform(pose);
        shown = shown && Box(s.Body.Bounds, matrix, out s.BodyCenter, out s.BodyExtent);
        if (light)
        {
            glow = matrix * top.Local;
            light = Box(top.Mesh.Bounds, glow, out s.LightCenter, out s.LightExtent);
        }
        if (shown || light || s.Shown || s.LightOn) page.BoundsDirty |= 1 << (i >> 5);
        s.Shown = shown;
        s.LightOn = light;
        if (!edge)
        {
            var record = instances.At(page, i);
            tickBeat = 0;
            if (shown)
            {
                BodyPaint(floor, pose, floorLayer, (float)song, page, i, out var state);
                record.Place(matrix);
                Paint(state, ref record);
                Assign(ref s.Main, state.Main);
                Assign(ref s.Tile, state.Tile);
                Assign(ref s.Perlin, state.Perlin);
                Assign(ref s.Icon, ReferenceEquals(state.Icon, gc.tex_clear) ? null : state.Icon);
                Assign(ref s.Outline, ReferenceEquals(state.Outline, gc.tex_clear) ? null : state.Outline);
                page.LayoutDirty |= page.RunCount == 0 || !page.Runs[s.Run].Covers(s);
            }
            else record.Paint.z = 0;
            if (s.Beat != tickBeat) FloorPage.Set(page.Ticking, i, tickBeat != 0);
            s.Beat = tickBeat;
            if (tickBeat != 0) s.Phase = Phase((float)song, tickBeat);
            instances.Write(page, i, record);
        }
        var lamp = instances.At(page, FloorInstances.LightBase + i);
        if (light) lamp.Place(glow);
        Lamp(page, i, ref lamp);
        return true;
    }

    // Everything but the body's colour is current.
    private void Tint(FloorPage page, int i, double song)
    {
        if (!store.TryTint(page.First + i, song, out var color)) color = SampleTint(page.First + i, song);
        FloorPage.Set(page.Deferred, i, false);
        instances.Tint(page, i, color);
    }

    // Apart from Tint, which would otherwise clear the large structs on every call.
    private Color SampleTint(int id, double song)
    {
        sampler(id, song, out _, out var pose);
        FloorGpuStats.Sampled++;
        return pose.Color;
    }

    private struct SidePlane { internal float X, Y, Z, W, AX, AY, AZ, AW; }

    // The left, right, bottom and top planes of this pass.
    private SidePlane side0, side1, side2, side3;

    private void Side(in Matrix4x4 view)
    {
        var r3 = view.GetRow(3);
        var r0 = view.GetRow(0);
        var r1 = view.GetRow(1);
        side0 = MakeSide(r3 + r0);
        side1 = MakeSide(r3 - r0);
        side2 = MakeSide(r3 + r1);
        side3 = MakeSide(r3 - r1);

        static SidePlane MakeSide(Vector4 p) => new()
        {
            X = p.x, Y = p.y, Z = p.z, W = p.w,
            AX = Abs(p.x), AY = Abs(p.y), AZ = Abs(p.z), AW = Abs(p.w)
        };
    }

    // True only for a box that is off screen. The slack covers the rounding, so some boxes near the edge give false.
    private bool Beyond(in Vector3 center, in Vector3 extent)
    {
        float x = center.x, y = center.y, z = center.z;
        float ex = extent.x * 1.001f + .01f, ey = extent.y * 1.001f + .01f, ez = extent.z * 1.001f + .01f;
        return OutsideSide(in side0, x, y, z, ex, ey, ez) || OutsideSide(in side1, x, y, z, ex, ey, ez) ||
            OutsideSide(in side2, x, y, z, ex, ey, ez) || OutsideSide(in side3, x, y, z, ex, ey, ez);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OutsideSide(in SidePlane p, float x, float y, float z, float ex, float ey, float ez)
    {
        float a = p.X * x, b = p.Y * y, c = p.Z * z;
        float slack = (Abs(a) + Abs(b) + Abs(c) + p.AW) * 1e-6f + 1e-5f;
        return a + b + c + p.W + p.AX * ex + p.AY * ey + p.AZ * ez < -slack;
    }

    // Mono's write barrier costs more than this test.
    private static void Assign(ref Texture to, Texture value)
    {
        if (!ReferenceEquals(to, value)) to = value;
    }

    private void Lamp(FloorPage page, int i, ref FloorInstance record)
    {
        ref var s = ref page.Slots[i];
        bool on = s.LightOn && s.Top.a != 0;
        if (on)
        {
            record.Color = s.Top;
            record.Shadow = record.IconColor = record.Offset = record.Icon = default;
        }
        record.Paint = new Vector4(0, 0, on ? FloorInstance.Light | FloorInstance.Visible : 0, 0);
        instances.Write(page, FloorInstances.LightBase + i, record);
    }

    // Mono calls the conversion that Unity declares.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(in Color from, ref Vector4 to)
    {
        to.x = from.r; to.y = from.g; to.z = from.b; to.w = from.a;
    }

    private void Paint(in State s, ref FloorInstance r)
    {
        Copy(s.Color, ref r.Color);
        Copy(s.Shadow, ref r.Shadow);
        Copy(s.IconColor, ref r.IconColor);
        r.Offset = new Vector4(s.Offset.x, s.Offset.y, s.Offset.z, s.Alpha);
        r.Icon = new Vector4(s.Angle, s.IconScale, s.Flash, s.FlashColor);
        r.Paint = new Vector4(s.Scale, s.Tune, FloorInstance.Visible | (s.Sprite ? FloorInstance.Sprite : 0) |
            (s.Flipped ? FloorInstance.Flipped : 0) |
            (ReferenceEquals(s.Icon, gc.tex_clear) ? 0 : FloorInstance.HasIcon) |
            (ReferenceEquals(s.Outline, gc.tex_clear) ? 0 : FloorInstance.HasOutline), 0);
    }

    // LightState writes depend on whether a floor was on screen in the previous frame. Only floors
    // whose light can still change are tested; the others keep their colour however long they stay visible.
    private void Settle(FloorPage page)
    {
        for (int word = 0; word < FloorPage.Words; word++)
        {
            uint bits = page.Unsettled[word];
            if (bits == 0) continue;
            bool outside = tree.Frustum.Outside(page.Min[word], page.Max[word]);
            // Nothing in this word was left to do off screen, and no tile in it has changed since.
            if (outside && (page.Idle & (1 << word)) != 0) continue;
            bool idle = outside;
            for (; bits != 0; bits &= bits - 1)
            {
                int i = word * 32 + FloorInstances.Low(bits), id = page.First + i;
                ref var s = ref page.Slots[i];
                if (s.Tracked && outside && s.LightFrame < pageFrame - 1) continue;
                idle = false;
                bool exposed = s.Tracked && !outside && Exposed(tree.Frustum, s);
                if (!lights.TryGetValue(id, out var light) && !exposed)
                {
                    if (!s.Tracked) FloorPage.Set(page.Unsettled, i, false);
                    continue;
                }
                if (light.Once(lightPass)) light.Sample(top.Initial, pageFrame, exposed, false, s.Opacity, s.Glow);
                lights[id] = light;
                s.LightFrame = pageFrame;
                if (!s.Top.Equals(light.Top))
                {
                    s.Top = light.Top;
                    var lamp = instances.At(page, FloorInstances.LightBase + i);
                    Lamp(page, i, ref lamp);
                }
                if (!s.Tracked || light.Settled(s.Opacity, s.Glow)) FloorPage.Set(page.Unsettled, i, false);
            }
            page.Idle = idle ? page.Idle | 1 << word : page.Idle & ~(1 << word);
        }
    }

    private static bool Exposed(FrustumCull frustum, in FloorPage.Slot s) =>
        s.Shown && frustum.Visible(in s.BodyCenter, in s.BodyExtent) ||
        s.LightOn && frustum.Visible(in s.LightCenter, in s.LightExtent);

    private void CatchUp(FloorPage page, ref FloorPage.Slot s, int id)
    {
        if (page.LastFrame < pageFrame - 1 || !lights.TryGetValue(id, out var light)) return;
        int seen = light.Seen;
        foreach (ref var pass in passes.AsSpan())
            if (pass.Frustum != null && pass.Frame > seen && pass.Frame >= pageFrame - 1 && pass.Frame <= page.LastFrame &&
                Exposed(pass.Frustum, s)) seen = pass.Frame;
        s.LightFrame = seen;
        if (seen == light.Seen) return;
        light.Touch(seen);
        lights[id] = light;
    }

    // The dynamic path reads LightState directly, so publish the frames this page skipped.
    private void Retire(FloorPage page)
    {
        for (int i = 0; i < page.Count; i++)
        {
            ref var s = ref page.Slots[i];
            if (s.Tracked) CatchUp(page, ref s, page.First + i);
            s.Tracked = false;
        }
        Array.Clear(page.Unsettled, 0, FloorPage.Words);
        page.Ready = false;
    }

    private void Remember(in Matrix4x4 view, int frame)
    {
        ref var last = ref passes[passIndex];
        if (last.Frustum != null && last.Frame == frame && last.View.Equals(view)) return;
        ref var pass = ref passes[passIndex = (passIndex + 1) % passes.Length];
        pass.Frustum ??= new FrustumCull();
        pass.Frustum.Set(view);
        pass.View = view;
        pass.Frame = frame;
    }

    private bool LightPacked(int id)
    {
        int owner = Math.Max(0, id - 2);
        if (!Packed(owner, out var page)) return false;
        return page == null || id < page.LightEnd && !page.Slots[id - page.First].Hole;
    }

    // Submit the first two lights when nothing packs their slot. True when the page has holes to fill.
    private bool Loose(FloorPage page)
    {
        if (page.First > 0)
            for (int i = 0; i < 2; i++)
            {
                ref var s = ref page.Slots[i];
                int id = page.First + i;
                if (s.Hole || !s.LightOn || s.Top.a == 0 || LightPacked(id) ||
                    !tree.Frustum.Project(new Bounds(s.LightCenter, 2 * s.LightExtent), out _)) continue;
                ref var r = ref instances.At(page, FloorInstances.LightBase + i);
                var matrix = Matrix4x4.identity;
                matrix.SetRow(0, r.Row0);
                matrix.SetRow(1, r.Row1);
                matrix.SetRow(2, r.Row2);
                AddGlow(top, matrix, s.Top, Expected(id) + 10, id, true);
            }
        uint holes = 0;
        foreach (uint bits in page.Holes) holes |= bits;
        return holes != 0;
    }

    private static bool Phase(float time, float beat) => time - beat * 2 * Mathf.Floor(time / (beat * 2)) < beat;
}
