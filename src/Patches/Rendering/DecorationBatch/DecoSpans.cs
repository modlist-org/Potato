using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// An outline that is scaled over the screen has almost no pixels to show, but its quad covers all of them, and charts lay
// many of these on top of each other. A page that would shade many empty pixels draws only the filled blocks of its images.
// Neighbouring blocks share their corners exactly, so no pixel between them is missed or drawn twice.
internal static partial class DecoBatch
{
    internal const int BlockGrid = 32, MostBlocks = 384, MostSpanVertices = 600000;
    // An image with fewer rows in a page rarely lies on itself often enough. One with a lot of rows gets blocks of twice the size.
    private const int FewestRows = 4, ManyVertices = 120000;

    // One bit per block of the texture that shows something. Null when leaving the others out saves too little.
    private static uint[] FilledBlocks(Func<int, bool> empty)
    {
        const int cells = OpaqueCells / BlockGrid;
        var filled = new uint[BlockGrid];
        int count = 0;
        for (int y = 0; y < BlockGrid; y++)
            for (int x = 0; x < BlockGrid; x++)
            {
                bool any = false;
                for (int i = 0; i < cells * cells && !any; i++) any = !empty((y * cells + i / cells) * OpaqueCells + x * cells + i % cells);
                if (!any) continue;
                filled[y] |= 1u << x;
                count++;
            }
        return count != 0 && count <= MostBlocks ? filled : null;
    }

    // The same with blocks of twice the size, 16 lines of 16 bits.
    internal static uint[] Coarse(uint[] filled)
    {
        var result = new uint[BlockGrid / 2];
        for (int y = 0; y < BlockGrid; y++)
            for (int x = 0; x < BlockGrid; x++) if ((filled[y] >> x & 1) != 0) result[y / 2] |= 1u << x / 2;
        return result;
    }

    internal static int Blocks(uint[] filled)
    {
        int count = 0;
        foreach (uint row in filled) for (uint bits = row; bits != 0; bits &= bits - 1) count++;
        return count;
    }

    // Writes the corners of every filled block: the UV in xy, and in zw its place on the edges from the first corner of the
    // record to the second and to the fourth. The arguments are the UVs of these three corners.
    internal static void WriteBlocks(uint[] filled, Vector2 a, Vector2 b, Vector2 d, Vector4[] to, int at)
    {
        float u0 = Math.Min(a.x, Math.Min(b.x, d.x)), u1 = Math.Max(a.x, Math.Max(b.x, d.x));
        float v0 = Math.Min(a.y, Math.Min(b.y, d.y)), v1 = Math.Max(a.y, Math.Max(b.y, d.y));
        bool across = a.x != b.x;
        int grid = filled.Length;
        for (int y = 0; y < grid; y++)
            for (uint bits = filled[y]; bits != 0;)
            {
                int x = Pop(ref bits);
                to[at++] = Corner(x, y);
                to[at++] = Corner(x, y + 1);
                to[at++] = Corner(x + 1, y + 1);
                to[at++] = Corner(x + 1, y);
            }

        Vector4 Corner(int x, int y)
        {
            float u = Mathf.Clamp(x * (1f / grid), u0, u1), v = Mathf.Clamp(y * (1f / grid), v0, v1);
            return across ? new Vector4(u, v, (u - a.x) / (b.x - a.x), (v - a.y) / (d.y - a.y))
                : new Vector4(u, v, (v - a.y) / (b.y - a.y), (u - a.x) / (d.x - a.x));
        }
    }

    private sealed partial class View
    {
        private readonly List<Slots> spanPages = new();
        private int spanVertices;
        private bool lostSpans;

        // Only the camera of the chart shows enough of them.
        private bool SpansWork => ADOBase.controller && ReferenceEquals(Camera, ADOBase.controller.camy.camobj);

        private void SyncSpans()
        {
            foreach (var page in spanPages) if (page.Visible) page.SyncSpans(this);
            if (lostSpans) spanPages.RemoveAll(page => page.SpansLost);
            lostSpans = false;
        }

        private sealed partial class Slots
        {
            // The blocks of every member and the first of them. A member without any counts as one block that is its quad.
            private uint[][] blocks;
            private int[] firstBlock;
            // The blocks that this page uses for those of an image.
            private Dictionary<uint[], uint[]> sources;
            private bool spans, spansLost;
            internal bool SpansLost => spansLost;

            private uint[] BlocksOf(int offset)
            {
                ref var s = ref owner.At(members[offset]);
                return s.CanSwap || !s.Smooth || s.Blend != DecorationBlendMode.None || s.Tile.x != 1 || s.Tile.y != 1 ? null : images[offset]?.Filled;
            }

            private void FindBlocks(View v)
            {
                // Lossy: the corners of a block round differently from those of the whole image.
                if (!Main.Settings.DrawFilledParts || !v.SpansWork) return;
                var found = new uint[members.Length][];
                var starts = new int[members.Length + 1];
                var uses = new Dictionary<uint[], int>();
                for (int i = 0; i < members.Length; i++)
                {
                    if ((found[i] = BlocksOf(i)) == null) continue;
                    uses.TryGetValue(found[i], out int n);
                    uses[found[i]] = n + 1;
                }
                var parts = new Dictionary<uint[], uint[]>();
                foreach (var pair in uses)
                    if (pair.Value >= FewestRows) parts[pair.Key] = Blocks(pair.Key) * 4 * pair.Value > ManyVertices ? Coarse(pair.Key) : pair.Key;
                if (parts.Count == 0) return;
                for (int i = 0; i < members.Length; i++)
                {
                    if (found[i] != null) parts.TryGetValue(found[i], out found[i]);
                    starts[i + 1] = starts[i] + (found[i] == null ? 1 : Blocks(found[i]));
                }
                int size = starts[members.Length] * 4;
                if (v.spanVertices + size > MostSpanVertices) return;
                (blocks, firstBlock, sources) = (found, starts, parts);
            }

