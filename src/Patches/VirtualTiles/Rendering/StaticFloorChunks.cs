using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Property = Potato.ShaderPropertyIds;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

internal sealed partial class VirtualDrawBuffers
{
    private const int PageLimit = VirtualRenderLimits.Bodies / BoundsHierarchy.LeafSize;
    private readonly Page[] cache = new Page[PageLimit * 2], pages = new Page[PageLimit];
    private int pageCount, stamp, passStart;
    private static Vector4[] packedEdge, packedLocal;
    private Material packed;
    private static Shader program;
    private static bool unavailable;
    private bool checkedProgram;

    internal bool CanPack()
    {
        if (packed) return true;
        if (checkedProgram) return false;
        checkedProgram = true;
        packed = Load(ref program, ref unavailable, FloorChunkProgram.Bundle, "floorchunk");
        if (!packed) return false;
        packedEdge ??= new Vector4[ChunkVertices];
        packedLocal ??= new Vector4[ChunkVertices];
        return true;
    }

    private Material Load(ref Shader shader, ref bool failed, string source, string name)
    {
        if (failed || body.shader != Shader.Find("ADOFAI/FloorMesh") || body.IsKeywordEnabled("PIXELSNAP_ON")) return null;
        if (!shader)
        {
            shader = GpuPrograms.Load(source, GpuPrograms.FloorDraws, name)?[0];
            failed = !shader;
            if (failed) return null;
        }
        var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        material.CopyPropertiesFromMaterial(body);
        return material;
    }

    private static Shader instanceProgram;
    private static bool instanceUnavailable;
    private bool checkedInstances;
    internal Material InstanceMaterial { get; private set; }

