using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

[StructLayout(LayoutKind.Sequential)]
internal struct FloorInstance
{
    // Flags are small exact integers in Paint.z. Reinterpreted bits could be NaN and lose their pattern.
    internal const int Visible = 1, Sprite = 2, Flipped = 4, Light = 8, HasIcon = 16, HasOutline = 32;

    internal Vector4 Row0, Row1, Row2;       // local-to-world 3x4
    internal Vector4 Color, Shadow, IconColor;
    internal Vector4 Offset;                 // xyz = UV2Offset.xyz, w = alpha
    internal Vector4 Icon;                   // angle, scale, flash, flashColor
    internal Vector4 Paint;                  // tileScale, shadowTune, flags, reserved

    internal void Place(in Matrix4x4 m)
    {
        Row0 = new Vector4(m.m00, m.m01, m.m02, m.m03);
        Row1 = new Vector4(m.m10, m.m11, m.m12, m.m13);
        Row2 = new Vector4(m.m20, m.m21, m.m22, m.m23);
    }

    internal static unsafe bool Same(in FloorInstance x, in FloorInstance y)
    {
        fixed (FloorInstance* p = &x, q = &y)
        {
            ulong* a = (ulong*)p, b = (ulong*)q;
            for (int i = 0; i < FloorInstances.Stride / 8; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}

// Up to one 256-floor leaf. Geometry stays local; a pose or paint change writes only records.
internal sealed class FloorPage
{
    internal const int Capacity = BoundsHierarchy.LeafSize + 2, Words = (Capacity + 31) / 32;

    internal struct Slot
    {
        internal Template Body;
        internal Texture Main, Tile, Perlin, Icon, Outline;
        internal Vector3 BodyCenter, BodyExtent, LightCenter, LightExtent;
        internal Vector4 Uv;
        internal Color Top;
        internal Vector3 Position;
        internal float Opacity, Glow, Beat, Scale, Reach;
        internal TrackStyle Style;
        // Styles are the bits of those that Reach covers.
        internal int Start, Run, LightFrame, Styles;
        // The vertices and indices that the page's mesh holds for this body.
        internal int VertexRoom, IndexRoom;
        // Tracked slots own their LightState. A hole is drawn by the dynamic path at its own order.
        internal bool Shaped, Shown, LightOn, Tracked, Hole, Phase;
    }

    internal struct Run
    {
        internal Texture Main, Tile, Perlin, Icon, Outline;
        internal int Start, End;

        internal Run(in Slot s, int start)
        {
            Main = s.Main; Tile = s.Tile; Perlin = s.Perlin; Icon = s.Icon; Outline = s.Outline;
            Start = start; End = 0;
        }

        private bool Base(in Run s) => ReferenceEquals(Main, s.Main) && ReferenceEquals(Tile, s.Tile) &&
            ReferenceEquals(Perlin, s.Perlin);

        internal bool SameTextures(in Run s) => Base(s) && ReferenceEquals(Icon, s.Icon) && ReferenceEquals(Outline, s.Outline);

        // Building a Run for each slot costs five write barriers.
        private bool Base(in Slot s) => ReferenceEquals(Main, s.Main) && ReferenceEquals(Tile, s.Tile) &&
            ReferenceEquals(Perlin, s.Perlin);

        internal bool Covers(in Slot s) => Base(s) && (s.Icon is null || ReferenceEquals(Icon, s.Icon)) &&
            (s.Outline is null || ReferenceEquals(Outline, s.Outline));

        internal bool Join(in Slot s) => Base(s) && Join(s.Icon, s.Outline);
        internal bool Join(in Run s) => Base(s) && Join(s.Icon, s.Outline);

        private bool Join(Texture icon, Texture outline)
        {
            if (Icon is not null && icon is not null && !ReferenceEquals(Icon, icon) ||
                Outline is not null && outline is not null && !ReferenceEquals(Outline, outline)) return false;
            if (Icon is null && icon is not null) Icon = icon;
            if (Outline is null && outline is not null) Outline = outline;
            return true;
        }
    }

    internal readonly int Index;
    internal readonly Slot[] Slots = new Slot[Capacity];
    internal readonly Run[] Runs = new Run[BoundsHierarchy.LeafSize];
    internal readonly uint[] Unsettled = new uint[Words], Holes = new uint[Words], Ticking = new uint[Words], Deferred = new uint[Words],
        Lit = new uint[Words], Reshaped = new uint[Words], Late = new uint[Words];
    internal readonly Vector3[] Min = new Vector3[Words], Max = new Vector3[Words];
    internal readonly List<Material> Materials = new(8);
    internal int First = -1, End, LightEnd, Low, Stamp, RunCount, Vertices, Indices, BoundsDirty, Idle;
    internal int Epoch, Hit, Version, LastFrame, BreakId, BreakLow, BreakHigh;
    internal double Song;
    internal PoseStamp Pose;
    internal Bounds Bounds;
    internal bool Ready, ShapeDirty, LayoutDirty, MeshDirty, RunsDirty, BoundsMoved, Before, Broken, Permanent, Empty, Reindexed;
    internal VirtualDrawBuffers.Chunk Batch;

    internal FloorPage(int index) => Index = index;
    internal int Bodies => End - First;
    internal int Count => LightEnd - First;

    internal void Assign(int first, int end, int count)
    {
        First = first;
        End = end;
        LightEnd = Math.Min(end + 2, count);
        Low = (100 + count - (end - 1)) * 5;
        Array.Clear(Slots, 0, Slots.Length);
        Array.Clear(Unsettled, 0, Words);
        Array.Clear(Holes, 0, Words);
        Array.Clear(Ticking, 0, Words);
        Array.Clear(Deferred, 0, Words);
        Array.Clear(Lit, 0, Words);
        Array.Clear(Reshaped, 0, Words);
        Array.Clear(Late, 0, Words);
        BoundsDirty = (1 << Words) - 1;
        LastFrame = int.MinValue;
        RunCount = Idle = 0;
        ShapeDirty = BoundsMoved = true;
        Ready = Broken = Permanent = Before = Reindexed = false;
    }

    internal static void Set(uint[] bits, int i, bool value)
    {
        if (value) bits[i >> 5] |= 1u << i;
        else bits[i >> 5] &= ~(1u << i);
    }

    // A body with the same indices as before replaces only vertices. One that fits into its place replaces its indices too.
    internal void Reshape(int i, Template mesh)
    {
        ref var s = ref Slots[i];
        var old = s.Body;
        if (ReferenceEquals(old, mesh)) return;
        if (old == null || mesh == null || mesh.Vertices.Length > s.VertexRoom || mesh.Indices.Length > s.IndexRoom)
        {
            ShapeDirty = true;
            return;
        }
        Set(Reshaped, i, true);
        Reindexed |= old.Vertices.Length != mesh.Vertices.Length || !ReferenceEquals(old.Indices, mesh.Indices);
    }

    // The slots that Reshape marked since the last call, as one range. False without any.
    internal bool TakeReshaped(out int low, out int high)
    {
        low = -1;
        high = -1;
        for (int word = 0; word < Words; word++)
            for (uint bits = Reshaped[word]; bits != 0; bits &= bits - 1)
            {
                high = word * 32 + FloorInstances.Low(bits);
                if (low < 0) low = high;
            }
        if (low < 0) return false;
        Array.Clear(Reshaped, 0, Words);
        return true;
    }

    // Index offsets in painter order: each body after the light two floors ahead that ties with it.
    internal bool Arrange(Template light)
    {
        int lightVertices = light?.Vertices.Length ?? 0, lightIndices = light?.Indices.Length ?? 0;
        Vertices = Indices = 0;
        for (int i = Bodies - 1; i >= 0; i--)
        {
            ref var s = ref Slots[i];
            s.Start = Indices;
            Vertices += s.VertexRoom = s.Body?.Vertices.Length ?? 0;
            Indices += s.IndexRoom = s.Body?.Indices.Length ?? 0;
            if (i + 2 >= Count) continue;
            Vertices += lightVertices;
            Indices += lightIndices;
        }
        if (First == 0)
        {
            Vertices += Math.Min(2, Count) * lightVertices;
            Indices += Math.Min(2, Count) * lightIndices;
        }
        ShapeDirty = false;
        MeshDirty = LayoutDirty = true;
        return Vertices <= ushort.MaxValue && Indices <= ushort.MaxValue * 6;
    }

    // Painter order is descending floor ID. Equal keys never merge across a different one.
    internal void Layout()
    {
        RunCount = 0;
        for (int i = Bodies - 1; i >= 0; i--)
        {
            ref var s = ref Slots[i];
            if (s.Shown)
            {
                if (RunCount == 0) Runs[RunCount++] = new Run(s, 0);
                else if (!Runs[RunCount - 1].Join(s))
                {
                    Runs[RunCount - 1].End = s.Start;
                    Runs[RunCount++] = new Run(s, s.Start);
                }
            }
            s.Run = Math.Max(0, RunCount - 1);
        }
        if (RunCount == 0) Runs[RunCount++] = default;
        Runs[RunCount - 1].End = Indices;
        LayoutDirty = false;
        RunsDirty = true;
        FloorGpuStats.Layouts++;
    }

    internal void Measure()
    {
        for (int word = 0; word < Words; word++)
        {
            if ((BoundsDirty & (1 << word)) == 0) continue;
            // Locals stay in registers, and Math.Abs is a native call on the player's Mono.
            float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
            for (int i = word * 32; i < Math.Min(word * 32 + 32, Count); i++)
            {
                ref var s = ref Slots[i];
                for (int part = s.Shown ? 0 : 1; part < (s.LightOn ? 2 : 1); part++)
                {
                    ref var center = ref part == 0 ? ref s.BodyCenter : ref s.LightCenter;
                    ref var extent = ref part == 0 ? ref s.BodyExtent : ref s.LightExtent;
                    float x = center.x, y = center.y, z = center.z, ex = extent.x, ey = extent.y, ez = extent.z;
                    // Cover float rounding of the shader's own transform.
                    float pad = .001f + 1e-6f * ((x < 0 ? -x : x) + (y < 0 ? -y : y) + (z < 0 ? -z : z) + ex + ey + ez);
                    ex += pad; ey += pad; ez += pad;
                    if (x - ex < x0) x0 = x - ex;
                    if (y - ey < y0) y0 = y - ey;
                    if (z - ez < z0) z0 = z - ez;
                    if (x + ex > x1) x1 = x + ex;
                    if (y + ey > y1) y1 = y + ey;
                    if (z + ez > z1) z1 = z + ez;
                }
            }
            Min[word] = new Vector3(x0, y0, z0);
            Max[word] = new Vector3(x1, y1, z1);
        }
        BoundsDirty = 0;
        var min = Min[0];
        var max = Max[0];
        for (int word = 1; word < Words; word++)
        {
            min = Vector3.Min(min, Min[word]);
            max = Vector3.Max(max, Max[word]);
        }
        Empty = !(max.x >= min.x);
        if (Empty) return;
        var center2 = min * .5f + max * .5f;
        var next = new Bounds(center2, Vector3.Max(max - center2, center2 - min) * 2);
        if (Bounds.Equals(next)) return;
        Bounds = next;
        BoundsMoved = true;
    }
}

// The CPU mirror, its dirty bits and the buffer that every page reads. Direct3D 11 queues a write behind the frames that
// draw from the buffer, so one buffer gets each change once. The OpenGL driver waits for them. There more buffers than
// queued frames take turns.
internal sealed class FloorInstances : IDisposable
{
    internal const int Stride = 144, LightBase = BoundsHierarchy.LeafSize, PageRecords = LightBase + FloorPage.Capacity;
    internal const int PageStep = 16, MaxPages = 64, Gap = 4, MaxRanges = PageRecords / (Gap + 2) + 1;
    internal static int Buffers => SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 ? 1 : 4;
    private const int Words = (PageRecords + 31) / 32;
    internal FloorPage[] Pages = Array.Empty<FloorPage>();
    internal FloorInstance[] Records = Array.Empty<FloorInstance>();
    // late = the changes of each of the last uploads, which the next buffer missed. touched = buffers that still need this page.
    private uint[] dirty = Array.Empty<uint>();
    private readonly uint[][] late;
    private byte[] touched = Array.Empty<byte>();
    private bool changed;
    private readonly GraphicsBuffer[] ring;
    private int turn, stamp, passStart;

    internal FloorInstances(int buffers = 4)
    {
        ring = new GraphicsBuffer[buffers];
        late = new uint[buffers - 1][];
        Grow();
    }

    internal void BeginPass() => passStart = stamp;

    internal bool Grow()
    {
        int old = Pages.Length, size = old + PageStep;
        if (size > MaxPages) return false;
        Array.Resize(ref Pages, size);
        Array.Resize(ref Records, size * PageRecords);
        Array.Resize(ref dirty, size * Words);
        for (int i = 0; i < late.Length; i++) Array.Resize(ref late[i], size * Words);
        Array.Resize(ref touched, size);
        for (int i = old; i < size; i++) Pages[i] = new FloorPage(i);
        changed = true;
        return true;
    }

    // A track that changes its pages quickly needs more of them. Growing in a frame of play copies all records and makes
    // every buffer again, which takes some milliseconds in each of the next frames.
    internal void Reserve()
    {
        while (Grow()) { }
        for (int i = 0; i < ring.Length; i++)
        {
            if (ring[i] is { } buffer && buffer.IsValid() && buffer.count == Records.Length) continue;
            ring[i]?.Dispose();
            ring[i] = null;
            changed = true;
            ring[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Records.Length, Stride);
            ring[i].SetData(Records);
        }
    }

    // Finds the resident page or assigns the least recently used one. A page of this pass is never evicted,
    // and one of the previous frame only when the working set cannot grow.
    internal FloorPage Find(int first, int end, int count, int frame, Action<FloorPage> evict)
    {
        FloorPage oldest = null;
        foreach (var page in Pages)
        {
            if (page.First == first && page.End == end) { page.Stamp = ++stamp; return page; }
            if ((page.Stamp <= passStart || page.First < 0) && (oldest == null || page.First < 0 && oldest.First >= 0 ||
                page.First < 0 == oldest.First < 0 && page.Stamp < oldest.Stamp)) oldest = page;
        }
        if (oldest == null || oldest.First >= 0 && oldest.LastFrame >= frame - 1)
        {
            int next = Pages.Length;
            if (Grow()) oldest = Pages[next];
            else if (oldest == null) return null;
        }
        if (oldest.First >= 0) evict?.Invoke(oldest);
        oldest.Assign(first, end, count);
        oldest.Stamp = ++stamp;
        return oldest;
    }

    internal bool Resident(int first, int end)
    {
        foreach (var page in Pages) if (page.First == first && page.End == end) return page.Ready;
        return false;
    }

    // True when a new page would not evict one that the previous frame drew.
    internal bool Room(int frame)
    {
        if (Pages.Length < MaxPages) return true;
        foreach (var page in Pages)
            if (page.First < 0 || page.Stamp <= passStart && page.LastFrame < frame - 1) return true;
        return false;
    }

    internal void Invalidate()
    {
        foreach (var page in Pages) { page.First = -1; page.Ready = false; }
    }

    internal ref FloorInstance At(FloorPage page, int record) => ref Records[page.Index * PageRecords + record];

    internal bool Write(FloorPage page, int record, in FloorInstance value)
    {
        ref var to = ref At(page, record);
        if (FloorInstance.Same(to, value)) return false;
        to = value;
        Changed(page, record);
        return true;
    }

    internal void Tint(FloorPage page, int record, in Color value)
    {
        ref var to = ref At(page, record);
        if (to.Color.x == value.r && to.Color.y == value.g && to.Color.z == value.b && to.Color.w == value.a) return;
        to.Color = value;
        Changed(page, record);
    }

    private void Changed(FloorPage page, int record)
    {
        dirty[page.Index * Words + (record >> 5)] |= 1u << record;
        touched[page.Index] = (byte)ring.Length;
        changed = true;
        FloorGpuStats.Changed++;
    }

    // Bits are ascending, so ranges need no sort. Close records share a call; a mostly dirty page is one range.
    internal static int Coalesce(ReadOnlySpan<uint> bits, int records, Span<(int First, int Count)> ranges)
    {
        int n = 0, first = -1, last = -1, total = 0;
        for (int word = 0; word < bits.Length; word++)
            for (uint rest = bits[word]; rest != 0; rest &= rest - 1)
            {
                int i = word * 32 + Low(rest);
                total++;
                if (first >= 0 && i - last - 1 > Gap)
                {
                    ranges[n++] = (first, last - first + 1);
                    first = -1;
                }
                if (first < 0) first = i;
                last = i;
            }
        if (first < 0) return 0;
        ranges[n++] = (first, last - first + 1);
        if (total * 2 <= records) return n;
        ranges[0] = (0, records);
        return 1;
    }

    // Index of the lowest set bit, by the de Bruijn sequence.
    private static readonly byte[] position = { 0, 1, 28, 2, 29, 14, 24, 3, 30, 22, 20, 15, 25, 17, 4, 8,
        31, 27, 13, 23, 21, 19, 16, 7, 26, 12, 18, 6, 11, 5, 10, 9 };
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Low(uint bits) => position[unchecked((bits & (0 - bits)) * 0x077CB531u) >> 27];

    internal int Collect(int page, Span<(int First, int Count)> ranges)
    {
        if (touched[page] == 0) return 0;
        touched[page]--;
        var bits = dirty.AsSpan(page * Words, Words);
        for (int i = 0; i < Words && late.Length != 0; i++)
        {
            uint now = bits[i];
            foreach (var missed in late) bits[i] |= missed[page * Words + i];
            late[turn % late.Length][page * Words + i] = now;
        }
        int n = Coalesce(bits, PageRecords, ranges);
        bits.Clear();
        for (int i = 0; i < n; i++)
        {
            FloorGpuStats.InstanceRanges++;
            FloorGpuStats.InstanceBytes += (long)ranges[i].Count * Stride;
        }
        return n;
    }

    internal unsafe void Upload(Material material)
    {
        Span<(int First, int Count)> ranges = stackalloc (int, int)[MaxRanges];
        var data = ring[turn % ring.Length];
        if (!changed && data != null && data.IsValid()) return;
        changed = false;
        ref var next = ref ring[++turn % ring.Length];
        // Each buffer grows on its own turn. All of them at once are up to 19 MB in one frame.
        bool full = next == null || !next.IsValid() || next.count != Records.Length;
        if (full)
        {
            next?.Dispose();
            next = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Records.Length, Stride);
            next.SetData(Records);
        }
        data = next;
        material.SetBuffer("_PotatoData", data);
        // The array overload of SetData inspects the element type through reflection on every call.
        fixed (FloorInstance* first = Records)
        {
            var all = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<FloorInstance>(first, Records.Length, Allocator.None);
            for (int page = 0; page < Pages.Length; page++)
            {
                int n = Collect(page, ranges), start = page * PageRecords;
                for (int i = 0; i < n && !full; i++)
                    data.SetData(all, start + ranges[i].First, start + ranges[i].First, ranges[i].Count);
            }
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < ring.Length; i++)
        {
            ring[i]?.Dispose();
            ring[i] = null;
        }
        foreach (var page in Pages) { page.Batch?.Destroy(); page.Batch = null; }
        Invalidate();
    }
}
