using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Property = Potato.ShaderPropertyIds;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

internal sealed partial class VirtualDrawBuffers : IDisposable
{
    internal struct State
    {
        private static readonly int FlashColorId = Shader.PropertyToID("_FlashColor");
        internal int Layer, SortingLayer, Order;
        internal Texture Main, Tile, Perlin, Icon, Outline;
        internal Color Color, Shadow, IconColor, Comment;
        internal Material SpriteMaterial;
        internal scrFloor Portal;
        internal scrHoldRenderer HoldRenderer;
        // Logical ID + 1; zero allows immutable submissions to share a paint run.
        internal int DynamicId;
        internal bool Overlay, Hidden;
        internal EditorHold Hold;
        internal Vector4 Offset;
        internal float Scale, Tune, Alpha, Flash, FlashColor, Angle, IconScale;
        internal bool Flipped, Sprite, Glow;

        internal bool Matches(in State s) =>
            Order == s.Order && SamePaint(s);

        internal bool SamePaint(in State s) =>
            Hold.Segments == 0 && s.Hold.Segments == 0 && ReferenceEquals(Portal, s.Portal) &&
            ReferenceEquals(HoldRenderer, s.HoldRenderer) &&
            Layer == s.Layer && SortingLayer == s.SortingLayer && Glow == s.Glow &&
            ReferenceEquals(SpriteMaterial, s.SpriteMaterial) && DynamicId == s.DynamicId && Comment.Equals(s.Comment) &&
            ReferenceEquals(Main, s.Main) && Color.Equals(s.Color) && (Glow ||
            ReferenceEquals(Tile, s.Tile) && ReferenceEquals(Perlin, s.Perlin) &&
            ReferenceEquals(Icon, s.Icon) && ReferenceEquals(Outline, s.Outline) &&
            Shadow.Equals(s.Shadow) && IconColor.Equals(s.IconColor) && Offset.Equals(s.Offset) &&
            Scale == s.Scale && Tune == s.Tune && Alpha == s.Alpha && Flash == s.Flash &&
            FlashColor == s.FlashColor && Angle == s.Angle && IconScale == s.IconScale &&
            Flipped == s.Flipped && Sprite == s.Sprite);

        internal void Bind(MaterialPropertyBlock block)
        {
            block.Clear();
            if (Hold.Segments != 0) { Hold.Bind(block); return; }
            block.SetTexture(Property.MainTex, Main);
            block.SetColor(Property.Color, Color);
            if (Glow) return;
            block.SetTexture(Property.TileTex, Tile);
            block.SetFloat(Property.TileScale, Scale);
            block.SetFloat(Property.TextureRatio, (float)Tile.width / Tile.height);
            block.SetTexture(Property.PerlinTex, Perlin);
            block.SetInt(Property.Sprite, Sprite ? 1 : 0);
            block.SetColor(Property.ShadowColor, Shadow);
            block.SetFloat(Property.ShadowTune, Tune);
            block.SetFloat(Property.Alpha, Alpha);
            block.SetFloat(Property.Flash, Flash);
            block.SetColor(Property.CommentColor, Comment);
            block.SetFloat(FlashColorId, FlashColor);
            block.SetVector(Property.UV2Offset, Offset);
            block.SetTexture(Property.IconTex, Icon);
            block.SetTexture(Property.IconOutlineTex, Outline);
            block.SetFloat(Property.IconAngle, Angle);
            block.SetFloat(Property.IconScale, IconScale);
            block.SetColor(Property.IconColor, IconColor);
            block.SetInt(Property.IconFlipped, Flipped ? 1 : 0);
        }
    }

    internal struct Geometry
    {
        internal Template Template;
        internal Matrix4x4 Matrix;
    }

    private struct Submission
    {
        internal Geometry Geometry;
        internal State State;
        internal Chunk Cached;
    }

    // Both editor passes use the same white quad and mutate only position and tint.
    private struct Strokes
    {
        private Chunk owner;
        private Vector3[] positions;
        private Color[] tints;
        private int count;

