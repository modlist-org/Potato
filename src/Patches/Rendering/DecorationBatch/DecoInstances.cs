using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Potato;

// World corners in xyz and tint in w (a, r, g, b). DecoQuad.glsl reads the same layout.
[StructLayout(LayoutKind.Sequential)]
internal struct DecoInstance
{
    internal const int Size = 64;
    internal Vector4 A, B, C, D;
}

internal static partial class DecoBatch
{
    private static Shader legacyProgram, modernProgram;
    // By DecorationBlendMode. Null where blended and masked rows must stay native.
    private static Shader[] blendPrograms;
    private static bool programChecked;

    private static bool ProgramReady()
    {
        if (programChecked) return modernProgram;
        programChecked = true;
        if (SystemInfo.maxComputeBufferInputsVertex < 1) return false;
        if (GpuPrograms.Load(DecoQuadProgram.Bundle, GpuPrograms.DecoDraws, "decolegacy", "decomodern") is not { } shaders) return false;
        legacyProgram = shaders[0];
        modernProgram = shaders[1];
        blendPrograms = GpuPrograms.Load(DecoQuadProgram.Bundle, GpuPrograms.BlendDraws,
            "decolegacy", "decoblend1", "decoblend2", "decoblend3", "decoblend4", "decoblend5", "decoblend6");
        PrepareOcclusion();
        return modernProgram;
    }

    // One depth page with a permanent record per member. Only managed state lives
    // here, so upload ranges and submeshes can be checked without a graphics device.
    internal sealed class DecoPage
    {
        internal struct Range { internal int Start, End; }

        internal struct Ranges
        {
            internal Range[] Items;
            internal int Count;

            // Offsets arrive in ascending order. Close edits share one driver call.
            internal void Add(int offset, int gap) => Add(offset, offset + 1, gap);

            internal void Add(int start, int end, int gap)
            {
                if (Count != 0 && start - Items[Count - 1].End <= gap)
                {
                    if (end > Items[Count - 1].End) Items[Count - 1].End = end;
                    return;
                }
                if (Count == Items.Length) Array.Resize(ref Items, Count * 2);
                Items[Count++] = new Range { Start = start, End = end };
            }
        }

        private struct Box
        {
            internal float X0, Y0, Z0, X1, Y1, Z1;
            internal static readonly Box Empty = new() {
                X0 = float.PositiveInfinity, Y0 = float.PositiveInfinity, Z0 = float.PositiveInfinity,
                X1 = float.NegativeInfinity, Y1 = float.NegativeInfinity, Z1 = float.NegativeInfinity };

            internal void Add(in Box b)
            {
                if (b.X0 < X0) X0 = b.X0;
                if (b.Y0 < Y0) Y0 = b.Y0;
                if (b.Z0 < Z0) Z0 = b.Z0;
                if (b.X1 > X1) X1 = b.X1;
                if (b.Y1 > Y1) Y1 = b.Y1;
                if (b.Z1 > Z1) Z1 = b.Z1;
            }

            // True when replacing one block's box can move an edge of the union inward.
            internal bool Shrinks(in Box old, in Box next) =>
                old.X0 == X0 && next.X0 > X0 || old.Y0 == Y0 && next.Y0 > Y0 || old.Z0 == Z0 && next.Z0 > Z0 ||
                old.X1 == X1 && next.X1 < X1 || old.Y1 == Y1 && next.Y1 < Y1 || old.Z1 == Z1 && next.Z1 < Z1;
        }

        private const int RecordGap = 16, OpacityGap = 64;
        private const int BlockShift = 8;
        // Empty blocks inside a run cost vertices, and leaving them out costs one more draw.
        internal const int Skip = 1024;
        internal const byte RangeChanged = 1, KeyChanged = 2;
        internal readonly DecoInstance[] Records;
        internal readonly float[] Opacity;
        // The texture of each member, as a position in the table of the draw that holds it.
        internal readonly float[] Index;
        internal Range IndexRange;
        internal Ranges RecordRanges, OpacityRanges;
        internal Run[] Runs, previous, compiled;
        internal byte[] Changes;
        internal int RunCount, Active;
        private readonly uint[] active, changed, moved;
        private readonly int[] runOf, blocks;
        private readonly Box[] boxes;
        private Box box = Box.Empty;
        private int[] members;
        // The keys bound to each draw. Unused entries stay bound, so their return costs nothing.
        private Run[][] tables;
        private readonly int spare;
        private int compiledCount;
        private bool layout;

