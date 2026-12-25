using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using ADOFAI;
using UnityEngine;
using State = Potato.VirtualDrawBuffers.State;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

// Floors that no event moves. A leaf of them becomes a page only after it stays in view. Until then
// its floors are culled one by one and the few on screen are drawn in strips.
internal sealed partial class VirtualFloorRenderer
{
    private struct Visit { internal int Frame, Streak, Pass; }

    private const int Stay = 3;
    private bool weaving;
    private bool[] fixedLeaves;
    private Visit[] visits;
    private readonly int[] near = new int[BoundsHierarchy.LeafSize];
    // The last leaf that Near culled for the per-floor traversal.
    private readonly ulong[] nearBits = new ulong[BoundsHierarchy.LeafSize / 64];
    private int nearLeaf, nearPass;
    private readonly float[] alphas = new float[BoundsHierarchy.LeafSize];
    // Reused, because clearing or copying these large structs costs more than filling them.
    private TilePose wovenPose;
    private FloorSample wovenFloor;
    private State wovenState;
    private double settled;
    // Floors that strips lit in this frame and the one before. The first frame off screen still advances their light.
    private int[] exposed = new int[256], exposedBefore = new int[256];
    private int exposedCount, beforeCount, exposedFrame;

    // Farthest that a body or light reaches from its floor. Zero until every shape is known.
    private float radius;
    private int radiusEpoch;
    private Vector2 radiusSize;
    private float Radius => radiusEpoch == templates.Epoch && radiusSize.Equals(dimensions) ? radius : 0;

    // A burst meets dozens of new shapes in one frame, and one costs as much as twenty cached floors.
    private void WarmShapes(int count, Vector2 size)
    {
        var shapes = fixedLeaves != null ? store.Shapes(FloorTemplateCache.Capacity) : null;
        float far = Reach(top.Mesh == null ? default : top.Mesh.Bounds, top.Local);
        for (int i = 0; i < (shapes?.Count ?? count); i++)
        {
            int id = shapes?[i] ?? i;
            var mesh = WarmShape(templates, id, size, out float width, out float length);
            if (mesh == null) continue;
            // Emit replaces a broken shape by a square.
            far = Math.Max(far, mesh.Valid ? Reach(mesh.Bounds, Matrix4x4.identity) : 2 * (Math.Max(width, length) + .11f));
        }
        radius = shapes != null && shapes.Count < FloorTemplateCache.Capacity && float.IsFinite(far) ? far * 1.001f + .01f : 0;
        radiusEpoch = templates.Epoch;
        radiusSize = size;
    }

    private Template WarmShape(FloorTemplateCache cache, int id, Vector2 size, out float width, out float length)
    {
        store.Read(id, out var floor);
        var style = store.InitialStyle(id);
        Dimensions(size, floor, style, out width, out length);
        return width > 0 && length > 0 && float.IsFinite(width + length) ? BodyTemplate(cache, floor, style, width, length, true) : null;
    }

    // Shapes for the next Play in the open editor. A Play borrows them, and its end returns them.
    private static FloorTemplateCache warmed;

    // Another mod's geometry can change without a trace in the cache, so such shapes never outlive their attempt.
    private static bool StockShapes() => Array.TrueForAll(typeof(FloorMesh).GetMethods(BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly), RenderGuard.Exclusive);

    private static FloorTemplateCache TakeWarmed()
    {
        var result = warmed;
        warmed = null;
        return result != null && StockShapes() ? result : new FloorTemplateCache();
    }

    private void KeepWarmed()
    {
        if (editor != null) warmed = null;
        else if (templates != null) warmed = EditorSession.Current != null ? templates : null;
    }

    // Builds the shapes that WarmShapes needs, a few milliseconds a frame, while the editor is idle.
    internal IEnumerator WarmAhead()
    {
        if (warmed != null || !StockShapes()) yield break;
        var source = store;
        var search = Task.Run(() =>
        {
            // An edit can change the store meanwhile. Play finds its own shapes, so a wrong list only costs time.
            try { return source.StaticTrack ? null : source.Shapes(FloorTemplateCache.Capacity); }
            catch (Exception) { return null; }
        });
        while (!search.IsCompleted) yield return null;
        if (search.Result == null || warmed != null || store != source) yield break;
        var cache = warmed = new FloorTemplateCache();
        cache.BeginPass();
        var size = ADOBase.controller.baseFloorDimensions;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (int id in search.Result)
        {
            if (id >= source.Count) yield break;
            WarmShape(cache, id, size, out _, out _);
            if (watch.ElapsedMilliseconds < 4) continue;
            yield return null;
            if (warmed != cache || store != source) yield break;
            watch.Restart();
        }
    }

    private static float Reach(in Bounds bounds, in Matrix4x4 local)
    {
        Box(bounds, local, out var center, out var extent);
        return center.magnitude + extent.magnitude;
    }

