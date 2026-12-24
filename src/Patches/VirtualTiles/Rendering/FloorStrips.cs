using System;
using System.Collections.Generic;
using UnityEngine;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

// A burst shows most floors for one frame, so a page for them never pays off. Strips hold only the floors that are
// on screen, in the same painter order and with the page shader. They need no renderer or property block per floor.
internal sealed partial class VirtualDrawBuffers
{
    private sealed class Strip
    {
        internal readonly Chunk Chunk = new();
        internal readonly List<Material> Materials = new(4);
        internal Template[] Shapes = new Template[256];
        internal FloorPage.Run[] Runs = new FloorPage.Run[4], Next = new FloorPage.Run[4];
        internal int Start, Count, RunCount, NextCount, Vertices;
        internal Bounds Bounds;
    }

    private struct Part
    {
        internal Template Mesh;
        internal FloorPage.Run Paint;
        internal Vector3 Center, Extent;
        internal FloorInstance Record;
    }

    private Part[] loose = Array.Empty<Part>();
    // Painter order in the high half, as in the submission keys. The low half is the index in loose.
    private long[] looseKeys = Array.Empty<long>();
    private int[] walls = Array.Empty<int>();
    private FloorInstance[] woven = Array.Empty<FloorInstance>();
    private readonly List<Strip> strips = new();
    private int parts, uploaded, stripTurn;
    private Material stripMaterial;
    private readonly GraphicsBuffer[] stripRing = new GraphicsBuffer[FloorInstances.Buffers];

    internal bool AppendPart(Template mesh, in FloorPage.Run paint, in FloorInstance record, int order, bool light, Vector3 center, Vector3 extent)
    {
        int n = mesh.Vertices.Length, m = mesh.Indices.Length;
        if (!mesh.Valid || n == 0 || m == 0 || n > ChunkVertices || m > ChunkIndices ||
            !FullDetail && (vertexCount + n > VirtualRenderLimits.Vertices || indexCount + m > VirtualRenderLimits.Indices)) return false;
        if (parts == loose.Length) GrowParts(parts * 2);
        ref var part = ref loose[parts];
        part.Mesh = mesh;
        part.Paint = paint;
        part.Record = record;
        part.Center = center;
        part.Extent = extent;
        // Unity draws a light under the body that shares its order. Below full detail, Flush raises the light by one.
        looseKeys[parts] = SortKey(order) | (light != FullDetail ? 1L << 31 : 0) | (uint)parts;
        parts++;
        vertexCount += n;
        indexCount += m;
        return true;
    }

    private void GrowParts(int size)
    {
        Array.Resize(ref loose, size);
        Array.Resize(ref looseKeys, size);
        Array.Resize(ref woven, size);
    }

    internal void PrepareStrips()
    {
        if (loose.Length == 0) GrowParts(1024);
        if (strips.Count == 0)
        {
            strips.Add(new Strip());
            strips[0].Chunk.PrepareBack();
        }
        if (!stripMaterial) stripMaterial = new Material(InstanceMaterial) { hideFlags = HideFlags.HideAndDontSave };
        if (stripRing[0] is { } data && data.IsValid() && data.count == woven.Length) return;
        for (int i = 0; i < stripRing.Length; i++)
        {
            stripRing[i]?.Dispose();
            stripRing[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, woven.Length, FloorInstances.Stride);
        }
        stripMaterial.SetBuffer("_PotatoData", stripRing[0]);
        uploaded = 0;
    }

    // Call after every other submission. Each of those is a wall: a strip has one sorting order and cannot cross it.
    internal void Weave(Texture light, Texture clear, int layer, int sorting)
    {
        if (parts == 0) return;
        PrepareStrips();
        if (SortParts()) UploadParts();
        int used = 0, wall = 0, others = queued;
        for (int start = 0; start < parts; used++)
        {
            if (used == strips.Count) strips.Add(new Strip());
            var strip = strips[used];
            int end = Cut(strip, start, others, ref wall);
            Reserve();
            var state = new State { Layer = layer, SortingLayer = sorting, SpriteMaterial = stripMaterial,
                Order = (int)(looseKeys[start] >> 32) };
            Draw(strip, start, end, state, light, clear);
            items[queued].Cached = strip.Chunk;
            items[queued].State = state;
            incoming[queued] = ((long)state.Order << 32) | (uint)queued;
            queued++;
            start = end;
        }
        FloorGpuStats.Submeshes += used;
    }

    // True when the GPU copy is out of date.
    private bool SortParts()
    {
        bool ordered = true;
        for (int i = 1; ordered && i < parts; i++) ordered = looseKeys[i - 1] < looseKeys[i];
        if (!ordered) Array.Sort(looseKeys, 0, parts);
        if (walls.Length < queued) walls = new int[items.Length];
        for (int i = 0; i < queued; i++) walls[i] = (int)(incoming[i] >> 32);
        Array.Sort(walls, 0, queued);
        bool changed = parts > uploaded;
        for (int i = 0; i < parts; i++)
        {
            ref var record = ref loose[(int)(looseKeys[i] & IndexMask)].Record;
            if (FloorInstance.Same(woven[i], record)) continue;
            woven[i] = record;
            changed = true;
        }
        return changed;
    }