        internal DecoPage(int count, int maxRuns, bool modern)
        {
            Records = new DecoInstance[count];
            if (modern) Opacity = new float[count];
            Index = new float[count];
            int words = (count + 31) >> 5;
            active = new uint[words];
            changed = new uint[words];
            moved = new uint[(words + 31) >> 5];
            boxes = new Box[words];
            for (int i = 0; i < words; i++) boxes[i] = Box.Empty;
            runOf = new int[count];
            blocks = new int[(count + (1 << BlockShift) - 1) >> BlockShift];
            RecordRanges.Items = new Range[count / (RecordGap + 2) + 1];
            OpacityRanges.Items = new Range[count / (OpacityGap + 2) + 1];
            maxRuns = Math.Max(1, maxRuns);
            spare = count / Skip;
            Runs = new Run[maxRuns + spare];
            previous = new Run[maxRuns + spare];
            compiled = new Run[maxRuns];
            members = new int[maxRuns];
            Changes = new byte[maxRuns + spare];
            tables = new Run[maxRuns + spare][];
        }

        // Call for every member in order. A member that can swap images keeps its own
        // run, so a swap replaces one key and never recompiles the page.
        internal void Compile(int offset, in Run key, bool isolated)
        {
            if (offset == 0) compiledCount = 0;
            int last = compiledCount - 1;
            if (last < 0 || isolated || compiled[last].Isolated || !compiled[last].Matches(key))
            {
                if (++last == compiled.Length)
                {
                    int size = last * 2;
                    Array.Resize(ref compiled, size);
                    Array.Resize(ref members, size);
                    Array.Resize(ref Runs, size + spare);
                    Array.Resize(ref previous, size + spare);
                    Array.Resize(ref Changes, size + spare);
                    Array.Resize(ref tables, size + spare);
                }
                compiledCount++;
                compiled[last] = key;
                compiled[last].Isolated = isolated;
                compiled[last].Start = offset;
                members[last] = 0;
            }
            // Members of one run and block always share an index, which Tag relies on.
            else if ((offset & ((1 << BlockShift) - 1)) != 0 && Index[offset] != Index[offset - 1])
                Tag(offset, offset + 1, Index[offset - 1]);
            compiled[last].End = offset + 1;
            runOf[offset] = last;
            if ((active[offset >> 5] & (1u << (offset & 31))) != 0) members[last]++;
            layout = true;
        }

        // False requires a new Compile pass.
        internal bool Rekey(int offset, in Run key)
        {
            ref var run = ref compiled[runOf[offset]];
            if (run.Matches(key)) return true;
            if (!run.Isolated) return false;
            int start = run.Start, end = run.End;
            run = key;
            run.Isolated = true;
            run.Start = start;
            run.End = end;
            layout = true;
            return true;
        }

        internal void Set(int offset, bool value)
        {
            uint bit = 1u << (offset & 31);
            ref uint word = ref active[offset >> 5];
            Change(offset);
            if ((word & bit) != 0 == value) return;
            word ^= bit;
            int step = value ? 1 : -1;
            Active += step;
            ref int run = ref members[runOf[offset]];
            ref int block = ref blocks[offset >> BlockShift];
            run += step;
            block += step;
            // Only an occupancy edge can change what is submitted.
            int edge = value ? 1 : 0;
            layout |= run == edge || block == edge;
            Move(offset);
        }

        internal void Change(int offset) => changed[offset >> 5] |= 1u << (offset & 31);

        private void Move(int offset) => moved[offset >> 10] |= 1u << ((offset >> 5) & 31);

        internal int Words => changed.Length;

        internal uint Take(int word)
        {
            uint bits = changed[word];
            changed[word] = 0;
            return bits;
        }

        internal bool IsActive(int offset) => (active[offset >> 5] & (1u << (offset & 31))) != 0;

        internal void Write(int offset, in Quad q, in Color tint, float opacity) =>
            Write(offset, q.A, q.B, q.C, q.D, tint, opacity);