    internal unsafe bool CanInstance()
    {
        if (InstanceMaterial) return true;
        if (checkedInstances) return false;
        checkedInstances = true;
        if (SystemInfo.maxComputeBufferInputsVertex <= 0) return false;
        InstanceMaterial = Load(ref instanceProgram, ref instanceUnavailable, FloorInstanceProgram.Bundle, "floorinstance");
        if (!InstanceMaterial) return false;
        if (!shapes.IsCreated)
        {
            shapes = new NativeArray<ulong>(ChunkVertices * ShapeWords, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            shapePtr = (ulong*)NativeArrayUnsafeUtility.GetUnsafePtr(shapes);
        }
        return true;
    }

    private unsafe void DisposeShapes()
    {
        if (shapes.IsCreated) shapes.Dispose();
        shapePtr = null;
    }

    private const MeshUpdateFlags Quiet = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;

    internal void Warm(FloorPage page) => (page.Batch ??= new Chunk()).PrepareBack();

    // Bring a page's mesh, submeshes and bounds up to date. Its records upload separately.
    internal void Prepare(FloorPage page, Template light, Texture lightTexture, Texture clear, int layer, int sorting)
    {
        var chunk = page.Batch ??= new Chunk();
        var state = new State { Layer = layer, SortingLayer = sorting, Order = page.Low, SpriteMaterial = InstanceMaterial };
        if (page.MeshDirty)
        {
            Build(page, light, chunk.Writable());
            page.TakeReshaped(out _, out _);
            page.MeshDirty = page.Reindexed = false;
            page.RunsDirty = true;
        }
        else if (page.TakeReshaped(out int low, out int high)) Reshape(page, light, chunk.Mesh, low, high);
        if (!chunk.Bound || !chunk.State.SamePaint(state))
        {
            chunk.Owner.layer = layer;
            chunk.Renderer.sortingLayerID = sorting;
        }
        chunk.State = state;
        chunk.Bound = true;
        if (page.RunsDirty)
        {
            SetRuns(chunk.Mesh, page);
            if (page.Materials.Count != page.RunCount || !ReferenceEquals(page.Materials[0], InstanceMaterial))
            {
                page.Materials.Clear();
                for (int i = 0; i < page.RunCount; i++) page.Materials.Add(InstanceMaterial);
                chunk.Renderer.SetSharedMaterials(page.Materials);
            }
            for (int i = 0; i < page.RunCount; i++)
            {
                ref var run = ref page.Runs[i];
                Bind(run, lightTexture, clear);
                chunk.Renderer.SetPropertyBlock(block, i);
            }
            FloorGpuStats.PropertyBlocks += page.RunCount;
            page.RunsDirty = false;
            page.BoundsMoved = true;
        }
        if (!page.BoundsMoved) return;
        // An explicit local bound overrides the mesh and submesh bounds.
        chunk.Renderer.localBounds = page.Bounds;
        page.BoundsMoved = false;
    }

    private void Bind(in FloorPage.Run run, Texture light, Texture clear)
    {
        block.Clear();
        block.SetTexture(Property.MainTex, run.Main ?? clear);
        block.SetTexture(Property.TileTex, run.Tile ?? clear);
        block.SetTexture(Property.PerlinTex, run.Perlin ?? clear);
        block.SetTexture(Property.IconTex, run.Icon ?? clear);
        block.SetTexture(Property.IconOutlineTex, run.Outline ?? clear);
        block.SetTexture("_LightTex", light ? light : clear);
        block.SetFloat(Property.TextureRatio, run.Tile is null ? 1 : (float)run.Tile.width / run.Tile.height);
    }

    internal static void SetRuns(Mesh mesh, FloorPage page) =>
        SetRuns(mesh, page.Runs, page.RunCount, page.Vertices, page.Bounds);

    private static void SetRuns(Mesh mesh, FloorPage.Run[] runs, int count, int vertices, in Bounds bounds)
    {
        // Lowering subMeshCount also cuts the index buffer. Keep the count and empty the rest.
        if (count > mesh.subMeshCount) mesh.subMeshCount = count;
        // Unity logs a warning when a range overlaps one that is still stale. Run 0, if any, is written first, so it needs no clear.
        for (int i = Math.Min(count, 1), total = mesh.subMeshCount; i < total; i++) mesh.SetSubMesh(i, new SubMeshDescriptor(0, 0), Quiet);
        for (int i = 0; i < count; i++)
        {
            ref var run = ref runs[i];
            mesh.SetSubMesh(i, new SubMeshDescriptor(run.Start, run.End - run.Start)
                { vertexCount = vertices, bounds = bounds }, Quiet);
        }
    }

    private void Build(FloorPage page, Template light, Mesh mesh)
    {
        int start = page.Index * FloorInstances.PageRecords;
        v = ix = 0;
        for (int i = page.Bodies - 1; i >= 0; i--)
        {
            // Unity draws the sprite shader first when a light ties with the body two floors behind it.
            if (i + 2 < page.Count) AddShape(light, start + FloorInstances.LightBase + i + 2);
            AddBody(page.Slots[i], start + i);
        }
        if (page.First == 0)
            for (int i = Math.Min(1, page.Count - 1); i >= 0; i--) AddShape(light, start + FloorInstances.LightBase + i);
        UploadShapes(mesh);
    }

    // Replaces the bodies from low to high. The mesh keeps its size and runs, and mostly its indices.
    private void Reshape(FloorPage page, Template light, Mesh mesh, int low, int high)
    {
        int start = page.Index * FloorInstances.PageRecords, lit = light?.Vertices.Length ?? 0, litIndices = light?.Indices.Length ?? 0;
        v = ix = 0;
        for (int i = page.Bodies - 1; i > high; i--)
        {
            bool lamp = i + 2 < page.Count;
            v += (lamp ? lit : 0) + page.Slots[i].VertexRoom;
            ix += (lamp ? litIndices : 0) + page.Slots[i].IndexRoom;
        }
        int first = v, firstIndex = ix;
        for (int i = high; i >= low; i--)
        {
            if (i + 2 < page.Count) AddShape(light, start + FloorInstances.LightBase + i + 2);
            AddBody(page.Slots[i], start + i);
        }
        UploadVertices(mesh, first);
        if (page.Reindexed) UploadIndices(mesh, firstIndex);
        page.Reindexed = false;
        v = ix = 0;
    }

    // Both buffers from first to the end of what was added.
    private unsafe void UploadVertices(Mesh mesh, int first)
    {
        mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<ShapeVertex>(shapePtr + first * ShapeWords, v - first,
            Allocator.None), 0, first, v - first, 0, Quiet);
        FloorGpuStats.VertexUploads++;
        FloorGpuStats.VertexBytes += (long)(v - first) * ShapeWords * 8;
    }