        internal bool Changed(Chunk chunk, int order, Vector3[] vertices, Color[] colors, int length)
        {
            if (owner == chunk && chunk.Key == long.MaxValue && chunk.Order == order && count == length &&
                vertices.AsSpan(0, length).SequenceEqual(positions.AsSpan(0, length)) &&
                colors.AsSpan(0, length).SequenceEqual(tints.AsSpan(0, length))) return false;
            if (positions == null || positions.Length < length)
            {
                positions = new Vector3[length];
                tints = new Color[length];
            }
            Array.Copy(vertices, positions, length);
            Array.Copy(colors, tints, length);
            owner = chunk;
            count = length;
            return true;
        }
    }

    internal sealed class Chunk
    {
        internal GameObject Owner;
        internal Mesh Mesh;
        private Mesh back;
        private MeshFilter filter;
        internal MeshRenderer Renderer;

        internal Geometry[] Previous = Array.Empty<Geometry>();
        internal int Count, Order = int.MinValue, VisibleIndex;
        internal State State;
        internal bool Bound;
        internal Color BaseColor;
        internal long Key;

        internal void Trim(int length = 0)
        {
            if (Count > length) Array.Clear(Previous, length, Count - length);
            Count = 0;
        }

        internal Chunk()
        {
            Owner = new GameObject("Potato virtual floor batch") { hideFlags = HideFlags.HideAndDontSave };
            Mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            Mesh.MarkDynamic();
            filter = Owner.AddComponent<MeshFilter>();
            filter.sharedMesh = Mesh;
            Renderer = Owner.AddComponent<MeshRenderer>();
            Renderer.forceRenderingOff = true;
            Renderer.shadowCastingMode = ShadowCastingMode.Off;
            Renderer.receiveShadows = false;
            Renderer.lightProbeUsage = LightProbeUsage.Off;
            Renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            Renderer.allowOcclusionWhenDynamic = false;
        }

        internal Mesh Writable()
        {
            if (!Bound) return Mesh;
            PrepareBack();
            (Mesh, back) = (back, Mesh);
            filter.sharedMesh = Mesh;
            return Mesh;
        }

        internal void PrepareBack()
        {
            if (!back)
            {
                back = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                back.MarkDynamic();
            }
        }

        internal void Destroy()
        {
            if (Owner) Object.Destroy(Owner);
            if (Mesh) Object.Destroy(Mesh);
            if (back) Object.Destroy(back);
        }
    }

    // All chunks are identity roots. Property blocks are copied, mesh references are shared.
    private const int ChunkVertices = ushort.MaxValue, ChunkIndices = ChunkVertices * 6;
    private Chunk[] chunks = new Chunk[VirtualRenderLimits.Draws], next = new Chunk[VirtualRenderLimits.Draws];
    private Chunk[] spare = new Chunk[VirtualRenderLimits.Draws];
    private Submission[] items = new Submission[VirtualRenderLimits.Draws];
    private long[] keys = new long[VirtualRenderLimits.Draws];
    private long[] incoming = new long[VirtualRenderLimits.Draws];
    private int sortedCount;
    private int[] starts = new int[VirtualRenderLimits.Draws + 1];
    // Every draw fills and uploads these before it ends, so the editor and play share them.
    private static Vector3[] vertices = new Vector3[ChunkVertices];
    private static Color[] colors = new Color[ChunkVertices];
    private static Vector2[] uv0 = new Vector2[ChunkVertices], uv1 = new Vector2[ChunkVertices];
    private static int[] indices = new int[ChunkIndices];
    private readonly MaterialPropertyBlock block = new();
    private readonly Dictionary<int, Chunk> selectable = new(VirtualRenderLimits.Bodies);
    private Chunk[] dynamicTiles = new Chunk[VirtualRenderLimits.Draws];
    private Chunk[] visible = new Chunk[VirtualRenderLimits.Draws];
    private int dynamicCount, visibleCount, active;
    private readonly Material body, glow;
    private Material hold;
    private int holdSorting;
    private Vector3 min, max;
    private State current;
    private Strokes guides, labels;
    private int used, previous, free, queued, retained, vertexCount, indexCount, v, ix;
    internal int Draws => active + queued + (v == 0 ? 0 : 1);
    internal int Uploads { get; private set; }
    internal int IndexUploads { get; private set; }
    internal bool EditorMode, FullDetail;