        internal void Write(int offset, in Vector3 a, in Vector3 b, in Vector3 c, in Vector3 d, in Color tint, float opacity)
        {
            ref var r = ref Records[offset];
            bool pose = r.A.x != a.x || r.A.y != a.y || r.A.z != a.z || r.B.x != b.x || r.B.y != b.y || r.B.z != b.z ||
                r.C.x != c.x || r.C.y != c.y || r.C.z != c.z || r.D.x != d.x || r.D.y != d.y || r.D.z != d.z;
            if (pose)
            {
                r.A.x = a.x; r.A.y = a.y; r.A.z = a.z;
                r.B.x = b.x; r.B.y = b.y; r.B.z = b.z;
                r.C.x = c.x; r.C.y = c.y; r.C.z = c.z;
                r.D.x = d.x; r.D.y = d.y; r.D.z = d.z;
                Move(offset);
            }
            if (pose || r.A.w != tint.a || r.B.w != tint.r || r.C.w != tint.g || r.D.w != tint.b)
            {
                r.A.w = tint.a; r.B.w = tint.r; r.C.w = tint.g; r.D.w = tint.b;
                RecordRanges.Add(offset, RecordGap);
            }
            if (Opacity == null || Opacity[offset] == opacity) return;
            Opacity[offset] = opacity;
            OpacityRanges.Add(offset, OpacityGap);
        }

        // Runs on worker threads, one member per call. Shares no state between members, so the caller
        // reports the edit. A new depth would move the page bounds and is left to Write.
        internal Hit Rewrite(int offset, in Vector3 a, in Vector3 b, in Vector3 c, in Vector3 d, in Color tint, float opacity)
        {
            ref var r = ref Records[offset];
            if (r.A.z != a.z || r.B.z != b.z || r.C.z != c.z || r.D.z != d.z) return Hit.Moved;
            if (r.A.x == a.x && r.A.y == a.y && r.B.x == b.x && r.B.y == b.y && r.C.x == c.x && r.C.y == c.y &&
                r.D.x == d.x && r.D.y == d.y && r.A.w == tint.a && r.B.w == tint.r && r.C.w == tint.g && r.D.w == tint.b &&
                (Opacity == null || Opacity[offset] == opacity)) return Hit.Same;
            r.A.x = a.x; r.A.y = a.y; r.A.w = tint.a;
            r.B.x = b.x; r.B.y = b.y; r.B.w = tint.r;
            r.C.x = c.x; r.C.y = c.y; r.C.w = tint.g;
            r.D.x = d.x; r.D.y = d.y; r.D.w = tint.b;
            if (Opacity != null) Opacity[offset] = opacity;
            return Hit.Written;
        }

        // Rewrite leaves the cached boxes behind. Scan every one again.
        internal void MoveAll()
        {
            for (int i = 0; i < boxes.Length; i++) moved[i >> 5] |= 1u << (i & 31);
        }

        // Four equal, finite corners cover no pixels.
        internal void Hide(int offset)
        {
            ref var r = ref Records[offset];
            if (r.A.x == r.B.x && r.A.y == r.B.y && r.A.z == r.B.z && r.A.x == r.C.x && r.A.y == r.C.y && r.A.z == r.C.z &&
                r.A.x == r.D.x && r.A.y == r.D.y && r.A.z == r.D.z) return;
            r.B.x = r.C.x = r.D.x = r.A.x;
            r.B.y = r.C.y = r.D.y = r.A.y;
            r.B.z = r.C.z = r.D.z = r.A.z;
            RecordRanges.Add(offset, RecordGap);
        }

        internal void Uploaded() => RecordRanges.Count = OpacityRanges.Count = 0;

