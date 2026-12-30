using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Opaque parts of a few large rows go into the depth buffer before all transparent draws. Rows of lower
// pages then fail the depth test there, before shading. An opaque pixel replaces everything below it, so the picture is the same.
// Every stock 2D shader leaves the depth buffer alone, and page depths lie at the far plane, behind all other renderers.
internal static partial class DecoBatch
{
    internal const int OpaqueCells = 64, MaxRanks = 4095;
    private const float RankStep = 1f / (1 << 18);
    // The draw order of each page. Null where pages cannot get a depth of their own.
    private static int[] ranks;
    private static int[] pageSlots;
    private static int[] rankOrder;
    private static bool[] barrierBefore;
    private static Shader opaqueProgram, depthOnly;
    private static bool occlusion;

    // The value that DecoQuad reads: the distance from the far plane, on a scale from 0 to 1.
    internal static float RankDepth(int rank) => (rank + 1) * RankStep;

    // Half a step behind the page, so that its own rows still pass.
    internal static float OccluderDepth(int rank) => RankDepth(rank) - RankStep * .5f;

    private static void CompileRanks()
    {
        var slots = pageSlots;
        if (!occlusion || slots.Length == 0 || slots.Length > MaxRanks) return;
        int front = SortingLayer.GetLayerValueFromName("Default"), back = SortingLayer.GetLayerValueFromName("Bg");
        long Key(int slot) => ((long)((slot & 65536) != 0 ? back : front) << 32) + (short)slot;
        var keys = Array.ConvertAll(slots, Key);
        var sorted = (long[])keys.Clone();
        Array.Sort(sorted);
        ranks = new int[keys.Length];
        rankOrder = new int[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            int rank = Array.BinarySearch(sorted, keys[i]);
            ranks[i] = rank;
            rankOrder[rank] = i;
        }
        barrierBefore = new bool[keys.Length];
        var natives = new List<long>();
        // Rows of the game's own renderers keep no order here, but Slots has every depth that they can take.
        if (owner.Slots != null)
            foreach (var slot in owner.Slots)
                foreach (int id in slot.Value)
                    if (!rows[id].Owned) { natives.Add(Key(slot.Key)); break; }
        for (int id = 0; id < owner.Count; id++)
        {
            ref var s = ref owner.At(id);
            if (s.Native is not null || !s.External && s.Mask != MaskingType.Mask) continue;
            natives.Add(((long)SortingLayer.GetLayerValueFromID(s.SortingLayer) << 32) + s.Order);
        }
        natives.Sort();
        int ni = 0;
        for (int r = 0; r < rankOrder.Length; r++)
        {
            int page = rankOrder[r];
            long key = keys[page];
            if (r == 0 || (slots[rankOrder[r - 1]] & 65536) != (slots[page] & 65536))
            {
                barrierBefore[r] = true;
                while (ni < natives.Count && natives[ni] < key) ni++;
                continue;
            }
            long prev = keys[rankOrder[r - 1]];
            while (ni < natives.Count && natives[ni] < prev) ni++;
            if (ni < natives.Count && natives[ni] <= key) barrierBefore[r] = true;
        }
    }

    private static void PrepareOcclusion()
    {
        occlusion = false;
        if (!SystemInfo.supportsAsyncGPUReadback) { Main.Warn("Hidden decorations stay drawn: no asynchronous GPU readback."); return; }
        depthOnly = Shader.Find("Hidden/Internal-Colored");
        if (!depthOnly || !depthOnly.isSupported) { Main.Warn("Hidden decorations stay drawn: no depth shader."); return; }
        if (GpuPrograms.Load(DecoQuadProgram.Bundle, OpaqueDraws, "decoopaque") is not { } shaders) return;
        opaqueProgram = shaders[0];
        emptyCells = EmptyDraws(opaqueProgram) && GpuPrograms.CellDraws(legacyProgram);
        if (!emptyCells) Main.Warn("Transparent decoration parts stay drawn: the self-test failed.");
        occlusion = GpuPrograms.OcclusionDraws(legacyProgram, DepthOnly()) && OpaqueDraws(opaqueProgram);
        if (!occlusion) Main.Warn("Hidden decorations stay drawn: the depth self-test failed.");
    }