    private void FindFixedLeaves()
    {
        fixedLeaves = editor == null && !staticTrack ? store.FixedLeaves() : null;
        visits = fixedLeaves == null ? null : new Visit[fixedLeaves.Length];
    }

    private bool Fixed(int id) => fixedLeaves != null && fixedLeaves[id / BoundsHierarchy.LeafSize];

    // Strips draw this floor's leaf in this pass.
    private bool Woven(int id) => weaving && (tree.FullDetail ?
        visits[id / BoundsHierarchy.LeafSize].Pass == lightPass : fixedLeaves[id / BoundsHierarchy.LeafSize]);

    // True leaves the range to pages.
    private bool Stays(int first, int end, int frame, ref int built)
    {
        ref var visit = ref visits[first / BoundsHierarchy.LeafSize];
        if (visit.Frame != frame)
        {
            visit.Streak = visit.Frame == frame - 1 ? visit.Streak + 1 : 1;
            visit.Frame = frame;
        }
        if (instances.Resident(first, end)) return true;
        // Build one page a frame. A page has one sorting order, so it cannot hold a 16-bit wrap.
        int low = Expected(end - 1), high = Expected(first) + 10;
        if (visit.Streak >= Stay && built == 0 && unchecked((short)high - (short)low) == high - low && instances.Room(frame))
        {
            built++;
            return true;
        }
        visit.Pass = lightPass;
        return false;
    }

    private void WeaveLeaf(int first, int end, double song, double clock)
    {
        int n = store.Near(first, end, tree.Frustum, near, Radius);
        int shown = 0;
        FloorGpuStats.Visited += n;
        for (int i = 0; i < n; i++)
        {
            int id = near[i];
            float alpha = store.StaticAlpha(id, song, clock, settled);
            if (alpha <= 0 && id != VirtualTileRuntime.PortalId && !lights.ContainsKey(id)) continue;
            // Generate the stream forward once. Painter order would seek for every floor.
            offsetsBySlot[id - first] = FloorTextureOffsets.Get(id);
            alphas[shown] = alpha;
            near[shown++] = id;
        }
        for (int i = shown - 1; i >= 0; i--)
            if (!(alphas[i] > 0) || !EmitWoven(near[i], alphas[i], (float)song)) EmitFixed(near[i], false, song, clock);
    }

    private bool Near(int id)
    {
        int leaf = id / BoundsHierarchy.LeafSize, first = leaf * BoundsHierarchy.LeafSize;
        if (nearLeaf != leaf || nearPass != lightPass)
        {
            nearLeaf = leaf;
            nearPass = lightPass;
            Array.Clear(nearBits, 0, nearBits.Length);
            int n = store.Near(first, Math.Min(first + BoundsHierarchy.LeafSize, store.Count), tree.Frustum, near, Radius);
            for (int i = 0; i < n; i++)
            {
                nearBits[(near[i] - first) >> 6] |= 1UL << (near[i] - first);
                offsetsBySlot[near[i] - first] = FloorTextureOffsets.Get(near[i]);
            }
        }
        return (nearBits[(id - first) >> 6] & 1UL << (id - first)) != 0;
    }

    // Emit for a floor of a fixed leaf at full detail. False when it needs the general code.
    private bool EmitWoven(int id, float alpha, float song)
    {
        if (id == VirtualTileRuntime.PortalId || !float.IsFinite(alpha)) return false;
        ref var pose = ref wovenPose;
        ref var floor = ref wovenFloor;
        store.FillStatic(id, alpha, ref pose);
        store.ReadShape(id, ref floor);
        if (!Drawable(pose) || !float.IsFinite(pose.Glow) || pose.TextureId >= 0) return false;
        pose.UV2Offset = pose.Style == TrackStyle.Standard ? offsetsBySlot[id % BoundsHierarchy.LeafSize] : default;
        Dimensions(dimensions, floor, pose.Style, out float width, out float length);
        if (!(width > 0 && length > 0) || !float.IsFinite(width + length)) return false;
        var mesh = BodyTemplate(floor, pose.Style, width, length, true);
        if (!mesh.Valid) return false;
        var matrix = Transform(pose);
        bool body = Box(mesh.Bounds, matrix, out var center, out var extent) &&
            (tree.Frustum.Contains(center) || tree.Frustum.Project(new Bounds(center, 2 * extent), out _));
        bool light = top.Mesh != null && Visible(top.Layer) && (VirtualTileRuntime.Pool == null || lastStyle == TileFlashStyle.AlwaysOn ||
            lastStyle != TileFlashStyle.AlwaysBlack && Lit(id)) && !LightPacked(id);
        Matrix4x4 glow = default;
        Vector3 glowCenter = default, glowExtent = default;
        if (light)
        {
            glow = matrix * top.Local;
            light = Box(top.Mesh.Bounds, glow, out glowCenter, out glowExtent) &&
                (tree.Frustum.Contains(glowCenter) || tree.Frustum.Project(new Bounds(glowCenter, 2 * glowExtent), out _));
        }
        var color = LightColor(pose.Opacity, pose.Glow);
        if (top.Mesh != null)
        {
            bool seen = lights.TryGetValue(id, out var state);
            if (seen || body || light)
            {
                if (state.Once(lightPass)) state.Sample(top.Initial, activeFrame, body || light, false, pose.Opacity, pose.Glow);
                lights[id] = state;
                color = state.Top;
                if (body || light) Expose(id);
            }
        }
        if (body)
        {
            BodyPaint(floor, pose, floorLayer, song, null, 0, out wovenState);
            if (AppendBody(mesh, matrix, wovenState, id, center, extent)) LastBodiesDrawn++;
            else LodEngaged = true;
        }
        if (light && color.a != 0) AddGlow(top, glow, color, pose.Order + 10, id, true);
        return true;
    }

