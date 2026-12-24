using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Managed only: no Mesh getters, native determinant calls or Color32 conversions.
public static class MeshChunkBuilder
{
    public const int VertexLimit = ushort.MaxValue;

    public sealed class Buffers
    {
        public readonly List<Vector3> Vertices = new();
        public readonly List<Vector2> UV = new(), UV2 = new();
        public readonly List<Color> Colors = new();
        public readonly List<int> Indices = new();
        internal Vector3 Min, Max;
        public Bounds Bounds => new(Min * 0.5f + Max * 0.5f, Max - Min);

        public void Clear()
        {
            Vertices.Clear();
            UV.Clear();
            UV2.Clear();
            Colors.Clear();
            Indices.Clear();
            Min = Max = default;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe bool Finite(float x) => (*(uint*)&x & 0x7f800000u) != 0x7f800000u;
    internal static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
    internal static bool Finite(Color c) => Finite(c.r) && Finite(c.g) && Finite(c.b) && Finite(c.a);

    internal static bool ValidTransform(in Matrix4x4 m)
    {
        if (m.m30 != 0 || m.m31 != 0 || m.m32 != 0 || m.m33 != 1 ||
            !Finite(m.m00) || !Finite(m.m01) || !Finite(m.m02) || !Finite(m.m03) ||
            !Finite(m.m10) || !Finite(m.m11) || !Finite(m.m12) || !Finite(m.m13) ||
            !Finite(m.m20) || !Finite(m.m21) || !Finite(m.m22) || !Finite(m.m23)) return false;
        double det = m.m00 * ((double)m.m11 * m.m22 - (double)m.m12 * m.m21)
                   - m.m01 * ((double)m.m10 * m.m22 - (double)m.m12 * m.m20)
                   + m.m02 * ((double)m.m10 * m.m21 - (double)m.m11 * m.m20);
        return det > 0;
    }

    public static bool TryAppend(Buffers dst, Matrix4x4 chunkWorldToLocal, Matrix4x4 memberLocalToWorld,
        Vector3[] vertices, Vector2[] uv, Vector2[] uv2, Color[] colors, int[] indices) =>
        uv2 != null && colors != null &&
        Append(dst, chunkWorldToLocal, memberLocalToWorld, vertices, uv, uv2, colors, indices);

    // Resolve fields by name: Unity and desktop Mono can lay out List<T> differently.
    private static class Storage<T>
    {
        internal static readonly AccessTools.FieldRef<List<T>, T[]> Items = ListFields<T>.Bind<T[]>("_items");
        private static readonly AccessTools.FieldRef<List<T>, int> Size = ListFields<T>.Bind<int>("_size");
        private static readonly AccessTools.FieldRef<List<T>, int> Version = ListFields<T>.Version;
        private static readonly bool Direct = Items != null && Size != null && Version != null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static T[] Reserve(List<T> list, int count)
        {
            if (list.Capacity < count) list.Capacity = Math.Max(count, list.Capacity * 2);
            // Stage only the new tail on unknown runtimes. Publish after all streams validate.
            return Direct ? Items(list) : new T[count];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Commit(List<T> list, T[] data, int count)
        {
            if (!Direct)
            {
                for (int i = list.Count; i < count; i++) list.Add(data[i]);
                return;
            }
            Size(list) = count;
            Version(list)++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool Identity(Matrix4x4* m)
    {
        var v = (ulong*)m;
        const ulong one = 0x3f800000;
        return BitConverter.IsLittleEndian && v[0] == one && v[2] == (one << 32) && v[5] == one &&
            v[7] == (one << 32) && (v[1] | v[3] | v[4] | v[6]) == 0;
    }

    private static bool Combine(in Matrix4x4 chunk, ref Matrix4x4 member)
    {
        if (!ValidTransform(chunk) || !ValidTransform(member)) return false;
        member = chunk * member;
        return ValidTransform(member);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool Planar(Matrix4x4* matrix, Vector3[] vertices)
    {
        // 2D affine transform with an unchanged Z axis. Translation and XY
        // coefficients are checked by the transformed points below.
        var m = (uint*)matrix;
        if ((m[2] | m[3] | m[6] | m[7] | m[8] | m[9] | m[11]) != 0 ||
            m[10] != 0x3f800000 || m[15] != 0x3f800000) return false;
        fixed (Vector3* p = vertices)
        {
            var v = (uint*)p;
            return (v[2] | v[5] | v[8] | v[11]) == 0;
        }
    }

    public static unsafe bool TryAppendQuad(Buffers dst, Matrix4x4 chunkWorldToLocal, Matrix4x4 memberLocalToWorld,
        Vector3[] vertices, Vector2[] uv, int[] indices, Color color, float opacity, Vector2 tile)
    {
        if (vertices == null || vertices.Length != 4) return false;
        color.a *= opacity;
        if (!Finite(color)) return false;
        bool flat = Identity(&chunkWorldToLocal) && Planar(&memberLocalToWorld, vertices);
        if (flat)
        {
            ref var m = ref memberLocalToWorld;
            if (!((double)m.m00 * m.m11 > (double)m.m01 * m.m10) || !Finite(m.m23)) return false;
        }
        else if (!Combine(chunkWorldToLocal, ref memberLocalToWorld)) return false;
        return Expand(dst, vertices, uv, indices, memberLocalToWorld, color, tile, flat, null, 0, 1);
    }

    // Draw validated each member's transform, tint and tile, and Initialize
    // validated the shared planar quad. Pin and publish the streams once per run.
    internal static bool BuildBatch(Buffers dst, Vector3[] vertices, Vector2[] uv, int[] indices,
        List<StaticRenderBatchModule.Member> members, int first, int end)
    {
        if (members == null || first < 0 || end <= first || end > members.Count) return false;
        var items = Storage<StaticRenderBatchModule.Member>.Items;
        return Expand(dst, vertices, uv, indices, default, default, default, true,
            items == null ? members.ToArray() : items(members), first, end);
    }

    private static unsafe bool Expand(Buffers dst, Vector3[] vertices, Vector2[] uv, int[] indices,
        in Matrix4x4 world, Color color, Vector2 tile, bool flat, StaticRenderBatchModule.Member[] members,
        int first, int end)
    {
        if (dst == null || vertices == null || vertices.Length != 4 || uv == null || uv.Length != 4 ||
            indices == null || indices.Length != 6) return false;
        int start = dst.Vertices.Count, offset = dst.Indices.Count;
        if (end - first > (VertexLimit - start) / 4 || end - first > (int.MaxValue - offset) / 6 || dst.UV.Count != start ||
            dst.Colors.Count != start || dst.UV2.Count != 0) return false;
        int vertexCount = start + 4 * (end - first), indexCount = offset + 6 * (end - first);
        // Keep the source winding. A valid index fits two bits, so adding
        // two offsets per word cannot carry across the packed pair.
        ulong i01, i23, i45;
        fixed (int* input = indices)
        {
            var pairs = (ulong*)input;
            i01 = pairs[0]; i23 = pairs[1]; i45 = pairs[2];
        }
        if (((i01 | i23 | i45) & ~0x300000003UL) != 0) return false;
        float minX = dst.Min.x, maxX = dst.Max.x, minY = dst.Min.y, maxY = dst.Max.y, minZ = dst.Min.z, maxZ = dst.Max.z;
        if (start == 0)
        {
            minX = minY = minZ = float.MaxValue;
            maxX = maxY = maxZ = float.MinValue;
        }
        var points = Storage<Vector3>.Reserve(dst.Vertices, vertexCount);
        var texcoords = Storage<Vector2>.Reserve(dst.UV, vertexCount);
        var tints = Storage<Color>.Reserve(dst.Colors, vertexCount);
        var faces = Storage<int>.Reserve(dst.Indices, indexCount);
        if (points.Length < vertexCount || texcoords.Length < vertexCount ||
            tints.Length < vertexCount || faces.Length < indexCount) return false;
        // Check the corner and UV layout once for the entire decoration run.
        bool rectangle = members != null && vertices[0].x == vertices[1].x && vertices[3].x == vertices[2].x &&
            vertices[0].y == vertices[3].y && vertices[1].y == vertices[2].y &&
            vertices[0].x <= vertices[2].x && vertices[0].y <= vertices[2].y &&
            uv[0].x == uv[1].x && uv[3].x == uv[2].x && uv[0].y == uv[3].y && uv[1].y == uv[2].y;
        fixed (Vector3* positions = points)
        fixed (Vector2* coords = texcoords)
        fixed (Color* colors = tints)
        fixed (int* triangles = faces)
        for (int k = first; k < end; k++, start += 4, offset += 6)
        {
            ref readonly var m = ref (members == null ? ref world : ref members[k].World);
            if (members != null)
            {
                ref var member = ref members[k];
                color = member.Color;
                color.a *= member.Opacity;
                tile = member.Tile;
            }
            var p = positions + start;
            var u = coords + start;
            var c = colors + start;
            if (flat)
            {
                if (m.m23 < minZ) minZ = m.m23;
                if (m.m23 > maxZ) maxZ = m.m23;
            }
            if (rectangle && m.m01 == 0 && m.m10 == 0 && m.m00 > 0 && m.m11 > 0)
            {
                float x0 = m.m00 * vertices[0].x + m.m03, x1 = m.m00 * vertices[2].x + m.m03;
                float y0 = m.m11 * vertices[0].y + m.m13, y1 = m.m11 * vertices[2].y + m.m13;
                float u0 = uv[0].x * tile.x, u1 = uv[2].x * tile.x;
                float v0 = uv[0].y * tile.y, v1 = uv[2].y * tile.y;
                if (!Finite(x0) || !Finite(x1) || !Finite(y0) || !Finite(y1) ||
                    !Finite(u0) || !Finite(u1) || !Finite(v0) || !Finite(v1)) return false;
                if (x0 < minX) minX = x0;
                if (y0 < minY) minY = y0;
                if (x1 > maxX) maxX = x1;
                if (y1 > maxY) maxY = y1;
                p[0].x = p[1].x = x0; p[2].x = p[3].x = x1;
                p[0].y = p[3].y = y0; p[1].y = p[2].y = y1;
                p[0].z = p[1].z = p[2].z = p[3].z = m.m23;
                u[0].x = u[1].x = u0; u[2].x = u[3].x = u1;
                u[0].y = u[3].y = v0; u[1].y = u[2].y = v1;
                c[0] = c[1] = c[2] = c[3] = color;
            }
            else for (int i = 0; i < 4; i++)
            {
                ref var v = ref vertices[i];
                float x, y;
                if (flat)
                {
                    p[i].x = x = m.m00 * v.x + m.m01 * v.y + m.m03;
                    p[i].y = y = m.m10 * v.x + m.m11 * v.y + m.m13;
                    p[i].z = m.m23;
                }
                else
                {
                    var point = m.MultiplyPoint3x4(v);
                    p[i] = point;
                    x = point.x;
                    y = point.y;
                    if (!Finite(point.z)) return false;
                    if (point.z < minZ) minZ = point.z;
                    if (point.z > maxZ) maxZ = point.z;
                }
                if (!Finite(x) || !Finite(y)) return false;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                u[i].x = uv[i].x * tile.x;
                u[i].y = uv[i].y * tile.y;
                if (!Finite(u[i].x) || !Finite(u[i].y)) return false;
                c[i] = color;
            }
            ulong delta = (uint)start * 0x100000001UL;
            var pairs = (ulong*)(triangles + offset);
            pairs[0] = i01 + delta;
            pairs[1] = i23 + delta;
            pairs[2] = i45 + delta;
        }
        if (!Finite(maxX - minX) || !Finite(maxY - minY) || !Finite(maxZ - minZ)) return false;
        dst.Min = new Vector3(minX, minY, minZ);
        dst.Max = new Vector3(maxX, maxY, maxZ);
        Storage<Vector3>.Commit(dst.Vertices, points, vertexCount);
        Storage<Vector2>.Commit(dst.UV, texcoords, vertexCount);
        Storage<Color>.Commit(dst.Colors, tints, vertexCount);
        Storage<int>.Commit(dst.Indices, faces, indexCount);
        return true;
    }

    private static bool Append(Buffers dst, Matrix4x4 chunk, Matrix4x4 member, Vector3[] vertices, Vector2[] uv,
        Vector2[] uv2, Color[] colors, int[] indices)
    {
        if (dst == null || vertices == null || indices == null || indices.Length == 0 || indices.Length % 3 != 0 ||
            !ValidTransform(chunk) || !ValidTransform(member)) return false;
        int count = vertices.Length, start = dst.Vertices.Count;
        if (count < 3 || count > VertexLimit - start || uv?.Length != count ||
            uv2.Length != count || colors.Length != count || (start > 0 && dst.UV2.Count == 0)) return false;
        var m = chunk * member;
        if (!ValidTransform(m)) return false;
        foreach (int index in indices)
            if ((uint)index >= (uint)count) return false;
        var min = start == 0 ? m.MultiplyPoint3x4(vertices[0]) : dst.Min;
        var max = start == 0 ? min : dst.Max;
        // Preflight the entire member. A failed append must not poison the previous run.
        for (int i = 0; i < count; i++)
        {
            var point = m.MultiplyPoint3x4(vertices[i]);
            if (!Finite(point) || !Finite(uv[i]) || !Finite(uv2[i]) || !Finite(colors[i])) return false;
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        if (!Finite(max - min)) return false;
        dst.Min = min;
        dst.Max = max;
        for (int i = 0; i < count; i++)
        {
            dst.Vertices.Add(m.MultiplyPoint3x4(vertices[i]));
            dst.UV.Add(uv[i]);
            dst.UV2.Add(uv2[i]);
            dst.Colors.Add(colors[i]);
        }
        foreach (int index in indices) dst.Indices.Add(start + index);
        return true;
    }
}

public sealed class StaticRenderBatchModule : IPotatoModule
{
    public string Id => nameof(StaticRenderBatchModule);
    public string DisplayName => "Static render batches and shared materials";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings s) => s.FloorMeshChunks || s.DecorationMeshChunks ||
        s.SharedRenderMaterials || s.EliminateNoneBlendGrabPass;

    private static readonly AccessTools.FieldRef<scrVisualDecoration, Material> original =
        AccessTools.FieldRefAccess<scrVisualDecoration, Material>("meshRendererMat");
    private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> active =
        AccessTools.FieldRefAccess<scrVisualDecoration, bool>("meshRendererEnabled");
    private static readonly AccessTools.FieldRef<scrVisualDecoration, TextureManager.CustomSprite> asset =
        AccessTools.FieldRefAccess<scrVisualDecoration, TextureManager.CustomSprite>("_sprite");
    private static readonly Dictionary<(Shader, Texture, TextureWrapMode, TextureWrapMode, FilterMode, bool), Material> pool = new();
    private static readonly List<(MeshRenderer renderer, Material source, Material shared)> leases = new();
    private static readonly List<Chunk> chunks = new();
    private static readonly List<Member> members = new();
    private static readonly HashSet<int> blocked = new();
    private static readonly Dictionary<int, int> lastAtOrder = new();
    private static readonly SpatialCullGrid.Grid footprints = new(8);
    private static readonly List<int> overlaps = new();
    private static readonly List<Material> slots = new();
    private static readonly List<MonoBehaviour> scripts = new();
    private static readonly MeshChunkBuilder.Buffers buffers = new();
    private static Shader grab, tiled;
    private static Mesh quad;
    private static Vector3[] vertices;
    private static Vector2[] uv;
    private static int[] indices;
    private static MaterialPropertyBlock block;
    private static LocalKeyword[] keywords;
    private static scrDecorationManager owner;
    private static int generation, used, leaseMarker, floorGeneration = -1;
    private static bool drawing;

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        if (ctx.Settings.SharedRenderMaterials || (ctx.Settings.DecorationMeshChunks && ctx.Settings.EliminateNoneBlendGrabPass))
            RenderCullingModule.Install(harmony);
        else RenderGuard.Install(harmony);
        Main.RenderRestoreHook += RestoreAll;
        if (!ctx.Settings.FloorMeshChunks) return;
        HarmonyMethod Hook(string name) => new(typeof(StaticRenderBatchModule), name) { priority = Priority.First };
        var floor = typeof(scrFloor);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(FloorMesh), "UpdateAllRequired", Type.EmptyTypes),
            postfix: Hook(nameof(InspectFloors)));
        foreach (string name in new[] { "LightUp", "Reset", "ResetToLevelStart", "UpdateAngle", "SetTrackStyle",
            "SetSortingOrder", "SetRotation", "SetOpacity", "SetColor", "ColorFloor", "SetToRandomColor",
            "SetTileColor", "UpdateMultitapTexture", "SetIconSprite", "SetIconOutlineSprite", "SetIconFlipped",
            "SetIconColor", "SetIconAngle", "SetIconScale", "UpdateCommentGlow", "MoveToBack", "MoveBackBy" })
            harmony.Patch(AccessTools.DeclaredMethod(floor, name), prefix: Hook(nameof(FloorWriter)));
        foreach (var method in new[] {
            AccessTools.DeclaredMethod(typeof(FloorRenderer), "SetMaterial", new[] { typeof(Material) }),
            AccessTools.DeclaredMethod(typeof(FloorRenderer), "SetFlash", new[] { typeof(float) }),
            AccessTools.DeclaredMethod(typeof(FloorRenderer), "TweenFlash", new[] { typeof(float), typeof(float), typeof(string) }),
            AccessTools.DeclaredMethod(typeof(FloorMeshRenderer), "set_color", new[] { typeof(Color) }),
            AccessTools.DeclaredMethod(typeof(FloorMesh), "set_meshChanged", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(ffxChangeTrack), "PrepFloor", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(ffxLightBridge), "Start", Type.EmptyTypes)
        }) harmony.Patch(method, prefix: Hook(nameof(Invalidate)));
        foreach (var effect in new[] { typeof(ffxMoveFloorPlus), typeof(ffxRecolorFloorPlus), typeof(ffxFloorAppearPlus),
            typeof(ffxFloorDisappearPlus), typeof(ffxLightBridge) })
            harmony.Patch(AccessTools.DeclaredMethod(effect, "StartEffect", new[] { typeof(scrPlanet) }), prefix: Hook(nameof(Invalidate)));
    }

    private static void InspectFloors()
    {
        if (VirtualTileRuntime.Active || VirtualEditor.Busy) return;
        if (floorGeneration == LevelLifecycle.FloorGeneration || !Main.Settings.EnableTelemetry || !Main.Settings.RenderTelemetry ||
            !RenderGuard.Gameplay() || ADOBase.controller.camy.enableCustomFPS || ADOBase.lm == null ||
            ADOBase.lm.listFloors is not { Count: > 0 } floors) return;
        floorGeneration = LevelLifecycle.FloorGeneration;
        var shader = Shader.Find("ADOFAI/FloorMesh");
        var groups = new Dictionary<(int, int, int), (Material mat, int count)>();
        foreach (var f in floors)
        {
            if (f == null || f.isFake || f.isportal || f.isCustomPortal || f.freeroam || f.freeroamGenerated ||
                f.hasConditionalChange || f.isTweening || f.isFading || f.isChangingGlowMult || f.moveTweens.Count != 0 ||
                f.plusEffects.Count != 0 || f.tapsNeeded != 1 || f.holdLength >= 0 || f.holdRenderer != null ||
                (f.prevfloor != null && f.prevfloor.holdLength >= 0) || (f.nextfloor != null && f.nextfloor.holdLength >= 0) ||
                f.hasLit || f.floorIcon != FloorIcon.None || f.specialColorPulse != TrackColorPulse.None ||
                f.specialColorType != TrackColorType.Single || f.floorRenderer is not FloorMeshRenderer mesh ||
                mesh.renderer == null || !mesh.renderer.enabled) continue;
            PotatoStats.RenderCandidates++;
            var r = mesh.renderer;
            if (mesh.material == null || mesh.material != r.sharedMaterial || mesh.material.shader != shader || r.HasPropertyBlock())
            {
                PotatoStats.RenderRejectShader++;
                continue;
            }
            var key = (r.gameObject.layer, r.sortingLayerID, r.sortingOrder);
            if (!groups.TryGetValue(key, out var run)) groups.Add(key, (mesh.material, 1));
            // Require material identity, including private random _UV2Offset, icons and every style uniform.
            else if (run.mat == mesh.material) groups[key] = (run.mat, run.count + 1);
            else PotatoStats.RenderRejectShader++;
        }
        foreach (var group in groups.Values)
            if (group.count == 1) PotatoStats.RenderRejectOrder++;
        // Even an exact uniform match cannot replace the main renderer. Its visibility
        // messages and the independent topGlow ToggleVisible both drive scrFloor.enabled.
        // Keep the original registered and drawing; no synthetic visibility callbacks.
    }

    private static void FloorWriter(scrFloor __instance) => BeforeFloorChange(__instance);
    internal static void BeforeFloorChange(scrFloor floor) => Invalidate();
    internal static void BeforeImageChange(scrVisualDecoration image) => Invalidate();
    private static void Invalidate()
    {
        // Restore the entire camera transaction before a writer can observe a partial run.
        if (drawing) RestoreAll();
    }

    internal static void RestoreAll()
    {
        drawing = false;
        while (used > 0)
        {
            var chunk = chunks[--used];
            if (chunk.Renderer != null) chunk.Renderer.enabled = false;
        }
        RenderCullingModule.Restore();
        foreach (var lease in leases)
        {
            var r = lease.renderer;
            if (r == null) continue;
            if (ReferenceEquals(lease.shared, null))
            {
                if (!r.forceRenderingOff) continue;
                r.forceRenderingOff = false;
            }
            else
            {
                // Only remove our own block if a late writer has taken the renderer.
                r.GetPropertyBlock(block);
                if (block.GetFloat(leaseMarker) == 1) r.SetPropertyBlock(null);
                if (r.sharedMaterial == lease.shared) r.sharedMaterial = lease.source;
            }
            PotatoStats.RenderRestores++;
        }
        leases.Clear();
    }

    public void OnResetCaches()
    {
        RestoreAll();
        floorGeneration = -1;
        if (!RenderGuard.Active<StaticRenderBatchModule>()) Main.RenderRestoreHook -= RestoreAll;
        Release();
        RenderGuard.ResetLevel();
        if (RenderGuard.Active<StaticRenderBatchModule>() || RenderGuard.Active<RenderCullingModule>()) RenderGuard.CheckOwners();
    }

    private static void Release()
    {
        foreach (var chunk in chunks)
        {
            if (chunk.Renderer != null) Object.Destroy(chunk.Renderer.gameObject);
            if (chunk.Mesh != null) Object.Destroy(chunk.Mesh);
            if (chunk.Back != null) Object.Destroy(chunk.Back);
        }
        foreach (var mat in pool.Values)
            if (mat != null) Object.Destroy(mat);
        chunks.Clear();
        pool.Clear();
        members.Clear();
        lastAtOrder.Clear();
        scripts.Clear();
        slots.Clear();
        footprints.Clear();
        grab = tiled = null;
        quad = null;
        owner = null;
        block = null;
    }

    private static bool Initialize(scrDecorationManager manager)
    {
        if (owner != manager || generation != LevelLifecycle.DecorationGeneration)
        {
            Release();
            owner = manager;
            generation = LevelLifecycle.DecorationGeneration;
            if (Application.unityVersion != "6000.3.25f1" || SystemInfo.graphicsDeviceType is not
                (GraphicsDeviceType.OpenGLCore or GraphicsDeviceType.Vulkan)) return false;
            var shader = Shader.Find("Hidden/BlendModes/VisualDeco/Grab");
            var mesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            if (shader == null || !shader.isSupported || mesh == null || !mesh.isReadable ||
                mesh.vertexCount != 4 || mesh.subMeshCount != 1 || mesh.GetTopology(0) != MeshTopology.Triangles) return false;
            vertices = mesh.vertices;
            indices = mesh.triangles;
            uv = mesh.uv;
            if (indices.Length != 6 || uv.Length != 4) return false;
            foreach (var p in vertices)
                if (Math.Abs(p.x) != 0.5f || Math.Abs(p.y) != 0.5f || p.z != 0) return false;
            for (int i = 0; i < 6; i += 3)
            {
                var a = vertices[indices[i]];
                if (Vector3.Cross(vertices[indices[i + 1]] - a, vertices[indices[i + 2]] - a).z >= 0) return false;
            }
            quad = mesh;
            leaseMarker = Shader.PropertyToID("_PotatoMaterialLease");
            keywords = shader.keywordSpace.keywords;
            tiled = Shader.Find("ADOFAI/TiledSpriteWithGap");
            grab = shader;
        }
        if (grab == null || quad == null || grab != scrDecorationManager.visualDecoShader) return false;
        foreach (var k in keywords)
            if (k.name.StartsWith("BLENDMODES_MODE_", StringComparison.Ordinal) && Shader.IsKeywordEnabled(k.name)) return false;
        return true;
    }

    internal struct Member
    {
        internal MeshRenderer Renderer;
        internal Material Original;
        internal Texture2D Texture;
        internal Matrix4x4 World;
        internal Vector2 Tile;
        internal Color Color;
        internal float Opacity;
        internal int Order, Previous;
        internal bool Smooth, Batch;
    }

    private static bool Read(scrVisualDecoration d, MeshRenderer r, int order, out Member member)
    {
        member = default;
        if (d.manager != owner || owner.imageHolder == null || owner.imageHolder != ADOBase.customLevel.imgHolder ||
            !active(d) || !d.meshRendererObj.activeInHierarchy || d.meshRendererObj != r.gameObject ||
            d.spriteRenderer.maskInteraction != SpriteMaskInteraction.None || d.spriteMask == null || d.spriteMask.enabled ||
            d.spriteAlphaMask == null || d.spriteAlphaMask.targetTag != "NO TAG" || d.alphaMaskCache is { Count: > 0 } ||
            d.blendModeEffect == null || d.meshBlendModeEffect == null || d.blendModeEffect.enabled || d.meshBlendModeEffect.enabled ||
            r.forceRenderingOff || r.HasPropertyBlock() || r.isPartOfStaticBatch || r.additionalVertexStreams != null ||
            r.subMeshStartIndex != 0 || r.GetComponentInParent<SortingGroup>() != null || r.LODGroup != null ||
            !r.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh != quad ||
            r.rendererPriority != 0 || r.lightmapIndex is not (-1 or 65535) || r.realtimeLightmapIndex is not (-1 or 65535) ||
            r.shadowCastingMode != ShadowCastingMode.On || !r.receiveShadows || r.renderingLayerMask != 1 ||
            r.lightProbeUsage != LightProbeUsage.BlendProbes || r.reflectionProbeUsage != ReflectionProbeUsage.BlendProbes ||
            r.probeAnchor != null || r.lightProbeProxyVolumeOverride != null) return false;
        r.GetComponents(scripts);
        foreach (var script in scripts)
            if (script == null || script != d.meshBlendModeEffect) return false;
        r.GetSharedMaterials(slots);
        var mat = original(d);
        var source = asset(d);
        if (slots.Count != 1 || mat == null || slots[0] != mat || mat.shader != grab || mat.renderQueue != 3000 ||
            mat.enableInstancing || mat.passCount is < 1 or > 2 || source?.sprite == null || source.sprite != d.spriteRenderer.sprite ||
            source.texture == null || source.texture != source.sprite.texture || source.texture.isReadable || source.texture.streamingMipmaps ||
            mat.GetTexture(ShaderPropertyIds.MainTex) != source.texture || !mat.mainTextureScale.Equals(Vector2.one) ||
            !mat.mainTextureOffset.Equals(Vector2.zero) ||
            !r.transform.localScale.Equals(new Vector3(source.texture.width / 100f, source.texture.height / 100f, 1))) return false;
        // SetBlendMode(None) creates a default material without explicitly enabling NO_BLENDMODE.
        foreach (var k in keywords)
            if (k.name != "NO_BLENDMODE" && mat.IsKeywordEnabled(k)) return false;
        var tile = new Vector4(d.repeatX, d.repeatY, 0, 0);
        if (!MeshChunkBuilder.Finite(d.color) || !MeshChunkBuilder.Finite(d.opacity) ||
            !MeshChunkBuilder.Finite(d.repeatX) || !MeshChunkBuilder.Finite(d.repeatY) ||
            !mat.GetColor(ShaderPropertyIds.Color).Equals(d.color) || mat.GetFloat(ShaderPropertyIds.Opacity) != d.opacity ||
            !mat.GetVector(ShaderPropertyIds.Tile).Equals(tile)) return false;
        member = new Member {
            Renderer = r, Original = mat, Texture = source.texture, World = r.localToWorldMatrix,
            Color = d.color, Opacity = d.opacity, Tile = tile, Order = order, Smooth = d.smoothing
        };
        return true;
    }

    private static Material Pooled(Shader shader, in Member m)
    {
        var t = m.Texture;
        var key = (shader, (Texture)t, t.wrapModeU, t.wrapModeV, t.filterMode, m.Smooth);
        if (pool.TryGetValue(key, out var mat)) return mat;
        mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        pool.Add(key, mat);
        mat.mainTexture = t;
        if (shader == grab) mat.EnableKeyword("NO_BLENDMODE");
        if (shader == tiled)
        {
            // resources.assets 2715: straight-alpha, LEqual, ZWrite Off. Zero gaps
            // preserve the original fragment-stage fract(), including clamp seams.
            mat.SetFloat("_GapX", 0);
            mat.SetFloat("_GapY", 0);
            mat.SetFloat("_TileX", 1);
            mat.SetFloat("_TileY", 1);
        }
        return mat;
    }

    private static void Share(in Member m)
    {
        var shared = Pooled(grab, m);
        block ??= new MaterialPropertyBlock();
        block.Clear();
        block.SetFloat(leaseMarker, 1);
        block.SetColor(ShaderPropertyIds.Color, m.Color);
        block.SetFloat(ShaderPropertyIds.Opacity, m.Opacity);
        block.SetVector(ShaderPropertyIds.Tile, new Vector4(m.Tile.x, m.Tile.y, 0, 0));
        leases.Add((m.Renderer, m.Original, shared));
        m.Renderer.sharedMaterial = shared;
        m.Renderer.SetPropertyBlock(block);
    }

    private sealed class Chunk
    {
        internal Mesh Mesh, Back;
        private MeshFilter filter;
        internal MeshRenderer Renderer;
        private Member[] previous = Array.Empty<Member>();
        private int count;
        private static readonly AccessTools.FieldRef<List<Member>, Member[]> Items = ListFields<Member>.Bind<Member[]>("_items");

        private static bool Same(in Member a, in Member b) => a.World.Equals(b.World) &&
            a.Color.Equals(b.Color) && a.Opacity == b.Opacity && a.Tile.Equals(b.Tile);

        internal bool Prepare(int first, int end)
        {
            var source = Items == null ? null : Items(members);
            bool same = count == end - first && Renderer != null && Mesh != null;
            for (int i = first; same && i < end; i++)
                same = source == null ? Same(previous[i - first], members[i]) : Same(previous[i - first], source[i]);
            if (same) return true;
            if (count > end - first) Array.Clear(previous, end - first, count - (end - first));
            count = 0;
            buffers.Clear();
            if (!MeshChunkBuilder.BuildBatch(buffers, vertices, uv, indices, members, first, end)) return false;
            if (Renderer == null)
            {
                var go = new GameObject("Static decoration chunk") { hideFlags = HideFlags.HideAndDontSave };
                Renderer = go.AddComponent<MeshRenderer>();
                Renderer.enabled = false;
                Renderer.allowOcclusionWhenDynamic = false;
                Mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                filter = go.AddComponent<MeshFilter>();
                filter.sharedMesh = Mesh;
            }
            else
            {
                if (!Back) Back = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                (Mesh, Back) = (Back, Mesh);
                filter.sharedMesh = Mesh;
            }
            Mesh.Clear();
            Mesh.SetVertices(buffers.Vertices);
            Mesh.SetUVs(0, buffers.UV);
            Mesh.SetColors(buffers.Colors);
            Mesh.SetTriangles(buffers.Indices, 0, false);
            var bounds = buffers.Bounds;
            bounds.extents = Vector3.Max(buffers.Max - bounds.center, bounds.center - buffers.Min) + Vector3.one * .001f;
            Mesh.bounds = bounds;
            if (previous.Length < end - first) previous = new Member[end - first];
            members.CopyTo(first, previous, 0, end - first);
            count = end - first;
            return true;
        }
    }

    private static bool Batch(int first, int end)
    {
        if (used == chunks.Count) chunks.Add(new Chunk());
        var chunk = chunks[used];
        if (!chunk.Prepare(first, end)) return false;
        var m = members[first];
        var r = chunk.Renderer;
        r.gameObject.layer = m.Renderer.gameObject.layer;
        r.sortingLayerID = m.Renderer.sortingLayerID;
        r.sortingOrder = m.Order;
        r.sharedMaterial = Pooled(tiled, m);
        if (r.sharedMaterial.passCount != 1 || r.sharedMaterial.renderQueue != 3000) return false;
        used++;
        for (int i = first; i < end; i++)
        {
            var source = members[i].Renderer;
            leases.Add((source, null, null));
            source.forceRenderingOff = true;
        }
        r.enabled = true;
        RenderCullingModule.Cull(r, false);
        PotatoStats.RenderChunks++;
        PotatoStats.RenderMembers += end - first;
        PotatoStats.GrabPassesEliminated += end - first;
        return true;
    }

    internal static void Draw(Camera camera, float padding, bool cull)
    {
        var manager = ADOBase.controller.decorationManager;
        var all = manager.allDecorations;
        if (!DecorationRuntimeFastPathModule.ShouldScan(all.Count)) return;
        var s = Main.Settings;
        bool owned = RenderGuard.Active<StaticRenderBatchModule>();
        bool share = owned && s.SharedRenderMaterials;
        bool batch = owned && s.DecorationMeshChunks && s.EliminateNoneBlendGrabPass;
        if ((!share && !batch && !cull) || all.Count == 0 || !Initialize(manager)) return;
        drawing = true;
        members.Clear();
        blocked.Clear();
        lastAtOrder.Clear();
        var view = camera.worldToCameraMatrix;
        var projection = camera.projectionMatrix;
        // Off-axis views can project disjoint XY boxes onto the same pixels.
        bool closed = view.m02 == 0 && view.m12 == 0 && view.m22 < 0 && view.m00 * view.m11 > view.m01 * view.m10 &&
            projection.m02 == 0 && projection.m12 == 0 && projection.m01 == 0 && projection.m10 == 0 &&
            projection.m00 > 0 && projection.m11 > 0 && MeshChunkBuilder.Finite(padding);
        bool substitute = batch && tiled != null && tiled.isSupported && QualitySettings.activeColorSpace == ColorSpace.Gamma &&
            camera.orthographic && !camera.stereoEnabled && !GL.invertCulling;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] is not scrVisualDecoration d || d == null || d.meshRenderer == null)
            {
                // Text canvases, fake floors, particles and prefabs can interleave.
                closed = false;
                continue;
            }
            var r = d.meshRenderer;
            int order = r.sortingOrder;
            if (d.spriteRenderer == null || d.spriteRenderer.enabled || d.syncFloorDepth)
            {
                closed = false;
                continue;
            }
            int layer = r.gameObject.layer;
            // Exclude serialized Bg orders down to -175, Default up to 200, UI and overflow ties.
            bool sorted = closed && ((layer == 9 && r.sortingLayerID == 1320933907 && order is < -175 and > short.MinValue) ||
                                    (layer == 7 && r.sortingLayerID == 0 && order is > 200 and < 32766));
            // Most images at the default depth cannot be reordered. Skip the expensive
            // shader and component checks unless a cull is also possible.
            if ((!sorted || (!batch && !share)) && (!cull || (d.scaleVec.x != 0 && d.scaleVec.y != 0 &&
                !RenderCullingModule.Outside(r.bounds))))
            {
                blocked.Add(order);
                if (share || batch) PotatoStats.RenderRejectOrder++;
                continue;
            }
            if ((camera.cullingMask & (1 << layer)) == 0 || !DecorationRuntimeFastPathModule.Clean(d))
            {
                blocked.Add(order);
                continue;
            }
            PotatoStats.RenderCandidates++;
            if (!Read(d, r, order, out var m))
            {
                blocked.Add(order);
                PotatoStats.RenderRejectShader++;
                continue;
            }
            var w = m.World;
            bool collapsed = (d.scaleVec.x == 0 && w.m00 == 0 && w.m10 == 0 && w.m20 == 0) ||
                             (d.scaleVec.y == 0 && w.m01 == 0 && w.m11 == 0 && w.m21 == 0);
            if (cull && RenderCullingModule.Cull(r, collapsed)) continue;
            if (!batch && !share) continue;
            if (!sorted)
            {
                blocked.Add(order);
                PotatoStats.RenderRejectOrder++;
                continue;
            }
            var bounds = r.bounds;
            if (!SpatialCullGrid.Valid(bounds) || !MeshChunkBuilder.ValidTransform(w))
            {
                blocked.Add(order);
                PotatoStats.RenderRejectShader++;
                continue;
            }
            m.Previous = lastAtOrder.TryGetValue(order, out int previous) ? previous : -1;
            lastAtOrder[order] = members.Count;
            // 2715 is Cull Off; accept only front-facing XY quads. Preserve
            // alpha multiplication order when both factors would require rounding.
            m.Batch = substitute && w.m20 == 0 && w.m21 == 0 && w.m22 > 0 && w.m02 == 0 && w.m12 == 0 &&
                m.Opacity is >= 0 and <= 1 && m.Color.a is >= 0 and <= 1 &&
                (m.Color.a == 1 || m.Opacity == 1) && ExactTile(m.Tile.x) && ExactTile(m.Tile.y);
            members.Add(m);
        }
        // A material swap can reorder ties too. Test only members at the same
        // order and stop at the first overlap, even for MPB-only sharing.
        if (closed)
            foreach (var pair in lastAtOrder)
            {
                if (members[pair.Value].Previous < 0 || blocked.Contains(pair.Key)) continue;
                footprints.Clear();
                for (int k = pair.Value; k >= 0; k = members[k].Previous)
                {
                    var b = members[k].Renderer.bounds;
                    var area = new Bounds(new Vector3(b.center.x, b.center.y, 0),
                        new Vector3(b.size.x + 2 * padding, b.size.y + 2 * padding, 0));
                    footprints.Query(area, overlaps);
                    if (overlaps.Count != 0) { blocked.Add(pair.Key); break; }
                    footprints.Upsert(k, area);
                }
            }
        for (int i = 0; i < members.Count;)
        {
            var m = members[i];
            if (!closed || blocked.Contains(m.Order))
            {
                PotatoStats.RenderRejectOrder++;
                i++;
                continue;
            }
            int end = i + 1;
            if (m.Batch)
                while (end < members.Count && end - i < MeshChunkBuilder.VertexLimit / 4 && members[end].Batch && members[end].Order == m.Order &&
                    members[end].Texture == m.Texture && members[end].Smooth == m.Smooth) end++;
            if (end - i >= 2 && Batch(i, end)) { i = end; continue; }
            if (batch && (!m.Batch || end - i >= 2)) PotatoStats.RenderRejectShader += end - i;
            if (share)
                for (int j = i; j < end; j++) Share(members[j]);
            i = end;
        }
    }

    // Power-of-two scaling commutes with interpolation. Other multipliers can
    // move a fragment across the shader's fract seam; keep those draws native.
    private static bool ExactTile(float x) => x is 0.125f or 0.25f or 0.5f or 1 or 2 or 4 or 8 or 16 or 32 or 64 or 128 or 256;
}