    // Grow only for actual submissions, never for the logical length of a chart.
    private void Reserve(int minimum = 0)
    {
        if (queued + 2 < items.Length && minimum <= items.Length) return;
        int size = Math.Max(minimum, checked(items.Length * 2));
        Array.Resize(ref items, size);
        Array.Resize(ref keys, size);
        Array.Resize(ref incoming, size);
        Array.Resize(ref starts, size + 1);
        Array.Resize(ref chunks, size);
        Array.Resize(ref next, size);
        Array.Resize(ref spare, size);
        Array.Resize(ref visible, size);
        Array.Resize(ref dynamicTiles, size);
    }

    internal void Warm(int floors, int layers, bool pack)
    {
        int draws = Math.Min(floors, VirtualRenderLimits.Samples) * layers;
        Reserve(draws + 3);
        // shortcut: bound native holders for extreme overview cameras; grow on demand beyond two leaves.
        int holders = Math.Min(draws, BoundsHierarchy.LeafSize * 2);
        while (free < holders)
        {
            var chunk = new Chunk { Previous = new Geometry[32] };
            spare[free++] = chunk;
            chunk.PrepareBack();
        }
        if (pack && CanPack()) WarmPages();
    }

    private long SortKey(int order) => (long)(FullDetail ? unchecked((short)order) : order) << 32;