            // Only a page that was created counts.
            internal void KeepSpans(View v)
            {
                if (blocks == null) return;
                v.spanVertices += firstBlock[members.Length] * 4;
                v.spanPages.Add(this);
            }

            private void WriteSpan(int offset, Vector4[] to, int at)
            {
                int i = offset * 4;
                if (images[offset] == null) return;
                if (blocks[offset] is { } filled)
                {
                    WriteBlocks(filled, uv[i], uv[i + 1], uv[i + 3], to, at);
                    return;
                }
                for (int k = 0; k < 4; k++) to[at + k] = new Vector4(uv[i + k].x, uv[i + k].y, k is 1 or 2 ? 1 : 0, k is 2 or 3 ? 1 : 0);
            }

            // The image of a member changed, mostly to the same one without its border.
            private void UpdateSpan(int offset)
            {
                if (blocks == null) return;
                uint[] filled = null;
                if (BlocksOf(offset) is { } image) sources.TryGetValue(image, out filled);
                if (blocks[offset] != null && !ReferenceEquals(blocks[offset], filled))
                {
                    // SyncSpans goes back to the quads.
                    spansLost = true;
                    return;
                }
                int count = (firstBlock[offset + 1] - firstBlock[offset]) * 4;
                var data = new Vector4[count];
                WriteSpan(offset, data, 0);
                mesh.SetVertexBufferData(data, 0, (members.Length + firstBlock[offset]) * 4, count, 1, Flags);
            }

            // The indices of a draw.
            private void Range(int i, in Run run, Bounds bounds)
            {
                if (!spans || run.Blend != DecorationBlendMode.None) { Submesh(i, run, bounds); return; }
                DecoGpuStats.Submeshes++;
                int start = firstBlock[run.Start], count = firstBlock[run.End] - start;
                mesh.SetSubMesh(i, new SubMeshDescriptor((members.Length + start) * 6 + 3, count * 6)
                {
                    firstVertex = (members.Length + start) * 4, vertexCount = count * 4, bounds = bounds
                }, Flags);
            }

            // The empty pixels that the blocks leave out, against the vertices that they add.
            private bool SpansPay(View v)
            {
                if (spansLost || !v.planar || !v.Camera.orthographic) return false;
                float up = v.Camera.orthographicSize, across = up * v.Camera.aspect;
                float perUnit = v.Camera.pixelHeight / (2 * up);
                Vector2 eye = v.Camera.transform.position;
                float saved = 0;
                int added = 0;
                for (int word = 0; word < page.Words; word++)
                {
                    uint bits = page.ActiveWord(word);
                    while (bits != 0)
                    {
                        int offset = word * 32 + Pop(ref bits), count = firstBlock[offset + 1] - firstBlock[offset];
                        added += count;
                        if (blocks[offset] == null) continue;
                        ref var r = ref page.Records[offset];
                        // The camera may be turned, so take a circle around the screen.
                        float reach = Mathf.Sqrt(up * up + across * across);
                        float w = Math.Min(Math.Max(Math.Max(r.A.x, r.B.x), Math.Max(r.C.x, r.D.x)), eye.x + reach) - Math.Max(Math.Min(Math.Min(r.A.x, r.B.x), Math.Min(r.C.x, r.D.x)), eye.x - reach);
                        float h = Math.Min(Math.Max(Math.Max(r.A.y, r.B.y), Math.Max(r.C.y, r.D.y)), eye.y + reach) - Math.Max(Math.Min(Math.Min(r.A.y, r.B.y), Math.Min(r.C.y, r.D.y)), eye.y - reach);
                        if (!(w > 0) || !(h > 0)) continue;
                        float quad = Math.Abs((r.B.x - r.A.x) * (r.D.y - r.A.y) - (r.B.y - r.A.y) * (r.D.x - r.A.x));
                        int i = offset * 4;
                        float part = Math.Abs((uv[i + 2].x - uv[i].x) * (uv[i + 2].y - uv[i].y)) * (blocks[offset].Length * blocks[offset].Length);
                        saved += Math.Min(Math.Min(quad, w * h), 4 * up * across) * Math.Max(0, 1 - count / part);
                    }
                }
                saved *= perUnit * perUnit;
                if (spans) saved *= 2;
                return saved > 2e6f && saved > added * 100f;
            }

            internal void SyncSpans(View v)
            {
                bool next = SpansPay(v);
                if (next == spans && !spansLost) return;
                if (spansLost)
                {
                    blocks = null;
                    v.lostSpans = true;
                }
                if (next == spans) return;
                spans = next;
                int count = Math.Min(page.RunCount, submitted);
                for (int i = 0; i < count; i++) if (page.Runs[i].Blend == DecorationBlendMode.None) Clear(i);
                for (int i = 0; i < count; i++) if (page.Runs[i].Blend == DecorationBlendMode.None) Range(i, page.Runs[i], extent);
            }
        }
    }
}
