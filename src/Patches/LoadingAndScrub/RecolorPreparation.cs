using System;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed partial class EditorSnapshotAndBatchModule
{
    private static int meshLoad = -1;
    private static bool generating;

    internal static bool CanPrewarm()
    {
        var mesh = typeof(FloorMesh);
        return RenderGuard.Exclusive(AccessTools.DeclaredMethod(mesh, "GetPositions",
                   new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(int) })) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(mesh, "SmallestAngleBetweenTwoAngles",
                   new[] { typeof(float), typeof(float) })) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(mesh, "GenerateMesh", Type.EmptyTypes)) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(mesh, "UpdateMesh", Type.EmptyTypes)) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrFloor), "UpdateAngle", new[] { typeof(bool) })) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrFloor), "SetTrackStyle",
                   new[] { typeof(TrackStyle), typeof(bool), typeof(Color?) })) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorMeshRenderer), "SetAngle")) &&
               RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(ffxRecolorFloorPlus), "StartEffect"));
    }

    private static void Prewarm(List<scrFloor> floors, LevelData levelData, bool __runOriginal)
    {
        if (!__runOriginal || VirtualTileRuntime.Owns(floors) || !Main.Settings.PrewarmRecolorMeshes || generating ||
            meshLoad == LevelLifecycle.LoadNumber || !LevelLifecycle.CustomLoad(floors, levelData)) return;
        meshLoad = LevelLifecycle.LoadNumber;
        PotatoStats.GuardAttempts++;
        if (!CanPrewarm() || !ADOBase.controller || floors.Count is 0 or > 100000 || levelData.levelEvents == null ||
            levelData.levelEvents.Exists(e => e == null || e.eventType is LevelEventType.AddComponent or LevelEventType.CallMethod) ||
            levelData.miscSettings == null ||
            (levelData.miscSettings.TryGet<string>("customClass", out var custom) && !string.IsNullOrEmpty(custom)) ||
            !System.Globalization.NumberFormatInfo.CurrentInfo.IsReadOnly)
        {
            PotatoStats.GuardFallbacks++;
            return;
        }
        generating = true;
        GameObject owner = null;
        FloorMesh scratch = null;
        try
        {
            var plan = Plan(floors, ADOBase.controller.baseFloorDimensions);
            if (plan == null || plan.Count == 0) return;
            owner = new GameObject("Potato recolor preparation") { hideFlags = HideFlags.HideAndDontSave };
            owner.SetActive(false);
            scratch = owner.AddComponent<FloorMesh>();
            foreach (var pair in plan)
            {
                if (FloorMesh.cache.ContainsKey(pair.Key)) continue;
                var g = pair.Value;
                Scratch.A(scratch) = g.A;
                Scratch.B(scratch) = g.B;
                Scratch.Width(scratch) = g.Width;
                Scratch.Length(scratch) = g.Length;
                Scratch.Points(scratch) = g.Points;
                Scratch.Inset(scratch) = g.Inset;
                scratch.cacheKey = pair.Key;
                Scratch.Positions(scratch, g.A * Mathf.Deg2Rad, g.B * Mathf.Deg2Rad, g.Width, g.Length, g.Points);
                scratch.GenerateMesh();
                PotatoStats.WarmMeshes++;
            }
        }
        catch (Exception e) { Main.Warn($"Recolor preparation stopped: {e.Message}"); }
        finally
        {
            if (scratch) FloorMesh.floorMeshesThatNeedUpdate.Remove(scratch);
            if (owner) UnityEngine.Object.Destroy(owner);
            generating = false;
        }
    }

    // Bind private fields only after the opt-in and all ownership checks.
    private static class Scratch
    {
        internal static readonly AccessTools.FieldRef<FloorMesh, float> A = AccessTools.FieldRefAccess<FloorMesh, float>("angle0");
        internal static readonly AccessTools.FieldRef<FloorMesh, float> B = AccessTools.FieldRefAccess<FloorMesh, float>("angle1");
        internal static readonly AccessTools.FieldRef<FloorMesh, float> Width = AccessTools.FieldRefAccess<FloorMesh, float>("width");
        internal static readonly AccessTools.FieldRef<FloorMesh, float> Length = AccessTools.FieldRefAccess<FloorMesh, float>("length");
        internal static readonly AccessTools.FieldRef<FloorMesh, int> Points = AccessTools.FieldRefAccess<FloorMesh, int>("curvaturePoints");
        internal static readonly AccessTools.FieldRef<FloorMesh, bool> Inset = AccessTools.FieldRefAccess<FloorMesh, bool>("useFInset2");
        internal static readonly Action<FloorMesh, float, float, float, float, int> Positions =
            AccessTools.MethodDelegate<Action<FloorMesh, float, float, float, float, int>>(
                AccessTools.DeclaredMethod(typeof(FloorMesh), "GetPositions"));
    }

    private struct Geometry
    {
        internal float A, B, Width, Length;
        internal int Points;
        internal bool Inset;
        internal string Key => FormatKey(A, B, Width, Length, Points, false, Inset);
        internal bool Valid => Finite(A) && Finite(B) && Finite(Width) && Finite(Length) &&
            Width > 0 && Length > 0 && Points is 3 or 40;
        internal bool Same(Geometry other) => Points == other.Points && Inset == other.Inset &&
            HoldRendererDirtyCacheModule.SameBits(A, other.A) && HoldRendererDirtyCacheModule.SameBits(B, other.B) &&
            HoldRendererDirtyCacheModule.SameBits(Width, other.Width) && HoldRendererDirtyCacheModule.SameBits(Length, other.Length);
    }

    private static Geometry Recolor(scrFloor floor, Geometry current, Vector2 size, TrackStyle style)
    {
        static float Keep(float old, float next) => Mathf.Approximately(next, old) ? old : next;
        float entry = (MathF.PI / 2 - (float)floor.entryangle) % (2 * MathF.PI);
        float exit = (MathF.PI / 2 - (float)floor.exitangle) % (2 * MathF.PI);
        float length = (size.x + 0.03f) * floor.lengthMult;
        float width = (size.y + 0.0375f) * floor.widthMult;
        if (style == TrackStyle.Standard)
        {
            length = size.x * floor.lengthMult;
            width = size.y * floor.widthMult;
        }
        else if (style == TrackStyle.Minimal)
            length = (length / floor.lengthMult - 0.03f) * floor.lengthMult;
        return new Geometry
        {
            A = Keep(current.A, (entry + 0f) * Mathf.Rad2Deg), B = Keep(current.B, exit * Mathf.Rad2Deg),
            Width = Keep(current.Width, width), Length = Keep(current.Length, length),
            Points = floor.midSpin ? 3 : 40, Inset = current.Inset
        };
    }

    private static Dictionary<string, Geometry> Plan(List<scrFloor> floors, Vector2 size)
    {
        var known = new Dictionary<string, Geometry>(StringComparer.Ordinal);
        var missing = new Dictionary<string, Geometry>(StringComparer.Ordinal);
        var styles = new byte[floors.Count];
        bool? inset = null;
        int visits = 0;
        bool Verify(Geometry g)
        {
            if (!g.Valid) return false;
            if (known.TryGetValue(g.Key, out var prior)) return g.Same(prior);
            if (known.Count >= 8192) return false;
            known.Add(g.Key, g);
            return true;
        }
        static Geometry Current(FloorMesh m) => new()
        {
            A = m._angle0, B = m._angle1, Width = m._width, Length = m._length,
            Points = m._curvaturePoints, Inset = m._useFInset2
        };
        // Resolve every possible first writer before touching the shared cache.
        for (int i = 0; i < floors.Count; i++)
        {
            var f = floors[i];
            if (!f || f.seqID != i || f.GetType() != typeof(scrFloor) || f.freeroam || f.freeroamGenerated ||
                f.freeroamArea != null || f.floorRenderer is not FloorMeshRenderer r || !r ||
                r.GetType() != typeof(FloorMeshRenderer) || !r.floorMesh || r.floorMesh.GetType() != typeof(FloorMesh) ||
                r.floorMesh._isSprite || r.floorMesh._isHexagon) return null;
            var current = Current(r.floorMesh);
            inset ??= current.Inset;
            if (inset != current.Inset || !Verify(current)) return null;
        }
        foreach (var source in floors)
        foreach (var fx in source.plusEffects)
        {
            if (++visits > 250000) return null;
            if (fx is not ffxRecolorFloorPlus recolor || !(recolor.usedStyle || recolor.usedTrackTextureScale ||
                (recolor.usedTrackTexture && !string.IsNullOrEmpty(recolor.trackTexture)))) continue;
            long first = Math.Min(recolor.start, recolor.end), last = Math.Max(recolor.start, recolor.end);
            long step = 1L + recolor.gapLength;
            if (recolor.GetType() != typeof(ffxRecolorFloorPlus) || first < 0 || last >= floors.Count ||
                step <= 0 || step + last > int.MaxValue || recolor.style == TrackStyle.Gems ||
                (uint)recolor.style > (uint)TrackStyle.Minimal) return null;
            for (long i = first; i <= last; i += step)
            {
                if (++visits > 250000) return null;
                var f = floors[(int)i];
                var current = Current(((FloorMeshRenderer)f.floorRenderer).floorMesh);
                var g = Recolor(f, current, size, recolor.style);
                if (!Verify(g)) return null;
                // Repeated ranges can execute in either order. Reject order-dependent setter retention.
                int bit = 1 << (int)recolor.style;
                if ((styles[i] & bit) != 0) continue;
                for (int s = 0; s <= (int)TrackStyle.Minimal; s++)
                {
                    if ((styles[i] & (1 << s)) == 0) continue;
                    var earlier = Recolor(f, current, size, (TrackStyle)s);
                    if (!g.Same(Recolor(f, earlier, size, recolor.style)) ||
                        !earlier.Same(Recolor(f, g, size, (TrackStyle)s))) return null;
                }
                styles[i] |= (byte)bit;
                if (FloorMesh.cache.ContainsKey(g.Key)) continue;
                if (missing.TryAdd(g.Key, g) && missing.Count > 1024) return null;
            }
        }
        return missing;
    }
}