    internal VirtualDrawBuffers(Material source)
    {
        try
        {
            var shader = Shader.Find("ADOFAI/FloorMesh");
            var sprites = Shader.Find("Sprites/Default");
            if (!shader || !sprites) throw new InvalidOperationException("Virtual floor shaders are unavailable");
            body = source ? new Material(source) : new Material(shader);
            glow = new Material(sprites);
            body.hideFlags = glow.hideFlags = HideFlags.HideAndDontSave;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Reset()
    {
        while (active > 0) visible[--active].Renderer.forceRenderingOff = true;
        used = queued = vertexCount = indexCount = v = ix = parts = 0;
        current = default;
    }

    private Chunk Take() => free > 0 ? spare[--free] : new Chunk();

    internal void Begin()
    {
        Reset();
        selectable.Clear();
        passStart = stamp;
        dynamicCount = visibleCount = pageCount = 0;
        while (previous > 0 && chunks[previous - 1].Key == long.MaxValue)
            spare[free++] = chunks[--previous];
    }

    internal bool Append(Template mesh, in Matrix4x4 transform, in State state)
    {
        int n = mesh.Vertices.Length, m = mesh.Indices.Length;
        if (!mesh.Valid || n == 0 || m == 0 || n > ChunkVertices || m > ChunkIndices ||
            !FullDetail && (vertexCount + n > VirtualRenderLimits.Vertices || indexCount + m > VirtualRenderLimits.Indices)) return false;
        if (FullDetail) Reserve();
        if (state.Overlay)
        {
            // The editor mutates its stroke colors between calls. Consume them immediately.
            if (queued > 0 || v > 0 && (!current.Matches(state) || v + n > ChunkVertices || ix + m > ChunkIndices)) Flush();
            if (visibleCount == visible.Length || used == chunks.Length) return false;
            current = state;
            Write(mesh, transform);
        }
        else
        {
            if (queued >= items.Length) return false;
            ref var item = ref items[queued];
            item.Cached = null;
            item.Geometry.Template = mesh;
            item.Geometry.Matrix = transform;
            item.State = state;
            // Body precedes a tied top light. Low bits preserve submission order within ties.
            incoming[queued] = SortKey(state.Order) | (state.Glow ? 1L << 31 : 0) | (uint)queued;
            queued++;
        }
        vertexCount += n;
        indexCount += m;
        return true;
    }

    internal void PrepareHold()
    {
        if (hold) return;
        hold = new Material(RDConstants.data.holdShader) { renderQueue = 2900, hideFlags = HideFlags.HideAndDontSave };
        hold.SetTexture(Property.MainTex, ADOBase.lm.lm2.holdTex);
        holdSorting = SortingLayer.NameToID("FloorCover");
    }

    internal bool AppendHold(in EditorHold data, int order)
    {
        int n = 2 + data.Segments * 2, m = data.Segments * 6;
        if (FullDetail) Reserve();
        if (queued >= items.Length - 2 || n > ChunkVertices || !FullDetail &&
            (vertexCount + n > VirtualRenderLimits.Vertices || indexCount + m > VirtualRenderLimits.Indices)) return false;
        PrepareHold();
        items[queued] = new Submission { State = new State { Hold = data, Order = order,
            SortingLayer = holdSorting, SpriteMaterial = hold } };
        incoming[queued] = SortKey(order) | (1L << 30) | (uint)queued;
        queued++;
        vertexCount += n;
        indexCount += m;
        return true;
    }

    [Flags]
    private enum Streams { None = 0, Tint = 1, Edge = 2, Local = 4, All = Tint | Edge | Local }

    private unsafe void Write(Template mesh, in Matrix4x4 t, bool baked = false, bool topology = true, Streams attributes = Streams.All)
    {
        int n = mesh.Vertices.Length;
        if (v == 0)
        {
            min = Vector3.positiveInfinity;
            max = Vector3.negativeInfinity;
        }
        fixed (Vector3* dst = vertices, src = mesh.Vertices)
        for (int i = 0; i < n; i++)
        {
            float x = src[i].x, y = src[i].y;
            ref var p = ref dst[v + i];
            p.x = t.m00 * x + t.m01 * y + t.m03;
            p.y = t.m10 * x + t.m11 * y + t.m13;
            p.z = t.m20 * x + t.m21 * y + t.m23;
            if (p.x < min.x) min.x = p.x;
            if (p.x > max.x) max.x = p.x;
            if (p.y < min.y) min.y = p.y;
            if (p.y > max.y) max.y = p.y;
            if (p.z < min.z) min.z = p.z;
            if (p.z > max.z) max.z = p.z;
        }
        if (!baked)
        {
            if ((attributes & Streams.Tint) != 0) Array.Copy(mesh.Colors, 0, colors, v, n);
            if ((attributes & Streams.Edge) != 0) Array.Copy(mesh.UV0, 0, uv0, v, n);
            if ((attributes & Streams.Local) != 0) Array.Copy(mesh.UV1, 0, uv1, v, n);
        }
        if (topology)
            fixed (int* dst = indices, src = mesh.Indices)
                for (int i = 0; i < mesh.Indices.Length; i++) dst[ix + i] = v + src[i];
        ix += mesh.Indices.Length;
        v += n;
    }

    private static readonly VertexAttributeDescriptor[] dynamicLayout =
    {
        new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
        new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4, 1),
        new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 2),
        new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2, 3)
    };
    private static readonly VertexAttributeDescriptor[] bakedLayout =
    {
        new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
        new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4, 1),
        new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4, 2),
        new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 4, 3)
    };

    private unsafe void Upload(Mesh mesh, bool baked = false, bool topology = true, Streams attributes = Streams.All)
    {
        FloorGpuStats.VertexUploads++;
        FloorGpuStats.VertexBytes += (long)v * (12 + ((attributes & Streams.Tint) != 0 ? 16 : 0) + (baked ? 32 :
            ((attributes & Streams.Edge) != 0 ? 8 : 0) + ((attributes & Streams.Local) != 0 ? 8 : 0)));
        if (v == 0 || topology && ix == 0)
        {
            if (topology)
            {
                FloorGpuStats.IndexUploads++;
                mesh.Clear();
                IndexUploads++;
            }
            mesh.bounds = default;
            v = ix = 0;
            Uploads++;
            return;
        }
        var center = min * .5f + max * .5f;
        var bounds = new Bounds(center, Vector3.Max(max - center, center - min) * 2 + Vector3.one * .001f);
        if (topology)
        {
            FloorGpuStats.IndexUploads++;
            FloorGpuStats.IndexBytes += (long)ix * 4;
            for (int i = 0, total = mesh.subMeshCount; i < total; i++) mesh.SetSubMesh(i, default, Quiet);
            mesh.SetVertexBufferParams(v, baked ? bakedLayout : dynamicLayout);
            mesh.SetIndexBufferParams(ix, IndexFormat.UInt32);
        }
        fixed (Vector3* vp = vertices)
            mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Vector3>(vp, v, Allocator.None), 0, 0, v, 0, Quiet);
        if ((attributes & Streams.Tint) != 0)
            fixed (Color* cp = colors)
                mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Color>(cp, v, Allocator.None), 0, 0, v, 1, Quiet);
        if (baked)
        {
            fixed (Vector4* ep = packedEdge)
                mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Vector4>(ep, v, Allocator.None), 0, 0, v, 2, Quiet);
            fixed (Vector4* lp = packedLocal)
                mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Vector4>(lp, v, Allocator.None), 0, 0, v, 3, Quiet);
        }
        else
        {
            if ((attributes & Streams.Edge) != 0)
                fixed (Vector2* ep = uv0)
                    mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Vector2>(ep, v, Allocator.None), 0, 0, v, 2, Quiet);
            if ((attributes & Streams.Local) != 0)
                fixed (Vector2* lp = uv1)
                    mesh.SetVertexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Vector2>(lp, v, Allocator.None), 0, 0, v, 3, Quiet);
        }
        if (topology)
        {
            fixed (int* ip = indices)
                mesh.SetIndexBufferData(NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<int>(ip, ix, Allocator.None), 0, 0, ix, Quiet);
            if (mesh.subMeshCount != 1) mesh.subMeshCount = 1;
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, ix) { vertexCount = v, bounds = bounds }, Quiet);
            IndexUploads++;
        }
        mesh.bounds = bounds;
        v = ix = 0;
        Uploads++;
    }

    private void Bind(Chunk chunk, in State state, int order)
    {
        FloorGpuStats.Enter(FloorGpuStats.Stage.Bind);
        var r = chunk.Renderer;
        if (state.HoldRenderer is { } strip && strip)
        {
            strip.m_meshRenderer.sortingOrder = order + 200;
            if (strip.TryGetComponent<LineRenderer>(out var circle)) circle.sortingOrder = order + 5;
        }
        // Portal children use the four slots between floor orders, including after order compression.
        if (!ReferenceEquals(state.Portal, null) && state.Portal &&
            state.Portal.GetComponentInChildren<scrPortalParticles>(true) is { } portal && portal.glowSprite.sortingOrder != order + 1)
        {
            portal.glowSprite.sortingOrder = order + 1;
            portal.ps.GetComponent<ParticleSystemRenderer>().sortingOrder = order + 2;
            portal.cap.sortingOrder = order + 3;
            portal.icon.sortingOrder = order + 4;
        }
        if (chunk.Order != order) r.sortingOrder = chunk.Order = order;
        if (!chunk.Bound || !chunk.State.Matches(state))
        {
            if (!chunk.Bound || chunk.State.Layer != state.Layer) chunk.Owner.layer = state.Layer;
            if (!chunk.Bound || chunk.State.Glow != state.Glow || !ReferenceEquals(chunk.State.SpriteMaterial, state.SpriteMaterial))
                r.sharedMaterial = state.SpriteMaterial ?? (state.Glow ? glow : body);
            if (!chunk.Bound || chunk.State.SortingLayer != state.SortingLayer) r.sortingLayerID = state.SortingLayer;
            state.Bind(block);
            r.SetPropertyBlock(block);
            FloorGpuStats.PropertyBlocks++;
            chunk.State = state;
            chunk.Bound = true;
        }
        Show(chunk, state);
        FloorGpuStats.Leave(FloorGpuStats.Stage.Bind);
    }

    private void Show(Chunk chunk, in State state)
    {
        chunk.State.Hidden = state.Hidden;
        if (!state.Hidden)
        {
            visible[chunk.VisibleIndex = visibleCount++] = chunk;
            active++;
            FloorGpuStats.Renderers++;
            chunk.Renderer.forceRenderingOff = false;
        }
        if (state.DynamicId != 0)
        {
            if (EditorMode)
            {
                selectable[state.DynamicId - 1] = chunk;
                chunk.BaseColor = state.Color;
            }
            else dynamicTiles[dynamicCount++] = chunk;
        }
    }

    private const long IndexMask = (1L << 30) - 1;
    private ref Submission At(int i) => ref items[(int)(keys[i] & IndexMask)];

    private bool Tied(int body)
    {
        if (body + 1 >= queued) return false;
        ref var a = ref At(body);
        ref var b = ref At(body + 1);
        return a.Cached == null && !a.State.Glow && b.State.Glow && a.State.Order == b.State.Order;
    }

    private bool ReplaySingles()
    {
        if (!FullDetail || EditorMode || previous != queued || retained != queued || used != 0) return false;
        for (int i = 0; i < queued; i++)
        {
            var chunk = chunks[i];
            ref var item = ref At(i);
            if (chunk.Count != 1 || item.Cached != null || item.State.Portal is not null ||
                item.State.HoldRenderer is not null || chunk.Order != item.State.Order ||
                chunk.Previous[0].Template != item.Geometry.Template ||
                !chunk.Previous[0].Matrix.Equals(item.Geometry.Matrix) || !chunk.State.Matches(item.State)) return false;
        }
        for (int i = 0; i < queued; i++) Show(chunks[i], At(i).State);
        used = queued;
        queued = 0;
        return true;
    }

    private void SortSubmissions()
    {
        sortedCount = queued;
        if (queued <= 32)
        {
            for (int i = 0; i < queued; i++)
            {
                long key = incoming[i];
                int j = i;
                while (j > 0 && key < keys[j - 1]) { keys[j] = keys[j - 1]; j--; }
                keys[j] = key;
            }
            return;
        }
        // Stable byte passes preserve submission order in the low 30 bits. The final
        // byte includes the sign; full detail uses signed 16-bit Unity orders.
        Span<int> bucket = stackalloc int[256];
        long[] from = incoming, to = keys;
        int last = FullDetail ? 46 : 62;
        for (int shift = 30; shift <= last; shift += 8)
        {
            int flip = shift == last ? 128 : 0;
            bucket.Clear();
            for (int i = 0; i < queued; i++) bucket[((int)(from[i] >> shift) & 255) ^ flip]++;
            int sum = 0;
            for (int i = 0; i < bucket.Length; i++)
            {
                int count = bucket[i];
                bucket[i] = sum;
                sum += count;
            }
            for (int i = 0; i < queued; i++) to[bucket[((int)(from[i] >> shift) & 255) ^ flip]++] = from[i];
            (from, to) = (to, from);
        }
    }

    internal void Flush()
    {
        if (queued > 0)
        {
            // Keys include the submission index, so this checks ties and membership exactly.
            bool ordered = sortedCount == queued;
            for (int i = 0; ordered && i < queued; i++)
                ordered = incoming[(int)(keys[i] & IndexMask)] == keys[i];
            FloorGpuStats.Enter(FloorGpuStats.Stage.Sort);
            if (!ordered) SortSubmissions();
            FloorGpuStats.Leave(FloorGpuStats.Stage.Sort);
            if (ordered && ReplaySingles()) return;
            int groups = 0, old = 0, pooled = 0;
            for (int i = 0; i < queued;)
            {
                starts[groups] = i;
                ref var first = ref At(i);
                if (first.Cached != null) { i++; groups++; continue; }
                long key = keys[i] & ~IndexMask;
                while (old < previous && chunks[old].Key < key) spare[free++] = chunks[old++];
                next[pooled++] = old < previous && chunks[old].Key == key ? chunks[old++] : null;
                groups++;
                if (first.State.Hold.Segments != 0) { i++; continue; }
                // Unity draws a light under the body of the same order. A run takes its first order,
                // so it must not carry another light under that body, or a body under its own light.
                bool tied = FullDetail && i > 0 && Tied(i - 1);
                int n = first.Geometry.Template.Vertices.Length, m = first.Geometry.Template.Indices.Length;
                // Never reorder overlapping transparencies to save a draw. Bound dirty runs to 32 normal tiles.
                while (++i < queued)
                {
                    ref var item = ref At(i);
                    if (item.Cached != null || item.State.Order != first.State.Order && (tied || FullDetail && Tied(i)) || first.State.Order / 160 != item.State.Order / 160 || !first.State.SamePaint(item.State) ||
                        (n += item.Geometry.Template.Vertices.Length) > ChunkVertices ||
                        (m += item.Geometry.Template.Indices.Length) > ChunkIndices) break;
                }
            }
            starts[groups] = queued;
            while (old < previous) spare[free++] = chunks[old++];
            (chunks, next) = (next, chunks);
            previous = pooled;
            bool compress = !FullDetail && At(queued - 1).State.Order > short.MaxValue - 200;
            for (int i = 0; i < groups; i++)
            {
                int start = starts[i], count = starts[i + 1] - start;
                ref var state = ref At(start).State;
                int order = compress && state.Order > 500 ? 505 + i * 5 : state.Order;
                // Unity breaks equal transparent orders by distance/material. Keep the light
                // above the body it ties, including when the body ends a packed run.
                if (!FullDetail && !compress && state.Glow && i > 0 && At(starts[i - 1]).State.Order == order)
                    order++;
                if (At(start).Cached is { } cached)
                {
                    Bind(cached, state, order);
                    continue;
                }
                var chunk = chunks[used] ??= Take();
                chunk.Key = keys[start] & ~IndexMask;
                if (state.Hold.Segments != 0)
                {
                    if (chunk.Count != -state.Hold.Segments)
                    {
                        chunk.Trim();
                        chunk.Writable().Clear(false);
                        HoldRendererDirtyCacheModule.GetTopology(state.Hold.Segments).Upload(chunk.Mesh);
                        chunk.Count = -state.Hold.Segments;
                        Uploads++;
                    }
                    chunk.Mesh.bounds = state.Hold.Bounds;
                    used++;
                    Bind(chunk, state, order);
                    continue;
                }
                bool topology = count != chunk.Count, same = !topology;
                var attributes = Streams.None;
                for (int j = 0; !topology && j < count; j++)
                {
                    ref var a = ref chunk.Previous[j];
                    ref var b = ref At(start + j).Geometry;
                    if (a.Template != b.Template)
                    {
                        same = false;
                        topology = a.Template.Vertices.Length != b.Template.Vertices.Length ||
                            !a.Template.Indices.AsSpan().SequenceEqual(b.Template.Indices);
                        if (topology) break;
                        if (!a.Template.Colors.AsSpan().SequenceEqual(b.Template.Colors)) attributes |= Streams.Tint;
                        if (!a.Template.UV0.AsSpan().SequenceEqual(b.Template.UV0)) attributes |= Streams.Edge;
                        if (!a.Template.UV1.AsSpan().SequenceEqual(b.Template.UV1)) attributes |= Streams.Local;
                    }
                    else if (same) same = a.Matrix.Equals(b.Matrix);
                }
                if (!same)
                {
                    if (topology) attributes = Streams.All;
                    chunk.Trim(count);
                    if (chunk.Previous.Length < count) chunk.Previous = new Geometry[count == 1 ? 1 : Math.Max(32, count)];
                    for (int j = 0; j < count; j++)
                    {
                        ref var g = ref At(start + j).Geometry;
                        chunk.Previous[j] = g;
                        Write(g.Template, g.Matrix, topology: topology, attributes: attributes);
                    }
                    // Only the front mesh is known to carry Previous's layout and indices.
                    Upload(topology ? chunk.Writable() : chunk.Mesh, topology: topology, attributes: attributes);
                    chunk.Count = count;
                }
                used++;
                Bind(chunk, state, order);
            }
            if (retained > queued) Array.Clear(items, queued, retained - queued);
            retained = queued;
            queued = 0;
        }
        if (v > 0)
        {
            if (used == 0)
                while (previous > 0) spare[free++] = chunks[--previous];
            var chunk = chunks[used++] = Take();
            ref var strokes = ref (current.Order == 0 ? ref guides : ref labels);
            int order = current.Order == int.MaxValue ? short.MaxValue : current.Order;
            if (strokes.Changed(chunk, order, vertices, colors, v)) Upload(chunk.Writable());
            else v = ix = 0;
            chunk.Trim();
            chunk.Key = long.MaxValue;
            Bind(chunk, current, order);
            previous = used;
        }
    }

    private void Tint(Chunk chunk, Color color)
    {
        if (chunk.State.Color.Equals(color)) return;
        chunk.State.Color = color;
        chunk.Renderer.GetPropertyBlock(block);
        block.SetColor(Property.Color, color);
        chunk.Renderer.SetPropertyBlock(block);
    }

    internal void Pulse(EditorView view, bool changed)
    {
        for (int i = 0; i < pageCount; i++) pages[i].Pulse(view, block);
        if (changed)
        {
            while (dynamicCount > 0)
            {
                var old = dynamicTiles[--dynamicCount];
                Tint(old, old.BaseColor);
            }
            if (view.Count <= 1)
            {
                int id = view.PulseFocus;
                if (id >= 0 && view.Pulsing(id) && selectable.TryGetValue(id, out var tile))
                    dynamicTiles[dynamicCount++] = tile;
            }
            else
                foreach (var pair in selectable)
                    if (view.Pulsing(pair.Key)) dynamicTiles[dynamicCount++] = pair.Value;
        }
        for (int i = 0; i < dynamicCount; i++)
        {
            var chunk = dynamicTiles[i];
            view.Sample(chunk.State.DynamicId - 1, out var visual);
            Tint(chunk, visual.Pose.Color);
        }
    }

    internal static readonly AccessTools.FieldRef<byte[]> History =
        AccessTools.StaticFieldRefAccess<byte[]>(AccessTools.Field(typeof(VirtualTileRuntime), "history"));

    internal void PageHits(TileFlashStyle style)
    {
        for (int i = 0; i < pageCount; i++) pages[i].Hits(style);
    }

    internal void Hits(TileFlashStyle style, int floorSorting)
    {
        PageHits(style);
        if (dynamicCount == 0) return;
        var history = History();
        var slots = VirtualTileRuntime.Pool.Slots;
        int start = VirtualTileRuntime.StartId;
        int top = style == TileFlashStyle.MoveToTopLayer ? SortingLayer.NameToID("FloorTop") : 0;
        for (int i = 0; i < dynamicCount; i++)
        {
            var chunk = dynamicTiles[i];
            ref var state = ref chunk.State;
            int id = state.DynamicId - 1;
            bool lit = id <= start || history[id] >= 128 || slots[id] is { hasLit: true };
            if (state.Glow)
            {
                if (state.Hidden == !lit) continue;
                state.Hidden = !lit;
                // Sorting is carried by the renderer. Keep only active draws in the camera list.
                if (lit) visible[chunk.VisibleIndex = visibleCount++] = chunk;
                else
                {
                    var last = visible[--visibleCount];
                    visible[last.VisibleIndex = chunk.VisibleIndex] = last;
                }
            }
            else if (state.SortingLayer != (lit ? top : floorSorting))
                chunk.Renderer.sortingLayerID = state.SortingLayer = lit ? top : floorSorting;
        }
    }

    internal void Replay(int count)
    {
        if (active == count && queued == 0 && v == 0) return;
        Reset();
        while (active < count) visible[active++].Renderer.forceRenderingOff = false;
    }

    internal void Replay() => Replay(visibleCount);

    public void Dispose()
    {
        Reset();
        for (int i = 0; i < previous + free; i++)
        {
            var chunk = i < previous ? chunks[i] : spare[i - previous];
            if (chunk == null) continue;
            chunk.Destroy();
        }
        previous = free = 0;
        if (body) Object.Destroy(body);
        if (glow) Object.Destroy(glow);
        if (hold) Object.Destroy(hold);
        foreach (var page in cache) page?.Batch?.Destroy();
        DisposeStrips();
        DisposeShapes();
        if (packed) Object.Destroy(packed);
        if (InstanceMaterial) Object.Destroy(InstanceMaterial);
        block.Clear();
    }
}