    private static Material DepthOnly()
    {
        var m = new Material(depthOnly) { hideFlags = HideFlags.HideAndDontSave, renderQueue = 2000 };
        m.SetInt("_SrcBlend", (int)BlendMode.Zero);
        m.SetInt("_DstBlend", (int)BlendMode.One);
        m.SetInt("_ZWrite", 1);
        m.SetInt("_ZTest", (int)CompareFunction.LessEqual);
        m.SetInt("_Cull", (int)CullMode.Off);
        return m;
    }

    // Rectangles of cells whose every texel, and every neighbour of one, is fully opaque. In units of 1 / OpaqueCells.
    internal sealed class OpaqueParts
    {
        internal const int Max = 6;
        internal bool Requested;
        internal volatile bool Ready;
        internal volatile RectInt[] Rects = Array.Empty<RectInt>();

        internal void Find(Func<int, bool> cell)
        {
            var free = new bool[OpaqueCells * OpaqueCells];
            for (int i = 0; i < free.Length; i++) free[i] = cell(i);
            var found = new List<RectInt>();
            while (found.Count < Max)
            {
                var best = Largest(free);
                // A small part hides too little to pay for its own quad.
                if (best.width * best.height < OpaqueCells * OpaqueCells / 100) break;
                found.Add(best);
                for (int y = best.yMin; y < best.yMax; y++)
                    for (int x = best.xMin; x < best.xMax; x++) free[y * OpaqueCells + x] = false;
            }
            Rects = found.ToArray();
            Ready = true;
        }

        private static RectInt Largest(bool[] free)
        {
            var best = new RectInt();
            var height = new int[OpaqueCells];
            for (int y = 0; y < OpaqueCells; y++)
            {
                for (int x = 0; x < OpaqueCells; x++) height[x] = free[y * OpaqueCells + x] ? height[x] + 1 : 0;
                for (int x = 0; x < OpaqueCells; x++)
                {
                    // A start further left was wider with the same height, or nothing here can beat the best.
                    if (x != 0 && height[x - 1] >= height[x] || height[x] * (OpaqueCells - x) <= best.width * best.height) continue;
                    for (int end = x, low = int.MaxValue; end < OpaqueCells && height[end] != 0; end++)
                    {
                        low = Math.Min(low, height[end]);
                        if (low * (end - x + 1) > best.width * best.height) best = new RectInt(x, y - low + 1, end - x + 1, low);
                    }
                }
            }
            return best;
        }
    }

    private static Material cellMaterial;
    private static Mesh cellMesh;
    private static CommandBuffer cellCommands;

    private static void ReleaseCellScratch()
    {
        if (cellMaterial) Object.DestroyImmediate(cellMaterial);
        if (cellMesh) Object.DestroyImmediate(cellMesh);
        cellCommands?.Release();
        cellMaterial = null;
        cellMesh = null;
        cellCommands = null;
    }

    private static RenderTexture Cells(Shader program, Texture texture)
    {
        var active = RenderTexture.active;
        var target = RenderTexture.GetTemporary(OpaqueCells, OpaqueCells, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        if (!cellMaterial || cellMaterial.shader != program)
        {
            if (cellMaterial) Object.DestroyImmediate(cellMaterial);
            cellMaterial = new Material(program) { hideFlags = HideFlags.HideAndDontSave };
        }
        if (!cellMesh)
        {
            cellMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            cellMesh.vertices = new[] { new Vector3(-1, -1), new Vector3(-1, 3), new Vector3(3, -1) };
            cellMesh.triangles = new[] { 0, 1, 2 };
        }
        cellCommands ??= new CommandBuffer();
        try
        {
            cellMaterial.SetTexture("_MainTex", texture);
            cellCommands.Clear();
            cellCommands.SetRenderTarget(target);
            cellCommands.ClearRenderTarget(false, true, Color.clear);
            cellCommands.DrawMesh(cellMesh, Matrix4x4.identity, cellMaterial);
            Graphics.ExecuteCommandBuffer(cellCommands);
        }
        finally
        {
            RenderTexture.active = active;
        }
        return target;
    }

    private static void Measure(Shape shape)
    {
        var parts = shape.Opaque;
        parts.Requested = true;
        // A smaller mip mixes texels from farther away than one neighbour.
        if (shape.Texture.mipmapCount != 1) { parts.Ready = true; return; }
        var target = Cells(opaqueProgram, shape.Texture);
        AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
        {
            RenderTexture.ReleaseTemporary(target);
            if (request.hasError) { parts.Ready = true; return; }
            var data = request.GetData<Color32>();
            if (data.Length != OpaqueCells * OpaqueCells) { parts.Ready = true; return; }
            var cells = data.ToArray();
            // The search takes about a millisecond, and the rows stay drawn until it ends.
            System.Threading.Tasks.Task.Run(() => parts.Find(i => cells[i].a == 255));
        });
    }