        // The same bounds as a dense vertex scan. Only blocks with an edit are read
        // again, unless one of them held an outer edge of the page.
        internal Bounds Bounds()
        {
            bool scan = false;
            for (int i = 0; i < moved.Length; i++)
            {
                uint bits = moved[i];
                moved[i] = 0;
                while (bits != 0)
                {
                    int word = i * 32 + Pop(ref bits);
                    // Locals stay in registers, unlike the fields of a box.
                    float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
                    uint live = active[word];
                    while (live != 0)
                    {
                        ref var r = ref Records[word * 32 + Pop(ref live)];
                        float a = r.A.x, b = r.B.x, c = r.C.x, d = r.D.x;
                        if (a < x0) x0 = a; if (a > x1) x1 = a;
                        if (b < x0) x0 = b; if (b > x1) x1 = b;
                        if (c < x0) x0 = c; if (c > x1) x1 = c;
                        if (d < x0) x0 = d; if (d > x1) x1 = d;
                        a = r.A.y; b = r.B.y; c = r.C.y; d = r.D.y;
                        if (a < y0) y0 = a; if (a > y1) y1 = a;
                        if (b < y0) y0 = b; if (b > y1) y1 = b;
                        if (c < y0) y0 = c; if (c > y1) y1 = c;
                        if (d < y0) y0 = d; if (d > y1) y1 = d;
                        a = r.A.z; b = r.B.z; c = r.C.z; d = r.D.z;
                        if (a < z0) z0 = a; if (a > z1) z1 = a;
                        if (b < z0) z0 = b; if (b > z1) z1 = b;
                        if (c < z0) z0 = c; if (c > z1) z1 = c;
                        if (d < z0) z0 = d; if (d > z1) z1 = d;
                    }
                    var next = new Box { X0 = x0, Y0 = y0, Z0 = z0, X1 = x1, Y1 = y1, Z1 = z1 };
                    scan |= box.Shrinks(boxes[word], next);
                    boxes[word] = next;
                    box.Add(next);
                }
            }
            if (scan)
            {
                box = Box.Empty;
                for (int i = 0; i < boxes.Length; i++) box.Add(boxes[i]);
            }
            var min = new Vector3(box.X0, box.Y0, box.Z0);
            var max = new Vector3(box.X1, box.Y1, box.Z1);
            return new Bounds((min + max) * .5f, max - min + Vector3.one * .002f);
        }

        // One value covers start to end, which lie in one compiled run and one block.
        private void Tag(int start, int end, float index)
        {
            if (Index[start] == index) return;
            for (int i = start; i < end; i++) Index[i] = index;
            if (IndexRange.End == 0) { IndexRange = new Range { Start = start, End = end }; return; }
            if (start < IndexRange.Start) IndexRange.Start = start;
            if (end > IndexRange.End) IndexRange.End = end;
        }

        // The table position of a key in one draw, or -1 when every position is in use.
        private int Bind(int draw, in Run key, ref int used)
        {
            var keys = tables[draw];
            int free = -1;
            for (int i = 0; i < keys.Length; i++)
            {
                bool bound = keys[i].End != 0;
                if (bound && keys[i].Matches(key)) { used |= 1 << i; return i; }
                if ((used & (1 << i)) == 0 && (free < 0 || !bound && keys[free].End != 0)) free = i;
            }
            if (free < 0) return -1;
            used |= 1 << free;
            keys[free] = key;
            Changes[draw] |= KeyChanged;
            return free;
        }

        // Join up to Run.Textures keys in one draw, also across short gaps: every record
        // between visible members covers no pixels. Draws cover whole blocks, so a member that
        // appears seldom moves an edge. Empty end blocks and long gaps are not submitted.
        internal bool Layout()
        {
            if (!layout) return false;
            layout = false;
            var old = Runs;
            int before = RunCount, n = 0, used = 0;
            Runs = previous;
            previous = old;
            for (int i = 0; i < compiledCount; i++)
            {
                if (members[i] == 0) continue;
                ref var run = ref compiled[i];
                for (int block = run.Start >> BlockShift, last = (run.End - 1) >> BlockShift; block <= last; block++)
                {
                    if (blocks[block] == 0) continue;
                    int from = block << BlockShift, to = Math.Min(Records.Length, from + (1 << BlockShift));
                    int start = Math.Max(run.Start, from), index = -1;
                    if (n != 0 && from - Runs[n - 1].End < Skip && Runs[n - 1].SameProgram(run))
                        index = Bind(n - 1, run, ref used);
                    if (index < 0)
                    {
                        // Two draws can meet inside one block.
                        if (n != 0 && Runs[n - 1].End > start) Runs[n - 1].End = start;
                        Runs[n] = run;
                        Runs[n].Keys = tables[n] ??= new Run[Run.Textures];
                        Runs[n].Start = n == 0 ? from : Math.Max(from, Runs[n - 1].End);
                        Changes[n] = 0;
                        used = 0;
                        index = Bind(n++, run, ref used);
                    }
                    Runs[n - 1].End = to;
                    Tag(start, Math.Min(run.End, to), index);
                }
            }
            RunCount = n;
            for (int i = 0; i < n; i++)
            {
                if (i >= before) Changes[i] = RangeChanged | KeyChanged;
                else
                {
                    if (old[i].Start != Runs[i].Start || old[i].End != Runs[i].End) Changes[i] |= RangeChanged;
                    if (!old[i].SameProgram(Runs[i])) Changes[i] |= KeyChanged;
                }
            }
            return true;
        }
    }
}