    private unsafe void UploadIndices(Mesh mesh, int first)
    {
        fixed (int* ip = indices)
            mesh.SetIndexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<ushort>((ushort*)ip + first, ix - first,
                Allocator.None), 0, first, ix - first, Quiet);
        IndexUploads++;
        FloorGpuStats.IndexUploads++;
        FloorGpuStats.IndexBytes += (long)(ix - first) * 2;
    }

    // One 40-byte vertex: position, white, edge UV with the record index in w, local UV.
    private const int ShapeWords = 5;
    private static readonly VertexAttributeDescriptor[] shapeLayout =
    {
        new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
        new(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
        new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4),
        new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2)
    };
    private NativeArray<ulong> shapes;
    private unsafe ulong* shapePtr;

    private unsafe void AddVertices(Template part, int record)
    {
        if (part == null) return;
        int n = part.Vertices.Length;
        float index = record;
        ulong white = 0xFFFFFFFFUL << 32, tail = (ulong)*(uint*)&index << 32;
        ulong* at = shapePtr + v * ShapeWords;
        fixed (Vector3* position = part.Vertices) fixed (Vector2* edge = part.UV0, local = part.UV1)
        {
            for (int i = 0; i < n; i++, at += ShapeWords)
            {
                at[0] = *(ulong*)(position + i);
                at[1] = white | *(uint*)&position[i].z;
                at[2] = *(ulong*)(edge + i);
                at[3] = tail;
                at[4] = *(ulong*)(local + i);
            }
        }
        v += n;
    }

    private unsafe void AddShape(Template part, int record)
    {
        if (part == null) return;
        int m = part.Indices.Length, first = v;
        AddVertices(part, record);
        // A chunk has at most 65,535 vertices. The array holds two indices per element here.
        fixed (int* from = part.Indices, array = indices)
        {
            ushort* to = (ushort*)array + ix;
            // Four indices at a time. No part can carry.
            ulong all = (ulong)(uint)first * 0x0001000100010001UL;
            int i = 0;
            for (; i + 3 < m; i += 4)
            {
                ulong a = *(ulong*)(from + i), b = *(ulong*)(from + i + 2);
                *(ulong*)(to + i) = ((uint)(a | a >> 16) | (b | b >> 16) << 32) + all;
            }
            for (; i < m; i++) to[i] = (ushort)(first + from[i]);
        }
        ix += m;
    }

    // A body smaller than its place leaves vertices that nothing uses, and triangles without area.
    private unsafe void AddBody(in FloorPage.Slot s, int record)
    {
        int end = v + s.VertexRoom, stop = ix + s.IndexRoom;
        ushort corner = (ushort)v;
        AddShape(s.Body, record);
        for (ulong* at = shapePtr + v * ShapeWords, last = shapePtr + end * ShapeWords; at < last; at++) *at = 0;
        v = end;
        fixed (int* array = indices)
            for (; ix < stop; ix++) ((ushort*)array)[ix] = corner;
    }

    private unsafe void UploadShapes(Mesh mesh)
    {
        if (v == 0 || ix == 0)
        {
            mesh.Clear();
            Uploads++;
            IndexUploads++;
            FloorGpuStats.Rebuilds++;
            v = ix = 0;
            return;
        }
        for (int i = 0, total = mesh.subMeshCount; i < total; i++) mesh.SetSubMesh(i, default, Quiet);
        mesh.SetVertexBufferParams(v, shapeLayout);
        mesh.SetIndexBufferParams(ix, IndexFormat.UInt16);
        UploadVertices(mesh, 0);
        UploadIndices(mesh, 0);
        Uploads++;
        FloorGpuStats.Rebuilds++;
        v = ix = 0;
    }

    private unsafe struct ShapeVertex { internal fixed ulong Words[ShapeWords]; }

    internal void Submit(FloorPage page)
    {
        Reserve();
        items[queued].Cached = page.Batch;
        items[queued].State = page.Batch.State;
        incoming[queued] = SortKey(page.Low) | (uint)queued;
        queued++;
        vertexCount += page.Vertices;
        indexCount += page.Indices;
        FloorGpuStats.Submeshes += page.RunCount;
    }

    internal sealed class Page
    {
        internal int First, End, LightEnd, Stamp, Vertices, Indices, Split;
        internal bool Lights;
        internal State Paint;
        internal Bounds Bounds;
        internal Chunk Batch;
        private int hitRevision = int.MinValue;
        private int selected = -1;
        private Color tint;
        private readonly MaterialPropertyBlock lights = new();

        internal void Reset()
        {
            First = -1;
            Vertices = 0;
            hitRevision = int.MinValue;
            selected = -1;
        }

        internal void Pulse(EditorView view, MaterialPropertyBlock block)
        {
            int id = view.PulseFocus;
            if (id < First || id >= End || !view.Pulsing(id)) id = -1;
            Color value = default;
            if (id >= 0)
            {
                view.Sample(id, out var visual);
                value = visual.Pose.Color;
            }
            if (id == selected && value.Equals(tint)) return;
            selected = id;
            tint = value;
            Paint.Bind(block);
            if (id >= 0)
            {
                block.SetInt(Property.IconFlipped, 1);
                block.SetFloat(Property.IconAngle, id - First);
                block.SetFloat(Property.IconScale, id - First);
                block.SetVector(Property.IconColor, value);
            }
            Batch.Renderer.SetPropertyBlock(block);
        }

        internal void Hits(TileFlashStyle style)
        {
            if (!Lights || hitRevision == VirtualTileRuntime.HitRevision) return;
            if (hitRevision == int.MinValue)
            {
                Paint.Bind(lights);
            }
            hitRevision = VirtualTileRuntime.HitRevision;
            var history = History();
            var slots = VirtualTileRuntime.Pool.Slots;
            int start = VirtualTileRuntime.StartId;
            Span<int> bits = stackalloc int[12];
            bits.Clear();
            for (int id = First; id < LightEnd; id++)
            {
                if (style != TileFlashStyle.AlwaysOn && id > start && history[id] < 128 &&
                    slots[id] is not { hasLit: true }) continue;
                int k = id - First;
                bits[k / 24] |= 1 << (k % 24);
            }
            lights.SetVector(Property.IconColor, new Vector4(bits[0], bits[1], bits[2], bits[3]));
            lights.SetVector(Property.CommentColor, new Vector4(bits[4], bits[5], bits[6], bits[7]));
            lights.SetVector(Property.Color, new Vector4(bits[8], bits[9], bits[10], bits[11]));
            Batch.Renderer.SetPropertyBlock(lights);
        }
    }

    private void WarmPages()
    {
        for (int i = 0; i < cache.Length; i++)
        {
            var page = cache[i] = new Page { First = -1, Batch = new Chunk() };
            page.Batch.PrepareBack();
        }
    }

    internal void InvalidatePages()
    {
        foreach (var page in cache) page?.Reset();
    }

    internal bool FindPage(int first, int end, out Page page)
    {
        int oldest = -1;
        for (int i = 0; i < cache.Length; i++)
        {
            var entry = cache[i];
            if (entry == null) { oldest = i; break; }
            if (entry.First == first && entry.End == end)
            {
                page = entry;
                page.Stamp = ++stamp;
                return true;
            }
            if (entry.Stamp <= passStart && (oldest < 0 || entry.Stamp < cache[oldest].Stamp)) oldest = i;
        }
        if (oldest < 0) { page = null; return false; }
        page = cache[oldest] ??= new Page();
        page.Reset();
        page.First = first;
        page.End = end;
        page.Stamp = ++stamp;
        return false;
    }

    internal bool Pack(Template mesh, in Matrix4x4 transform, Color color, Vector4 offset, int slot)
    {
        int n = mesh.Vertices.Length;
        if (!mesh.Valid || v + n > ChunkVertices || ix + mesh.Indices.Length > ChunkIndices) return false;
        FloorTextureOffsets.Bake(mesh.UV0, mesh.UV1, packedEdge, packedLocal, v, offset, slot);
        colors.AsSpan(v, n).Fill(color);
        Write(mesh, transform, true);
        return true;
    }

    internal void FinishPage(Page page, bool complete, Texture light)
    {
        if (!complete || !float.IsFinite(min.x + min.y + min.z + max.x + max.y + max.z))
        {
            v = ix = 0;
            return;
        }
        page.Batch ??= new Chunk();
        page.Paint.SpriteMaterial = packed;
        if (light) page.Paint.Icon = light;
        page.Vertices = v;
        page.Indices = ix;
        Upload(page.Batch.Writable(), true);
        page.Batch.Bound = false;
        page.Bounds = page.Batch.Mesh.bounds;
    }

    internal bool SubmitPage(Page page)
    {
        if (pageCount == pages.Length || vertexCount + page.Vertices > VirtualRenderLimits.Vertices ||
            indexCount + page.Indices > VirtualRenderLimits.Indices) return false;
        pages[pageCount++] = page;
        items[queued] = new Submission { Cached = page.Batch, State = page.Paint };
        incoming[queued] = ((long)page.Paint.Order << 32) | (uint)queued;
        queued++;
        vertexCount += page.Vertices;
        indexCount += page.Indices;
        return true;
    }
}
