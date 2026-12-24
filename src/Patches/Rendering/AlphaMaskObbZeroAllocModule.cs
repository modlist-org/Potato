using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class FastObbCollision
{
    // Mono calls out to the runtime for Math.Abs(float) in the SAT loop.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe float Abs(float value)
    {
        *(uint*)&value &= 0x7fffffff;
        return value;
    }

    public readonly struct Obb
    {
        internal readonly Vector2 Center, Size;
        internal readonly float Cos, Sin, Error, Outer;

        public Obb(Vector2 position, Vector2 size, float rotation)
        {
            Center = position;
            Size = size;
            float radians = rotation * (MathF.PI / 180f);
            Cos = rotation == 0 ? 1 : (float)Math.Cos(radians);
            Sin = rotation == 0 ? 0 : (float)Math.Sin(radians);
            float w = Abs(size.x) * .5f, h = Abs(size.y) * .5f;
            // A square enclosing both rotated extents. The 1.25 factor covers
            // normal and projection error even at the .01 cutoff below.
            Outer = 1.25f * (w + h);
            // Corner subtraction loses precision with distance from the origin.
            // Bound the relative axis error by the corner error / shortest half-edge.
            float scale = Abs(position.x) + Abs(position.y) + w + h;
            float edge = w < h ? w : h;
            float error = 0.000008f * scale / edge;
            Error = edge >= 1e-5f && scale < 1e18f && error < .01f && MeshChunkBuilder.Finite(rotation) ? error : 0;
        }
    }

    // Many targets visit the same transforms. Never reuse a slot on a hash match alone.
    private struct Slot { internal float Angle; internal Obb Box; }
    [ThreadStatic] private static Slot[] recent;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe Obb Prepare(Vector2 position, Vector2 size, float rotation)
    {
        var cache = recent ??= new Slot[1024];
        uint bits = unchecked(*(uint*)&rotation + (*(uint*)&position.x >> 11) + (*(uint*)&position.y >> 20));
        ref var slot = ref cache[unchecked((bits ^ (bits >> 16)) * 2654435761u) >> 22];
        fixed (Obb* p = &slot.Box)
        {
            if (slot.Angle != rotation || *(ulong*)&p->Center != *(ulong*)&position ||
                *(ulong*)&p->Size != *(ulong*)&size || p->Error == 0)
            {
                slot.Angle = rotation;
                slot.Box = new Obb(position, size, rotation);
            }
        }
        return slot.Box;
    }

    private readonly struct Corners
    {
        internal readonly Vector2 A, B, C, D, X, Y;

        internal Corners(in Obb box)
        {
            var position = box.Center;
            var size = box.Size;
            float cos = box.Cos, sin = box.Sin;
            Vector2 Corner(float x, float y) =>
                new(x * cos - y * sin + position.x, x * sin + y * cos + position.y);
            float left = (0f - size.x) / 2f, right = size.x / 2f;
            float bottom = (0f - size.y) / 2f, top = size.y / 2f;
            A = Corner(left, top);
            B = Corner(right, top);
            C = Corner(right, bottom);
            D = Corner(left, bottom);
            X = new Vector2(B.y - A.y, A.x - B.x).normalized;
            Y = new Vector2(C.y - B.y, B.x - C.x).normalized;
        }
    }

    public static bool CheckTouched(Vector2 obj1Pos, Vector2 obj1Size, float obj1Rot,
        Vector2 obj2Pos, Vector2 obj2Size, float obj2Rot) =>
        CheckTouched(Prepare(obj1Pos, obj1Size, obj1Rot), Prepare(obj2Pos, obj2Size, obj2Rot));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CheckTouched(in Obb a, in Obb b) => CheckTouched(a, b, out _);

    public static bool CheckTouched(in Obb a, in Obb b, out bool rejected)
    {
        rejected = false;
        if (a.Error == 0 || b.Error == 0) return Exact(a, b);
        float dx = b.Center.x - a.Center.x, dy = b.Center.y - a.Center.y;
        float x = Abs(dx), y = Abs(dy);
        float outer = a.Outer + b.Outer;
        if (x > outer || y > outer)
        {
            rejected = true;
            return false;
        }
        float aw = Abs(a.Size.x) * .5f, ah = Abs(a.Size.y) * .5f;
        float bw = Abs(b.Size.x) * .5f, bh = Abs(b.Size.y) * .5f;
        if (x + y < .99f * ((aw < ah ? aw : ah) + (bw < bh ? bw : bh))) return true;
        float tolerance = (a.Error + b.Error) * (outer + x + y);
        float cos = Abs(a.Cos * b.Cos + a.Sin * b.Sin);
        float sin = Abs(a.Cos * b.Sin - a.Sin * b.Cos);
        float u = Abs(dx * a.Cos + dy * a.Sin) - (aw + bw * cos + bh * sin);
        float v = Abs(dy * a.Cos - dx * a.Sin) - (ah + bh * cos + bw * sin);
        float s = Abs(dx * b.Cos + dy * b.Sin) - (bw + aw * cos + ah * sin);
        float t = Abs(dy * b.Cos - dx * b.Sin) - (bh + ah * cos + aw * sin);
        if (u > tolerance || v > tolerance || s > tolerance || t > tolerance) return false;
        if (u < -tolerance && v < -tolerance && s < -tolerance && t < -tolerance) return true;
        return Exact(a, b);
    }

    private static bool Exact(in Obb first, in Obb second)
    {
        var a = new Corners(first);
        var b = new Corners(second);
        return Overlap(a, b, a.X) && Overlap(a, b, a.Y) && Overlap(a, b, b.X) && Overlap(a, b, b.Y);
    }

    private static void Project(in Corners box, Vector2 axis, out float min, out float max)
    {
        // Keep ordered comparisons: Min/Max and >= have different NaN semantics.
        min = max = Vector2.Dot(box.A, axis);
        Include(Vector2.Dot(box.B, axis), ref min, ref max);
        Include(Vector2.Dot(box.C, axis), ref min, ref max);
        Include(Vector2.Dot(box.D, axis), ref min, ref max);
        static void Include(float value, ref float lo, ref float hi)
        {
            if (value < lo) lo = value;
            if (value > hi) hi = value;
        }
    }

    private static bool Overlap(in Corners a, in Corners b, Vector2 axis)
    {
        Project(a, axis, out float minA, out float maxA);
        Project(b, axis, out float minB, out float maxB);
        return !(maxA < minB || maxB < minA);
    }
}

public sealed class AlphaMaskObbZeroAllocModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.AlphaMaskObbZeroAlloc);
    public string DisplayName => "Alpha mask intersections";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings settings) => settings.AlphaMaskObbZeroAlloc;
    public void OnResetCaches() { }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(OBBCollision), "CheckTouched"),
            prefix: new HarmonyMethod(typeof(AlphaMaskObbZeroAllocModule), nameof(Touched)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(SpriteAlphaMaskUtils), "ApplyAlphaMaskToRT"),
            prefix: new HarmonyMethod(typeof(AlphaMaskObbZeroAllocModule), nameof(Composite)));
    }

    private static bool Touched(Vector2 obj1Pos, Vector2 obj1Size, float obj1Rot,
        Vector2 obj2Pos, Vector2 obj2Size, float obj2Rot, ref bool __result)
    {
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor) return true;
        __result = FastObbCollision.CheckTouched(obj1Pos, obj1Size, obj1Rot, obj2Pos, obj2Size, obj2Rot);
        PotatoStats.MaskArrayAllocsAvoided += 3;
        return false;
    }

    internal static void Collect(scrVisualDecoration obj, Vector3 position, Vector3 objSize, float angle,
        List<SpriteAlphaMask> hits)
    {
        obj.UpdateAlphaMaskCache();
        var target = FastObbCollision.Prepare(position, objSize, angle);
        foreach (var mask in obj.alphaMaskCache)
        {
            if (!mask || !mask.gameObject.activeSelf || !mask.sprite || !mask.pivotTrans) continue;
            var candidate = FastObbCollision.Prepare(mask.transform.position, mask.maskSize, mask.pivotTrans.eulerAngles.z);
            if (FastObbCollision.CheckTouched(target, candidate, out bool rejected)) hits.Add(mask);
            if (rejected) PotatoStats.MaskObbChecksAvoided++;
        }
        PotatoStats.MaskArrayAllocsAvoided += 3L * obj.alphaMaskCache.Count;
    }

    private static bool Composite(scrVisualDecoration obj, Vector3 objSize, RenderTexture pre,
        RenderTexture rt, bool visibleOutsideMask)
    {
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor) return true;
        var active = RenderTexture.active;
        RenderTexture first = null, second = null;
        try
        {
            using var lease = ScratchList<SpriteAlphaMask>.Rent();
            var hits = lease.Value;
            var transform = obj.transform;
            var position = transform.position;
            float angle = transform.eulerAngles.z;
            Collect(obj, position, objSize, angle, hits);
            if (hits.Count == 0)
            {
                if (visibleOutsideMask) Graphics.Blit(pre, rt);
                else rt.Clear();
                DecorationGpuPassModule.Record(obj, rt, hits, visibleOutsideMask);
                return false;
            }

            var merge = RDC.data.mergeSprite;
            first = RenderTexture.GetTemporary(pre.width, pre.height, pre.depth, pre.format);
            if (hits.Count > 4) second = RenderTexture.GetTemporary(pre.width, pre.height, pre.depth, pre.format);
            // The first pass disables Texture1 and never reads the blit source.
            var input = pre;
            var output = first;
            var origin = position - objSize / 2f;
            for (int i = 0; i < hits.Count; i += 4)
            {
                merge.SetTexture(SpriteAlphaMask.ShaderProperty_Texture1, i == 0 ? null : input);
                merge.SetFloat(SpriteAlphaMask.ShaderProperty_DisableTexture1, i == 0 ? 1f : 0f);
                Bind(merge, hits[i], origin, objSize, SpriteAlphaMask.ShaderProperty_Texture2,
                    SpriteAlphaMask.ShaderProperty_Texture2Scale, SpriteAlphaMask.ShaderProperty_Texture2Pos, SpriteAlphaMask.ShaderProperty_Texture2Rot);
                Bind(merge, i + 1 < hits.Count ? hits[i + 1] : null, origin, objSize, SpriteAlphaMask.ShaderProperty_Texture3,
                    SpriteAlphaMask.ShaderProperty_Texture3Scale, SpriteAlphaMask.ShaderProperty_Texture3Pos, SpriteAlphaMask.ShaderProperty_Texture3Rot, SpriteAlphaMask.ShaderProperty_DisableTexture3);
                Bind(merge, i + 2 < hits.Count ? hits[i + 2] : null, origin, objSize, SpriteAlphaMask.ShaderProperty_Texture4,
                    SpriteAlphaMask.ShaderProperty_Texture4Scale, SpriteAlphaMask.ShaderProperty_Texture4Pos, SpriteAlphaMask.ShaderProperty_Texture4Rot, SpriteAlphaMask.ShaderProperty_DisableTexture4);
                Bind(merge, i + 3 < hits.Count ? hits[i + 3] : null, origin, objSize, SpriteAlphaMask.ShaderProperty_Texture5,
                    SpriteAlphaMask.ShaderProperty_Texture5Scale, SpriteAlphaMask.ShaderProperty_Texture5Pos, SpriteAlphaMask.ShaderProperty_Texture5Rot, SpriteAlphaMask.ShaderProperty_DisableTexture5);
                Graphics.Blit(input, output, merge, 0);
                input = output;
                output = ReferenceEquals(output, first) ? second : first;
            }
            var material = RDC.data.spriteAlphaMask;
            material.SetTexture(SpriteAlphaMask.ShaderProperty_RGB, pre);
            material.SetTexture(SpriteAlphaMask.ShaderProperty_A, input);
            material.SetFloat(SpriteAlphaMask.ShaderProperty_ARot, angle);
            material.SetFloat(ShaderPropertyIds.VisibleOutsideMask, visibleOutsideMask ? 1f : 0f);
            Graphics.Blit(pre, rt, material, 0);
            DecorationGpuPassModule.Record(obj, rt, hits, visibleOutsideMask);
            return false;
        }
        finally
        {
            RenderTexture.active = active;
            if (first != null)
            {
                // Neither material may retain a pooled texture for the next image.
                RDC.data.mergeSprite.SetTexture(SpriteAlphaMask.ShaderProperty_Texture1, null);
                var alpha = RDC.data.spriteAlphaMask;
                alpha.SetTexture(SpriteAlphaMask.ShaderProperty_RGB, null);
                alpha.SetTexture(SpriteAlphaMask.ShaderProperty_A, null);
                alpha.SetFloat(SpriteAlphaMask.ShaderProperty_ARot, 0);
            }
            if (second != null) RenderTexture.ReleaseTemporary(second);
            if (first != null) RenderTexture.ReleaseTemporary(first);
        }
    }

    private static void Bind(Material material, SpriteAlphaMask mask, Vector3 origin, Vector3 size,
        int texture, int scale, int pos, int rot, int? disable = null)
    {
        if (disable.HasValue) material.SetFloat(disable.Value, mask == null ? 1f : 0f);
        if (mask == null) return;
        var pivot = mask.pivotTrans;
        var center = mask.childTrans != null ? mask.childTrans.position : pivot.position;
        var bounds = mask.maskSize;
        material.SetTexture(texture, mask.sprite.texture);
        material.SetVector(scale, (Vector2)size / (Vector2)bounds);
        material.SetVector(pos, (Vector2)(origin - (center - bounds / 2f)) / (Vector2)bounds);
        material.SetFloat(rot, pivot.eulerAngles.z);
    }
}