    private void UploadParts()
    {
        // Writing a buffer that a queued frame still draws from makes the OpenGL driver wait.
        var data = stripRing[stripTurn = (stripTurn + 1) % stripRing.Length];
        data.SetData(woven, 0, 0, parts);
        stripMaterial.SetBuffer("_PotatoData", data);
        uploaded = parts;
        FloorGpuStats.InstanceRanges++;
        FloorGpuStats.InstanceBytes += (long)parts * FloorInstances.Stride;
    }

    // Consecutive parts without a wall between them, and their texture runs.
    private int Cut(Strip strip, int start, int others, ref int wall)
    {
        int low = (int)(looseKeys[start] >> 32), n = 0, m = 0, i = start;
        while (wall < others && walls[wall] <= low) wall++;
        strip.NextCount = 0;
        Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
        for (; i < parts; i++)
        {
            if (wall < others && walls[wall] <= (int)(looseKeys[i] >> 32)) break;
            ref var part = ref loose[(int)(looseKeys[i] & IndexMask)];
            if (n + part.Mesh.Vertices.Length > ChunkVertices || m + part.Mesh.Indices.Length > ChunkIndices) break;
            // A light reads only its own texture, which every run binds.
            if (part.Paint.Main is not null && (strip.NextCount == 0 || !strip.Next[strip.NextCount - 1].Join(part.Paint)))
            {
                if (strip.NextCount == strip.Next.Length) Array.Resize(ref strip.Next, strip.NextCount * 2);
                if (strip.NextCount > 0) strip.Next[strip.NextCount - 1].End = m;
                ref var run = ref strip.Next[strip.NextCount];
                run = part.Paint;
                run.Start = strip.NextCount++ == 0 ? 0 : m;
            }
            n += part.Mesh.Vertices.Length;
            m += part.Mesh.Indices.Length;
            min = Vector3.Min(min, part.Center - part.Extent);
            max = Vector3.Max(max, part.Center + part.Extent);
        }
        if (strip.NextCount == 0) strip.Next[strip.NextCount++] = default;
        strip.Next[strip.NextCount - 1].End = m;
        strip.Vertices = n;
        // Cover float rounding of the shader's own transform.
        var pad = Vector3.one * (.01f + 1e-6f * (Math.Abs(min.x) + Math.Abs(min.y) + Math.Abs(max.x) + Math.Abs(max.y)));
        strip.Bounds.SetMinMax(min - pad, max + pad);
        return i;
    }

    // Floors keep their shapes, so an unchanged sequence needs no new mesh. True when it changed.
    private bool Gather(Strip strip, int start, int end)
    {
        int count = end - start;
        bool same = strip.Start == start && strip.Count == count;
        for (int i = 0; same && i < count; i++)
            same = ReferenceEquals(strip.Shapes[i], loose[(int)(looseKeys[start + i] & IndexMask)].Mesh);
        if (same) return false;
        if (strip.Shapes.Length < count) strip.Shapes = new Template[Math.Max(count, strip.Shapes.Length * 2)];
        else if (strip.Count > count) Array.Clear(strip.Shapes, count, strip.Count - count);
        for (int i = 0; i < count; i++)
            AddShape(strip.Shapes[i] = loose[(int)(looseKeys[start + i] & IndexMask)].Mesh, start + i);
        strip.Start = start;
        strip.Count = count;
        return true;
    }

    private void Draw(Strip strip, int start, int end, in State state, Texture light, Texture clear)
    {
        var chunk = strip.Chunk;
        bool rebuilt = Gather(strip, start, end);
        if (rebuilt) UploadShapes(chunk.Writable());
        if (!chunk.Bound || chunk.State.Layer != state.Layer) chunk.Owner.layer = state.Layer;
        if (!chunk.Bound || chunk.State.SortingLayer != state.SortingLayer) chunk.Renderer.sortingLayerID = state.SortingLayer;
        chunk.State = state;
        chunk.Bound = true;
        chunk.Renderer.localBounds = strip.Bounds;

        bool repaint = strip.RunCount != strip.NextCount, recut = repaint || rebuilt;
        for (int i = 0; i < strip.NextCount && !repaint; i++)
        {
            ref var a = ref strip.Runs[i];
            ref var b = ref strip.Next[i];
            repaint = !a.SameTextures(b);
            recut |= a.Start != b.Start || a.End != b.End;
        }
        (strip.Runs, strip.Next) = (strip.Next, strip.Runs);
        strip.RunCount = strip.NextCount;
        if (recut || repaint) SetRuns(chunk.Mesh, strip.Runs, strip.RunCount, strip.Vertices, strip.Bounds);
        if (!repaint) return;
        if (strip.Materials.Count != strip.RunCount)
        {
            strip.Materials.Clear();
            for (int i = 0; i < strip.RunCount; i++) strip.Materials.Add(stripMaterial);
            chunk.Renderer.SetSharedMaterials(strip.Materials);
        }
        for (int i = 0; i < strip.RunCount; i++)
        {
            Bind(strip.Runs[i], light, clear);
            chunk.Renderer.SetPropertyBlock(block, i);
        }
        FloorGpuStats.PropertyBlocks += strip.RunCount;
    }

    private void DisposeStrips()
    {
        if (strips != null) foreach (var strip in strips) strip.Chunk.Destroy();
        strips?.Clear();
        for (int i = 0; i < stripRing.Length; i++)
        {
            stripRing[i]?.Dispose();
            stripRing[i] = null;
        }
        if (stripMaterial) UnityEngine.Object.Destroy(stripMaterial);
    }
}
