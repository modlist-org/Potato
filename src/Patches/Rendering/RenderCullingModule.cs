using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class SpatialCullGrid
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Valid(Bounds box) => Valid(box.center, box.extents);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Valid(Vector3 c, Vector3 e) =>
        e.x >= 0 && e.y >= 0 && e.z >= 0 &&
        c.x - e.x >= -float.MaxValue && c.x + e.x <= float.MaxValue &&
        c.y - e.y >= -float.MaxValue && c.y + e.y <= float.MaxValue &&
        c.z - e.z >= -float.MaxValue && c.z + e.z <= float.MaxValue;

    // Unity emits left, right, bottom, top, near, far. Only specialize exact
    // unit normals; an oblique, invalid or reordered plane uses the general test.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool Aligned(Plane[] planes)
    {
        fixed (Plane* data = planes)
        {
            // Compare pairs of packed float components. Signed zero, different
            // layouts or endianness can always take the scalar path.
            if (!BitConverter.IsLittleEndian || sizeof(Plane) != 16) return false;
            var xy = (ulong*)data;
            var p = (uint*)data;
            const ulong one = 0x3f800000, neg = 0xbf800000;
            return xy[0] == one && xy[2] == neg && xy[4] == (one << 32) && xy[6] == (neg << 32) &&
                (xy[8] | xy[10]) == 0 && (p[2] | p[6] | p[10] | p[14]) == 0 && p[18] == one && p[22] == neg;
        }
    }

    // Invalid input is never evidence that an object can be hidden.
    public static bool IntersectsFrustum(Bounds box, Plane[] planes, float padding = 0)
    {
        if (planes == null || planes.Length != 6 || !(padding >= 0)) return true;
        if (!Aligned(planes)) return IntersectsOblique(box, planes, padding);
        var c = box.center;
        var e = box.extents;
        if ((double)c.x + planes[0].distance + e.x >= -padding && -(double)c.x + planes[1].distance + e.x >= -padding &&
            (double)c.y + planes[2].distance + e.y >= -padding && -(double)c.y + planes[3].distance + e.y >= -padding &&
            (double)c.z + planes[4].distance + e.z >= -padding && -(double)c.z + planes[5].distance + e.z >= -padding)
            return true;
        if (!Valid(c, e)) return true;
        for (int i = 0; i < 6; i++)
            if (!MeshChunkBuilder.Finite(planes[i].distance)) return true;
        return false;
    }

    private static bool IntersectsOblique(in Bounds box, Plane[] planes, float padding)
    {
        var c = box.center;
        var e = box.extents;
        if (!Valid(c, e)) return true;
        bool outside = false;
        for (int i = 0; i < 6; i++)
        {
            var n = planes[i].normal;
            float length = n.sqrMagnitude;
            if (!(length > 0) || !MeshChunkBuilder.Finite(length) || !MeshChunkBuilder.Finite(planes[i].distance)) return true;
            double distance = (double)n.x * c.x + (double)n.y * c.y + (double)n.z * c.z + planes[i].distance;
            double radius = (double)Math.Abs(n.x) * e.x + (double)Math.Abs(n.y) * e.y + (double)Math.Abs(n.z) * e.z;
            if (distance + radius < -padding * Math.Sqrt(length)) outside = true;
        }
        return !outside;
    }

    internal sealed class Frustum
    {
        private struct Face
        {
            internal Vector3 N, Abs;
            internal float D;
            internal double Limit;
        }

        private readonly Face[] faces = new Face[6];
        private bool valid;

        internal void Set(Plane[] planes, float padding)
        {
            valid = false;
            if (planes == null || planes.Length != 6 || !(padding >= 0)) return;
            for (int i = 0; i < 6; i++)
            {
                var n = planes[i].normal;
                float length = n.sqrMagnitude;
                if (!(length > 0) || !MeshChunkBuilder.Finite(length) || !MeshChunkBuilder.Finite(planes[i].distance)) return;
                faces[i] = new Face {
                    N = n, D = planes[i].distance, Limit = -padding * Math.Sqrt(length),
                    Abs = new Vector3(Math.Abs(n.x), Math.Abs(n.y), Math.Abs(n.z))
                };
            }
            valid = true;
        }

        internal bool Outside(in Bounds box)
        {
            var c = box.center;
            var e = box.extents;
            if (!valid || !Valid(c, e)) return false;
            for (int i = 0; i < faces.Length; i++)
            {
                ref var f = ref faces[i];
                double d = (double)f.N.x * c.x + (double)f.N.y * c.y + (double)f.N.z * c.z + f.D;
                double r = (double)f.Abs.x * e.x + (double)f.Abs.y * e.y + (double)f.Abs.z * e.z;
                if (d + r < f.Limit) return true;
            }
            return false;
        }
    }

    // Index each center once. Oversize entries go in a separate bucket so moving
    // even a screen-sized image never visits a rectangle of cells.
    public sealed class Grid
    {
        private readonly float size;
        private struct Entry
        {
            internal Vector3 Min, Max;
            internal int Id, Next, Previous;
            internal long Key;
            internal bool Invalid, Suppressed;
            internal Bounds Box;
        }

        private const long Large = long.MinValue;
        private readonly Dictionary<int, int> slots = new();
        private readonly Dictionary<long, int> cells = new();
        private readonly Frustum frustum = new();
        private Entry[] entries = new Entry[16];
        private int used, free = -1;
        public int Count => slots.Count;

        public Grid(float cellSize)
        {
            if (!(cellSize > 0) || !MeshChunkBuilder.Finite(cellSize)) throw new ArgumentOutOfRangeException(nameof(cellSize));
            size = cellSize;
        }

        private int Cell(float value) => (int)Math.Max(-1000000000, Math.Min(1000000000, Math.Floor((double)value / size)));
        // Mix y before Long.GetHashCode XORs the two halves (diagonals otherwise collide).
        private static long Key(int x, int y) => ((long)x << 32) | unchecked((uint)y * 2654435761u);

        public void Upsert(int id, Bounds bounds)
        {
            if (slots.TryGetValue(id, out int index))
            {
                if (entries[index].Box.Equals(bounds)) return;
                Unlink(index);
            }
            else
            {
                if (free >= 0)
                {
                    index = free;
                    free = entries[index].Next;
                }
                else
                {
                    if (used == entries.Length) Array.Resize(ref entries, used * 2);
                    index = used++;
                }
                slots.Add(id, index);
                entries[index].Suppressed = false;
            }
            ref var entry = ref entries[index];
            entry.Id = id;
            entry.Box = bounds;
            entry.Min = bounds.min;
            entry.Max = bounds.max;
            entry.Invalid = !Valid(bounds);
            var c = bounds.center;
            entry.Key = entry.Invalid || c.x - entry.Min.x > size || entry.Max.x - c.x > size ||
                c.y - entry.Min.y > size || entry.Max.y - c.y > size ? Large : Key(Cell(c.x), Cell(c.y));
            entry.Previous = -1;
            entry.Next = cells.TryGetValue(entry.Key, out int head) ? head : -1;
            if (entry.Next >= 0) entries[entry.Next].Previous = index;
            cells[entry.Key] = index;
        }

        private void Unlink(int index)
        {
            ref var e = ref entries[index];
            if (e.Next >= 0) entries[e.Next].Previous = e.Previous;
            if (e.Previous >= 0) entries[e.Previous].Next = e.Next;
            else if (e.Next >= 0) cells[e.Key] = e.Next;
            else cells.Remove(e.Key);
        }

        public bool Remove(int id)
        {
            if (!slots.TryGetValue(id, out int index)) return false;
            Unlink(index);
            entries[index].Next = free;
            free = index;
            return slots.Remove(id);
        }

        public void Clear()
        {
            cells.Clear();
            slots.Clear();
            used = 0;
            free = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Intersects(in Entry e, in Vector3 min, in Vector3 max) =>
            e.Max.x >= min.x && e.Min.x <= max.x && e.Max.y >= min.y && e.Min.y <= max.y &&
            e.Max.z >= min.z && e.Min.z <= max.z;

        private void Visit(long key, in Vector3 min, in Vector3 max, List<int> hits)
        {
            if (!cells.TryGetValue(key, out int i)) return;
            while (i >= 0)
            {
                ref var e = ref entries[i];
                if (e.Invalid || Intersects(e, min, max)) hits.Add(e.Id);
                i = e.Next;
            }
        }

        public void Query(Bounds area, List<int> hits)
        {
            hits.Clear();
            var min = area.min;
            var max = area.max;
            int x0 = Cell(min.x) - 1, y0 = Cell(min.y) - 1, x1 = Cell(max.x) + 1, y1 = Cell(max.y) + 1;
            bool valid = Valid(area);
            if (!valid || (long)(x1 - x0 + 1) * (y1 - y0 + 1) > Math.Max(16, cells.Count))
            {
                foreach (var item in slots)
                {
                    ref var e = ref entries[item.Value];
                    if (!valid || e.Invalid || Intersects(e, min, max)) hits.Add(item.Key);
                }
                return;
            }
            Visit(Large, min, max, hits);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    Visit(Key(x, y), min, max, hits);
        }

        public void UpdateFrustum(Plane[] planes, float padding, List<int> outside, List<int> reentered)
        {
            outside.Clear();
            reentered.Clear();
            frustum.Set(planes, padding);
            foreach (var item in slots)
            {
                ref var e = ref entries[item.Value];
                bool hidden = frustum.Outside(e.Box);
                if (hidden) outside.Add(item.Key);
                else if (e.Suppressed) reentered.Add(item.Key);
                e.Suppressed = hidden;
            }
        }
    }
}

