using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityStandardAssets.ImageEffects;

namespace Potato;

internal sealed class FilterRtPool
{
    private static readonly Dictionary<MonoBehaviour, FilterRtPool> pools = new(16);
    private static readonly List<MonoBehaviour> stale = new(16);
    private static readonly Stack<FilterRtPool> spare = new(8);
    // Idle scratch never crosses owners. Only single-sample ARGBHalf Bloom slots are retained.
    private const long IdleLimit = 32L << 20;
    private static long idleBytes;
    private readonly long[] idle = new long[2];
    private readonly RenderTexture[] slots = new RenderTexture[3];
    private bool nativeOwner;
    private CancellationTokenRegistration destruction;

    internal static void Prepare()
    {
        while (spare.Count < 8) spare.Push(new FilterRtPool());
    }

    private static FilterRtPool For(MonoBehaviour owner)
    {
        if (pools.TryGetValue(owner, out var pool)) return pool;
        Prune();
        pool = spare.Count != 0 ? spare.Pop() : new FilterRtPool();
        pool.nativeOwner = owner;
        // VideoBloom has no OnDisable or OnDestroy callback to patch.
        if (pool.nativeOwner && owner is VideoBloom)
        {
            var token = owner.destroyCancellationToken;
            if (token.IsCancellationRequested)
            {
                pool.Dispose();
                return null;
            }
            pool.destruction = token.Register(static state => Disable((MonoBehaviour)state), owner);
        }
        pools.Add(owner, pool);
        return pool;
    }

    internal static void Prune()
    {
        if (pools.Count == 0) return;
        foreach (var pair in pools)
        {
            // Only track lifetime transitions for owners that had a native instance at registration.
            if (!pair.Value.nativeOwner) continue;
            var owner = pair.Key;
            if (!owner || owner is VideoBloom && !owner.isActiveAndEnabled) stale.Add(owner);
        }
        if (stale.Count == 0) return;
        foreach (var owner in stale) Disable(owner);
        stale.Clear();
    }

    private static void Release(ref RenderTexture rt)
    {
        var old = rt;
        rt = null;
        if (!old) return;
        if (RenderTexture.active == old) RenderTexture.active = null;
        old.Release();
        Object.Destroy(old);
    }

    private void Dispose()
    {
        destruction.Dispose();
        destruction = default;
        idleBytes -= idle[0] + idle[1];
        idle[0] = idle[1] = 0;
        for (int i = 0; i < slots.Length; i++) Release(ref slots[i]);
        if (spare.Count < 8) spare.Push(this);
    }

    private void Park(int index, in RenderTextureDescriptor desc)
    {
        ref var rt = ref slots[index];
        if (ReferenceEquals(rt, null)) return;
        if (!Matches(rt, desc, FilterMode.Bilinear))
        {
            idleBytes -= idle[index];
            idle[index] = 0;
            Release(ref rt);
            return;
        }
        if (idle[index] != 0) return;
        long bytes = 8L * desc.width * desc.height;
        if (bytes > IdleLimit - idleBytes) Release(ref rt);
        else idleBytes += idle[index] = bytes;
    }

    internal static void Disable(MonoBehaviour __instance)
    {
        if (!pools.TryGetValue(__instance, out var pool)) return;
        pools.Remove(__instance);
        pool.Dispose();
    }

    internal static void Clear()
    {
        foreach (var pool in pools.Values) pool.Dispose();
        pools.Clear();
    }

    private static bool Matches(in RenderTextureDescriptor a, in RenderTextureDescriptor b) =>
        a.width == b.width && a.height == b.height && a.graphicsFormat == b.graphicsFormat &&
        a.sRGB == b.sRGB && a.dimension == b.dimension && a.volumeDepth == b.volumeDepth &&
        a.msaaSamples == b.msaaSamples && a.bindMS == b.bindMS && a.mipCount == b.mipCount &&
        a.useMipMap == b.useMipMap && a.autoGenerateMips == b.autoGenerateMips &&
        a.depthStencilFormat == b.depthStencilFormat && a.stencilFormat == b.stencilFormat &&
        a.memoryless == b.memoryless && a.vrUsage == b.vrUsage &&
        a.useDynamicScale == b.useDynamicScale && a.useDynamicScaleExplicit == b.useDynamicScaleExplicit &&
        a.enableRandomWrite == b.enableRandomWrite;

    private static bool Matches(RenderTexture rt, in RenderTextureDescriptor desc, FilterMode mode) =>
        rt && rt.IsCreated() && Matches(rt.descriptor, desc) && rt.filterMode == mode &&
        rt.wrapModeU == TextureWrapMode.Clamp && rt.wrapModeV == TextureWrapMode.Clamp &&
        rt.wrapModeW == TextureWrapMode.Clamp;

    private RenderTexture Get(int index, in RenderTextureDescriptor desc, FilterMode mode)
    {
        if (index < idle.Length && idle[index] != 0)
        {
            idleBytes -= idle[index];
            idle[index] = 0;
        }
        ref var rt = ref slots[index];
        if (Matches(rt, desc, mode)) return rt;
        Release(ref rt);
        rt = new RenderTexture(desc)
        {
            hideFlags = HideFlags.HideAndDontSave, filterMode = mode, wrapMode = TextureWrapMode.Clamp
        };
        if (rt.Create()) return rt;
        Release(ref rt);
        return null;
    }