    private void EmitFixed(int id, bool priority, double song, double clock)
    {
        FloorSample floor;
        if (id != VirtualTileRuntime.PortalId && store.ReadStatic(id, song, clock, out var pose))
        {
            if (!(pose.Opacity > 0) && !lights.ContainsKey(id)) return;
            store.Read(id, out floor);
            pose.Top = pose.Bottom = VirtualTileRuntime.Pool == null || lastStyle == TileFlashStyle.AlwaysOn ||
                lastStyle != TileFlashStyle.AlwaysBlack && Lit(id);
            if (pose.Style == TrackStyle.Standard) pose.UV2Offset = offsetsBySlot[id % BoundsHierarchy.LeafSize];
        }
        else
        {
            sampler(id, song, out floor, out pose);
            FloorGpuStats.Sampled++;
        }
        Emit(floor, pose, priority, (float)song);
    }

    private void Expose(int id)
    {
        if (exposedCount == exposed.Length) Array.Resize(ref exposed, exposedCount * 2);
        exposed[exposedCount++] = id;
    }

    private void BeginExposure(int frame)
    {
        if (exposedFrame == frame) return;
        (exposed, exposedBefore) = (exposedBefore, exposed);
        beforeCount = exposedFrame == frame - 1 ? exposedCount : 0;
        exposedCount = 0;
        exposedFrame = frame;
    }

    // The per-floor path tests every floor of a visible leaf. Only a floor that was just on screen can change its light.
    private void LeaveScreen(double song)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            var ids = pass == 0 ? exposedBefore : exposed;
            for (int i = 0, n = pass == 0 ? beforeCount : exposedCount; i < n; i++)
            {
                int id = ids[i];
                if (!Woven(id) || !lights.TryGetValue(id, out var light) || !light.Once(lightPass)) continue;
                sampler(id, song, out _, out var pose);
                light.Sample(top.Initial, activeFrame, false, false, pose.Opacity, pose.Glow);
                lights[id] = light;
            }
        }
    }

    private bool AppendBody(Template mesh, in Matrix4x4 matrix, in State state, int id)
    {
        Box(mesh.Bounds, matrix, out var center, out var extent);
        return AppendBody(mesh, matrix, state, id, center, extent);
    }

    private bool AppendBody(Template mesh, in Matrix4x4 matrix, in State state, int id, Vector3 center, Vector3 extent)
    {
        if (!Woven(id) || state.Portal is not null || state.HoldRenderer is not null || state.DynamicId != 0 ||
            state.Layer != floorLayer || state.SortingLayer != floorSorting || state.Order != Expected(id))
            return buffers.Append(mesh, matrix, state);
        FloorInstance record = default;
        record.Place(matrix);
        Paint(state, ref record);
        var paint = new FloorPage.Run
        {
            Main = state.Main, Tile = state.Tile, Perlin = state.Perlin,
            Icon = ReferenceEquals(state.Icon, gc.tex_clear) ? null : state.Icon,
            Outline = ReferenceEquals(state.Outline, gc.tex_clear) ? null : state.Outline
        };
        return buffers.AppendPart(mesh, paint, record, state.Order, false, center, extent);
    }

    private bool AppendLight(in Matrix4x4 matrix, Color color, int order)
    {
        FloorInstance record = default;
        record.Place(matrix);
        record.Color = color;
        record.Paint.z = FloorInstance.Light | FloorInstance.Visible;
        Box(top.Mesh.Bounds, matrix, out var center, out var extent);
        return buffers.AppendPart(top.Mesh, default, record, order, true, center, extent);
    }

    private bool Weave()
    {
        try { buffers.Weave(top.Texture, gc.tex_clear, floorLayer, floorSorting); return true; }
        catch (Exception ex)
        {
            Main.Warn($"Using the 4.4 floor path: {ex.Message}");
            instancing = false;
            return false;
        }
    }
}