public sealed class RenderCullingModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.RenderCulling);
    public string DisplayName => "Conservative render culling";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings settings) => settings.RenderCulling;
    private static readonly Plane[] planes = new Plane[6];
    private static readonly SpatialCullGrid.Frustum frustum = new();
    private static readonly List<MeshRenderer> hidden = new();
    private static Camera current;
    private static bool listening, cull, failed;
    private static float padding;

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        Install(harmony);
        ParticleOpacity.Install(harmony);
    }
    public void OnResetCaches()
    {
        Reset();
        ParticleOpacity.Prune();
    }

    // One dispatcher, including when either module runs by itself.
    internal static void Install(Harmony harmony)
    {
        RenderGuard.Install(harmony);
        var late = AccessTools.DeclaredMethod(typeof(scrDecorationManager), "LateUpdate", Type.EmptyTypes);
        var hooks = Harmony.GetPatchInfo(late);
        if (hooks != null)
            foreach (var hook in hooks.Postfixes)
                if (hook.PatchMethod.DeclaringType == typeof(RenderCullingModule)) return;
        RenderGuard.Watch(late);
        RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "UpdateShader", new[] { typeof(bool) }));
        RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(scrDecoration), "LogicUpdate", new[] { typeof(bool) }));
        RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "StartEffect", new[] { typeof(scrPlanet) }));
        foreach (var type in new[] { typeof(scrDecoration), typeof(scrVisualDecoration) })
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (!method.IsAbstract && (method.Name.StartsWith("Set", StringComparison.Ordinal) ||
                    method.Name is "GetVisible" or "UpdatePosition" or "OnDestroy"))
                    RenderGuard.Watch(method);
        HarmonyMethod Hook(string name) => new(typeof(RenderCullingModule), name) { priority = Priority.First };
        harmony.Patch(late, postfix: Hook(nameof(Arm)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCamera), "Update", Type.EmptyTypes), prefix: Hook(nameof(Abort)));
        foreach (var method in new[] {
            AccessTools.DeclaredMethod(typeof(scrCamera), "SetCustomFrameRate", new[] { typeof(bool), typeof(float) }),
            AccessTools.DeclaredMethod(typeof(scrCamera), "SetupRTCam", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scrController), "Scrub", new[] { typeof(int), typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "ReloadAssets", new[] { typeof(bool), typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "ResetScene", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "OnDestroy", Type.EmptyTypes),
            AccessTools.DeclaredMethod(typeof(scrDecorationManager), "ClearDecorations", Type.EmptyTypes),
            AccessTools.DeclaredMethod(typeof(scrDecorationManager), "ResetDecorations", Type.EmptyTypes),
            AccessTools.DeclaredMethod(typeof(scrLevelMaker), "MakeLevel", Type.EmptyTypes),
            AccessTools.DeclaredMethod(typeof(TextureManager), "Unload", new[] { typeof(bool) })
        }) harmony.Patch(method, prefix: Hook(nameof(Stop)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrFloor), "Reset", Type.EmptyTypes), prefix: Hook(nameof(Abort)));
        Main.RenderRestoreHook += Stop;
    }

    private static bool Ready()
    {
        if (failed || !RenderGuard.Gameplay() || RenderGuard.CameraFeedback || !RenderGuard.Active<DecorationRuntimeFastPathModule>() ||
            ADOBase.controller.disableV15Features || scrController.coopMode || GL.invertCulling) return false;
        var rig = ADOBase.controller.camy;
        var cam = rig.camobj;
        return rig.isActiveAndEnabled && !rig.enableCustomFPS && rig.zoomSize > 0 && cam.isActiveAndEnabled &&
            ADOBase.controller.decorationManager.isActiveAndEnabled &&
            cam.orthographic && !cam.stereoEnabled && cam.cameraType == CameraType.Game && cam.commandBufferCount == 0 &&
            cam.pixelHeight > 0 && cam.pixelWidth > 0 && cam.orthographicSize > 0 && (CameraChain.Collapsed || cam.targetTexture != null &&
            cam.targetTexture == rig.BGcam.targetTexture && cam.targetTexture == rig.Bgcamstatic.targetTexture &&
            rig.Overlaycam != null && rig.Overlaycam.isActiveAndEnabled && rig.BGcam.isActiveAndEnabled &&
            rig.Bgcamstatic.isActiveAndEnabled && Camera.allCamerasCount == 4) &&
            ((rig.Overlaycam.cullingMask | rig.BGcam.cullingMask | rig.Bgcamstatic.cullingMask) & ((1 << 7) | (1 << 9))) == 0;
    }

    private static void Arm(scrDecorationManager __instance)
    {
        Abort();
        DeadDecorationCull.Update(__instance);
        if (!Ready() || __instance != ADOBase.controller.decorationManager || __instance.allDecorations.Count == 0)
        {
            if (listening) Stop();
            return;
        }
        if (listening) return;
        Camera.onPreCull += PreCull;
        Camera.onPostRender += PostRender;
        listening = true;
    }

    private static void PreCull(Camera camera)
    {
        if (!ReferenceEquals(current, null) || !Ready()) { Stop(); return; }
        if (camera != ADOBase.controller.camy.camobj) return;
        current = camera;
        try
        {
            var position = camera.transform.position;
            float rounding = 4.8e-7f * Math.Max(Math.Abs(position.x), Math.Abs(position.y));
            padding = .01f + rounding + 8f * camera.orthographicSize * Math.Max(1f / camera.pixelHeight, camera.aspect / camera.pixelWidth);
            cull = Main.Settings.RenderCulling && RenderGuard.Active<RenderCullingModule>();
            if (cull)
            {
                GeometryUtility.CalculateFrustumPlanes(camera.cullingMatrix, planes);
                frustum.Set(planes, padding);
            }
            StaticRenderBatchModule.Draw(camera, padding, cull);
        }
        catch (Exception ex)
        {
            failed = true;
            Stop();
            Main.Warn($"Render overrides disabled for this level: {ex}");
        }
    }

    internal static bool Outside(Bounds box) => frustum.Outside(box);

    internal static bool Cull(MeshRenderer renderer, bool collapsed)
    {
        if (!cull || renderer.forceRenderingOff || (collapsed ? !SpatialCullGrid.Valid(renderer.bounds) : !Outside(renderer.bounds)))
            return false;
        hidden.Add(renderer);
        renderer.forceRenderingOff = true;
        PotatoStats.RenderCulled++;
        return true;
    }

    internal static void Restore()
    {
        foreach (var r in hidden)
            if (r != null && r.forceRenderingOff)
            {
                r.forceRenderingOff = false;
                PotatoStats.RenderRestores++;
            }
        hidden.Clear();
        current = null;
        cull = false;
    }

    private static void PostRender(Camera camera)
    {
        if (ReferenceEquals(camera, current)) Abort();
    }

    private static void Abort()
    {
        if (!ReferenceEquals(current, null)) StaticRenderBatchModule.RestoreAll();
    }

    private static void Stop()
    {
        if (listening)
        {
            Camera.onPreCull -= PreCull;
            Camera.onPostRender -= PostRender;
            listening = false;
        }
        DeadDecorationCull.Restore();
        StaticRenderBatchModule.RestoreAll();
    }

    private static void Reset()
    {
        Stop();
        DeadDecorationCull.Reset();
        failed = false;
        if (!RenderGuard.Active<RenderCullingModule>() && !RenderGuard.Active<StaticRenderBatchModule>())
            Main.RenderRestoreHook -= Stop;
    }
}