    // Called by the existing lifetime prefix, before its first allocation. The input is borrowed.
    internal static bool TryBloom(VideoBloom effect, RenderTexture source, RenderTexture medium,
        RenderTexture large, float smallScale, float largeScale, Material material)
    {
        if (!FilterRenderOptModule.Installed || !effect || source == medium || source == large ||
            !float.IsFinite(smallScale) || !float.IsFinite(largeScale)) return false;
        var pool = For(effect);
        if (pool == null) return false;
        var desc = new RenderTextureDescriptor(source.width, source.height, RenderTextureFormat.ARGBHalf, 0, 1);
        // Require exact texel centres for the bilinear identity copy, even on floating-point samplers.
        bool borrow = Mathf.IsPowerOfTwo(desc.width) && Mathf.IsPowerOfTwo(desc.height) &&
            Matches(source, desc, FilterMode.Bilinear);
        int iterations = (int)(large ? System.Math.Max(smallScale, largeScale) : smallScale);
        int needed = System.Math.Min(2, iterations + (borrow ? 0 : 1));
        for (int i = 0; i < needed; i++)
            if (!pool.Get(i, desc, FilterMode.Bilinear)) return false;
        if (needed < 2) pool.Park(1, desc);
        if (needed == 0) pool.Park(0, desc);

        var active = RenderTexture.active;
        var current = source;
        int next = 0, iteration = 0;
        float sign = (int)smallScale != 0 ? 1f : -1f, scale = 1f;
        try
        {
            if (!borrow)
            {
                current = pool.slots[next++];
                Graphics.Blit(source, current);
            }
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1 && !large) break;
                float radius = pass == 0 ? smallScale : largeScale;
                for (; iteration < (int)radius; iteration++)
                {
                    sign = iteration % 2 == 0 ? 1f : -1f;
                    material.SetVector(ShaderPropertyIds.Param0, Kernel(sign, scale));
                    material.SetTexture(ShaderPropertyIds.MainTex, current);
                    var output = pool.slots[next];
                    Graphics.Blit(current, output, material, 0);
                    current = output;
                    next ^= 1;
                    scale *= 1.4142135f;
                }
                material.SetVector(ShaderPropertyIds.Param0, Kernel(-sign, scale));
                material.SetFloat(ShaderPropertyIds.Param2, radius - (int)radius);
                material.SetTexture(ShaderPropertyIds.MainTex, current);
                Graphics.Blit(current, pass == 0 ? medium : large, material, 1);
            }
            return true;
        }
        catch
        {
            RenderTexture.active = active;
            throw;
        }
        finally { material.SetTexture(ShaderPropertyIds.MainTex, null); }
    }

    private static Vector4 Kernel(float sign, float scale) =>
        new(sign * scale * 1.3333334f, scale * (1f / 3f), sign * scale * (1f / 3f), -scale * 1.3333334f);

    private static RenderTexture Rent(int width, int height, int depth, RenderTextureFormat format,
        CameraMotionBlur effect, int index)
    {
        // Restrict reuse to full-overwrite reconstruction without nested replacement camera renders.
        if (effect.filterType == CameraMotionBlur.MotionBlurFilter.Reconstruction &&
            effect.excludeLayers.value == 0 && !effect.showVelocity && ADOBase.isScnGame && !ADOBase.isLevelEditor)
        {
            var rt = For(effect).Get(index, new RenderTextureDescriptor(width, height, format, depth, 1), FilterMode.Point);
            if (rt) return rt;
        }
        return RenderTexture.GetTemporary(width, height, depth, format);
    }

    private static void Return(RenderTexture rt, CameraMotionBlur effect)
    {
        if (pools.TryGetValue(effect, out var pool))
            foreach (var slot in pool.slots)
                if (ReferenceEquals(rt, slot)) return;
        RenderTexture.ReleaseTemporary(rt);
    }

    // Only substitute allocation sites. The camera's original matrix/history code stays intact.
    internal static IEnumerable<CodeInstruction> Motion(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var get = AccessTools.DeclaredMethod(typeof(RenderTexture), nameof(RenderTexture.GetTemporary),
            new[] { typeof(int), typeof(int), typeof(int), typeof(RenderTextureFormat) });
        var release = AccessTools.DeclaredMethod(typeof(RenderTexture), nameof(RenderTexture.ReleaseTemporary));
        if (code.Count(c => c.Calls(get)) != 3 || code.Count(c => c.Calls(release)) != 3) return code;
        int index = 3;
        for (int i = code.Count - 1; i >= 0; i--)
        {
            bool acquire = code[i].Calls(get);
            if (!acquire && !code[i].Calls(release)) continue;
            code[i].operand = AccessTools.DeclaredMethod(typeof(FilterRtPool), acquire ? nameof(Rent) : nameof(Return));
            if (acquire) code.Insert(i, new CodeInstruction(OpCodes.Ldc_I4, --index));
            code.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
        }
        return code;
    }
}