    // An image with different borders on all four sides, so a flipped readback fails.
    private static bool OpaqueDraws(Shader shader)
    {
        const int size = 128;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        RenderTexture target = null;
        try
        {
            var pixels = new Color32[size * size];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(0, 0, 0, (byte)(i % size is >= 8 and < 100 && i / size is >= 20 and < 120 ? 255 : 254));
            texture.SetPixels32(pixels);
            texture.Apply(false);
            target = Cells(shader, texture);
            var request = AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32);
            request.WaitForCompletion();
            if (request.hasError) return false;
            var data = request.GetData<Color32>();
            if (data.Length != OpaqueCells * OpaqueCells) return false;
            // Two texels per cell. The neighbours take one more cell on each side.
            for (int i = 0; i < data.Length; i++)
                if (data[i].a == 255 != (i % OpaqueCells is >= 5 and < 49 && i / OpaqueCells is >= 11 and < 59)) return false;
            return true;
        }
        finally
        {
            if (target) RenderTexture.ReleaseTemporary(target);
            Object.DestroyImmediate(texture);
        }
    }

    private sealed partial class View
    {
        private const int Occluders = 8, Interval = 64, GridX = 16, GridY = 9;
        // The share of the screen that a row needs to matter, and the screens of overdraw an occluder must save.
        private const float Large = .02f, Gain = 1;
        private static readonly RectInt[] FullOpaqueRect = { new(0, 0, OpaqueCells, OpaqueCells) };
        private struct Candidate { internal int Id, Rank; internal float Area; internal bool Opaque; }
        private Candidate[] candidates;
        private readonly (int Id, Shape Image)[] chosen = new (int, Shape)[Occluders];
        private readonly bool[] covered = new bool[GridX * GridY];
        private readonly Vector3[] corners = new Vector3[Occluders * OpaqueParts.Max * 4], submitted = new Vector3[Occluders * OpaqueParts.Max * 4];
        private int chosenCount, age, cornerCount, submittedCount, fullCoverRank = -1;
        private Mesh occluderMesh;
        private MeshRenderer occluders;
        private Material depthMaterial;
        private Matrix4x4 screen;
        private bool occluding, screenValid;

        private void CreateOccluders()
        {
            if (ranks == null || buffer == null) return;
            candidates = new Candidate[64];
            occluderMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            occluderMesh.MarkDynamic();
            occluderMesh.vertices = corners;
            var triangles = new int[corners.Length / 4 * 6];
            for (int i = 0, j = 0; i < corners.Length; i += 4)
                foreach (int k in new[] { 0, 1, 2, 0, 2, 3 }) triangles[j++] = i + k;
            occluderMesh.triangles = triangles;
            occluderMesh.bounds = new Bounds(default, Vector3.one * 2e10f);
            var go = new GameObject("Decoration occluders") { hideFlags = HideFlags.HideAndDontSave };
            go.AddComponent<MeshFilter>().sharedMesh = occluderMesh;
            occluders = go.AddComponent<MeshRenderer>();
            occluders.enabled = false;
            occluders.allowOcclusionWhenDynamic = false;
            occluders.shadowCastingMode = ShadowCastingMode.Off;
            occluders.receiveShadows = false;
            occluders.sharedMaterial = depthMaterial = DepthOnly();
        }

        private void DisposeOccluders()
        {
            if (occluders) { occluders.enabled = false; Object.Destroy(occluders.gameObject); }
            if (occluderMesh) Object.Destroy(occluderMesh);
            if (depthMaterial) Object.Destroy(depthMaterial);
        }

        private void ResetOcclusion()
        {
            ApplyFullCover(-1);
            Occlude(false);
        }

        private void Occlude(bool on)
        {
            if (occluding == on) return;
            occluding = on;
            occluders.enabled = on;
            for (int i = 2; i < variants.Length; i++) if (variants[i] is { } m) m.SetFloat("_Depth", on ? 1 : 0);
            foreach (var pair in layered) pair.Value.SetFloat("_Depth", on ? 1 : 0);
        }

        private void ApplyFullCover(int rank)
        {
            if (fullCoverRank == rank) return;
            fullCoverRank = rank;
            for (int i = 0; i < chunks.Length; i++) chunks[i].SetOccluded(rank >= 0 && ranks[i] < rank);
        }

        // Runs after every update of the rows. A frame without one keeps all quads, so the last occluders stay right.
        private void Occlude()
        {
            screenValid = false;
            if (occluders is null) return;
#if POTATO_PROFILE
            if (DecoGpuStats.NoOcclusion) { ResetOcclusion(); return; }
#endif
            // The page order must be the draw order.
            if (!planar) { ResetOcclusion(); return; }
            // Flush has read this camera already.
            screen = ReferenceEquals(Camera, pose.Camera) ? pose.Projection : Camera.projectionMatrix * Camera.worldToCameraMatrix;
            screenValid = true;
            if (screen.m20 != 0 || screen.m21 != 0 || screen.m22 == 0 || screen.m30 != 0 || screen.m31 != 0 || screen.m32 != 0 || screen.m33 != 1)
            {
                ResetOcclusion();
                return;
            }
            if (--age <= 0) Choose();
            cornerCount = 0;
            int coverRank = -1;
            float width = Camera.pixelWidth * .5f, height = Camera.pixelHeight * .5f;
            for (int i = 0; i < chosenCount; i++)
            {
                var (id, image) = chosen[i];
                if (Opaque(id) && ReferenceEquals(rows[id].Image, image)) Place(id, image, width, height, ref coverRank);
                else age = 0;
            }
            ApplyFullCover(coverRank);
            // Old depths would hide rows. A row over the whole view needs no depth.
            if (cornerCount == 0 || Camera.clearFlags == CameraClearFlags.Nothing) { Occlude(false); return; }
            int n = Math.Max(cornerCount, submittedCount);
            for (int i = cornerCount; i < n; i++) corners[i] = default;
            bool same = submittedCount == cornerCount;
            for (int i = 0; same && i < n; i++) same = corners[i].x == submitted[i].x && corners[i].y == submitted[i].y && corners[i].z == submitted[i].z;
            if (!same)
            {
                occluderMesh.SetVertexBufferData(corners, 0, 0, n, 0, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                Array.Copy(corners, submitted, n);
                submittedCount = cornerCount;
            }
            if (occluders.gameObject.layer != 7 && (mask & 1 << 7) != 0) occluders.gameObject.layer = 7;
            else if ((mask & 1 << 7) == 0 && occluders.gameObject.layer != 9) occluders.gameObject.layer = 9;
            DecoGpuStats.Occluders += cornerCount / 4;
            Occlude(true);
        }

        private static bool SolidFormat(Texture2D texture) => texture && texture.format == TextureFormat.RGB24;

        private bool Opaque(int id)
        {
            if (index[id] == 0 || location[id].Page == 0) return false;
            int page = location[id].Page - 1;
            // A screen copy at this depth comes before its rows and still needs everything below them.
            if (direct[page] is not { Copies: false } || copyAtSlot[page]) return false;
            ref var s = ref owner.At(id);
            if ((mask & 1 << s.Layer) == 0 || Whole(s.Color.a * s.Opacity) != 1 || s.Blend != DecorationBlendMode.None || s.Mask != MaskingType.None) return false;
            return s.Tile.x == 1 && s.Tile.y == 1 || SolidFormat(rows[id].Image?.Texture);
        }

        // Walks the large rows from front to back and keeps opaque ones that cover something new.
        private void Choose()
        {
            age = Interval;
            chosenCount = 0;
            int n = 0;
            float below = 0;
            for (int i = 0; i < used; i++)
            {
                int id = ids[i];
                ref var q = ref quads[id];
                float x = screen.m00 * q.A.x + screen.m01 * q.A.y + screen.m03, y = screen.m10 * q.A.x + screen.m11 * q.A.y + screen.m13;
                float x0 = x, x1 = x, y0 = y, y1 = y;
                Grow(q.B); Grow(q.C); Grow(q.D);
                float w = Math.Min(x1, 1) - Math.Max(x0, -1), h = Math.Min(y1, 1) - Math.Max(y0, -1), area = w * h * .25f;
                if (!(area > Large) || w < 0) continue;
                if (n == candidates.Length) Array.Resize(ref candidates, n * 2);
                candidates[n++] = new Candidate { Id = id, Rank = ranks[location[id].Page - 1], Area = area, Opaque = Opaque(id) };
                below += area;

                void Grow(in Vector3 p)
                {
                    float px = screen.m00 * p.x + screen.m01 * p.y + screen.m03, py = screen.m10 * p.x + screen.m11 * p.y + screen.m13;
                    if (px < x0) x0 = px; if (px > x1) x1 = px;
                    if (py < y0) y0 = py; if (py > y1) y1 = py;
                }
            }
            if (below < Gain) return;
            Sort(n);
            Array.Clear(covered, 0, covered.Length);
            bool measured = false;
            for (int i = 0; i < n && chosenCount < Occluders && below >= Gain; i++)
            {
                ref var c = ref candidates[i];
                below -= c.Area;
                if (!c.Opaque) continue;
                var image = rows[c.Id].Image;
                if (SolidFormat(image.Texture) && image.Opaque == null)
                    image.Opaque = new OpaqueParts { Requested = true, Ready = true, Rects = FullOpaqueRect };
                image.Opaque ??= new OpaqueParts();
                if (!image.Opaque.Requested)
                {
                    // One image per pass, so the scan never shows up as a long frame.
                    if (!measured) Measure(image);
                    measured = true;
                    age = 4;
                    continue;
                }
                if (!image.Opaque.Ready) { age = 4; continue; }
                if (image.Opaque.Rects.Length == 0) continue;
                int added = 0;
                foreach (var rect in image.Opaque.Rects) added += Cover(quads[c.Id], image, rect, false);
                if ((float)added / covered.Length * below < Gain) continue;
                foreach (var rect in image.Opaque.Rects) Cover(quads[c.Id], image, rect, true);
                chosen[chosenCount++] = (c.Id, image);
            }
        }

        private void Sort(int n)
        {
            // Insertion sort: a hundred rows at most in practice, and Array.Sort with a comparison allocates.
            for (int i = 1; i < n; i++)
            {
                var c = candidates[i];
                int j = i;
                while (j > 0 && candidates[j - 1].Rank < c.Rank) { candidates[j] = candidates[j - 1]; j--; }
                candidates[j] = c;
            }
        }

        // Grid cells with their centre inside one opaque part that no chosen row covers yet.
        private int Cover(in Quad q, Shape image, in RectInt rect, bool mark)
        {
            float ax = screen.m00 * q.A.x + screen.m01 * q.A.y + screen.m03, ay = screen.m10 * q.A.x + screen.m11 * q.A.y + screen.m13;
            float ux = screen.m00 * (q.D.x - q.A.x) + screen.m01 * (q.D.y - q.A.y), uy = screen.m10 * (q.D.x - q.A.x) + screen.m11 * (q.D.y - q.A.y);
            float vx = screen.m00 * (q.B.x - q.A.x) + screen.m01 * (q.B.y - q.A.y), vy = screen.m10 * (q.B.x - q.A.x) + screen.m11 * (q.B.y - q.A.y);
            float det = ux * vy - uy * vx;
            if (det == 0) return 0;
            float invDet = 1f / det;
            float cellsU = OpaqueCells * image.Extent.x, cellsV = OpaqueCells * image.Extent.y;
            float u0 = (rect.xMin / cellsU - image.TrimOrigin.x) / image.TrimScale.x;
            float u1 = (Math.Min(rect.xMax / cellsU, 1f) - image.TrimOrigin.x) / image.TrimScale.x;
            float v0 = (rect.yMin / cellsV - image.TrimOrigin.y) / image.TrimScale.y;
            float v1 = (Math.Min(rect.yMax / cellsV, 1f) - image.TrimOrigin.y) / image.TrimScale.y;
            if (!(u0 < u1 && v0 < v1)) return 0;
            int n = 0;
            for (int i = 0; i < covered.Length; i++)
            {
                if (covered[i]) continue;
                float x = (i % GridX + .5f) * (2f / GridX) - 1 - ax, y = (i / GridX + .5f) * (2f / GridY) - 1 - ay;
                float u = (x * vy - y * vx) * invDet, v = (y * ux - x * uy) * invDet;
                if (!(u >= u0 && u < u1 && v >= v0 && v < v1)) continue;
                n++;
                if (mark) covered[i] = true;
            }
            return n;
        }

        private void Place(int id, Shape image, float width, float height, ref int coverRank)
        {
            ref var q = ref quads[id];
            float ux = q.D.x - q.A.x, uy = q.D.y - q.A.y, vx = q.B.x - q.A.x, vy = q.B.y - q.A.y;
            float px = (screen.m00 * ux + screen.m01 * uy) * width, py = (screen.m10 * ux + screen.m11 * uy) * height;
            float sx = (screen.m00 * vx + screen.m01 * vy) * width, sy = (screen.m10 * vx + screen.m11 * vy) * height;
            float area = Math.Abs(px * sy - py * sx), u = Mathf.Sqrt(px * px + py * py), v = Mathf.Sqrt(sx * sx + sy * sy);
            // Very large quads leave too few bits for the position of a texel.
            if (!(area > 0) || u + v > 512 * (width + height)) return;
            // Two pixels inside plus relative float slack for large letterbox/vignette quads.
            float insetU = 2.5f * v / area + 1e-5f, insetV = 2.5f * u / area + 1e-5f;
            int rank = ranks[location[id].Page - 1];
            if (rank <= coverRank) return;
            float z = (1 - 2 * OccluderDepth(rank) - screen.m23) / screen.m22;
            float cellsU = OpaqueCells * image.Extent.x, cellsV = OpaqueCells * image.Extent.y;
            float ndcAx = screen.m00 * q.A.x + screen.m01 * q.A.y + screen.m03, ndcAy = screen.m10 * q.A.x + screen.m11 * q.A.y + screen.m13;
            float ndcUx = px / width, ndcUy = py / height, ndcVx = sx / width, ndcVy = sy / height;
            float ndcDet = ndcUx * ndcVy - ndcUy * ndcVx;
            int before = cornerCount;
            foreach (var rect in image.Opaque.Rects)
            {
                // The last cells of a padded texture lie beyond the quad.
                float u0 = Math.Max((rect.xMin / cellsU - image.TrimOrigin.x) / image.TrimScale.x, 0f) + insetU;
                float u1 = Math.Min((Math.Min(rect.xMax / cellsU, 1f) - image.TrimOrigin.x) / image.TrimScale.x, 1f) - insetU;
                float v0 = Math.Max((rect.yMin / cellsV - image.TrimOrigin.y) / image.TrimScale.y, 0f) + insetV;
                float v1 = Math.Min((Math.Min(rect.yMax / cellsV, 1f) - image.TrimOrigin.y) / image.TrimScale.y, 1f) - insetV;
                if (!(u0 < u1 && v0 < v1)) continue;
                if (ndcDet != 0 && CoversViewport(ndcAx, ndcAy, ndcUx, ndcUy, ndcVx, ndcVy, 1f / ndcDet, u0, u1, v0, v1))
                {
                    coverRank = rank;
                    cornerCount = before;
                    return;
                }
                corners[cornerCount++] = new Vector3(q.A.x + ux * u0 + vx * v0, q.A.y + uy * u0 + vy * v0, z);
                corners[cornerCount++] = new Vector3(q.A.x + ux * u0 + vx * v1, q.A.y + uy * u0 + vy * v1, z);
                corners[cornerCount++] = new Vector3(q.A.x + ux * u1 + vx * v1, q.A.y + uy * u1 + vy * v1, z);
                corners[cornerCount++] = new Vector3(q.A.x + ux * u1 + vx * v0, q.A.y + uy * u1 + vy * v0, z);
            }
        }

        private static bool CoversViewport(float ax, float ay, float ux, float uy, float vx, float vy,
            float invDet, float u0, float u1, float v0, float v1)
        {
            for (int c = 0; c < 4; c++)
            {
                float x = ((c & 1) == 0 ? -1f : 1f) - ax, y = ((c & 2) == 0 ? -1f : 1f) - ay;
                float u = (x * vy - y * vx) * invDet, v = (y * ux - x * uy) * invDet;
                if (!(u >= u0 && u <= u1 && v >= v0 && v <= v1)) return false;
            }
            return true;
        }
    }
}
