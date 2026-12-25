using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using static Potato.PotatoStats;

namespace Potato;

public sealed class DecorationGpuPassModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.MaskCompositeCache);
    public string DisplayName => "Decoration mask and filter passes";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings s) => (s.MaskCompositeCache && s.AlphaMaskObbZeroAlloc) ||
        (s.DecorationFilterPingPong && s.FilterReflectionAndBlitFix);

    // resources.assets 2899 alone has _MainTex/_Color/_Opacity/_Tile. Sprites/Tile (23) has
    // _MainTex/_Color/PixelSnap/RepeatX/RepeatY. Both sprite shaders use Cull Off and One
    // instead of Back and SrcAlpha. Even unit tiling cannot authorize a renderer swap.
    private const int MaxTargets = 1024, MaxContacts = 32;
    private static readonly Dictionary<scrVisualDecoration, Entry> entries = new();
    private static readonly HashSet<Sprite> immutable = new();
    private static scrDecorationManager manager;
    private static TextureManager holder;
    private static Shader mergeShader, alphaShader, grayShader, invertShader;
    private static bool masks, filters;
    [ThreadStatic] private static bool inside;
    [ThreadStatic] private static Entry pending;

    private static readonly MethodInfo gray = FilterGpuPassModule.Render(typeof(CameraFilterPack_Color_GrayScale));
    private static readonly MethodInfo invert = FilterGpuPassModule.Render(typeof(CameraFilterPack_Color_Invert));
    private static readonly AccessTools.FieldRef<CameraFilterPack_Color_GrayScale, Material> grayMaterial =
        AccessTools.FieldRefAccess<CameraFilterPack_Color_GrayScale, Material>("SCMaterial");
    private static readonly AccessTools.FieldRef<CameraFilterPack_Color_Invert, Material> invertMaterial =
        AccessTools.FieldRefAccess<CameraFilterPack_Color_Invert, Material>("SCMaterial");

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        RenderGuard.Install(harmony);
        var image = typeof(scrVisualDecoration);
        var boolean = new[] { typeof(bool) };
        var update = AccessTools.DeclaredMethod(image, "UpdateShader", boolean);
        RenderGuard.Watch(update);
        RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(scrDecorationManager), "LateUpdate", Type.EmptyTypes));
        RenderGuard.Watch(AccessTools.DeclaredMethod(image, "GetVisible", Type.EmptyTypes));
        RenderGuard.Watch(AccessTools.DeclaredMethod(image, "SetBlendMode", new[] { typeof(DecorationBlendMode) }));
        masks = ctx.Settings.MaskCompositeCache && RenderGuard.Active<AlphaMaskObbZeroAllocModule>();
        filters = ctx.Settings.DecorationFilterPingPong && RenderGuard.Active<FilterReflectionAndBlitFixModule>();
        if (masks)
        {
            RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(SpriteAlphaMaskUtils), "ApplyAlphaMaskToRT",
                new[] { image, typeof(Vector3), typeof(RenderTexture), typeof(RenderTexture), typeof(bool) }));
            RenderGuard.Watch(AccessTools.DeclaredMethod(typeof(SpriteAlphaMaskUtils), "UpdateAlphaMaskCache", new[] { image, typeof(bool) }));
        }
        if (filters)
        {
            RenderGuard.Watch(gray);
            RenderGuard.Watch(invert);
        }
        HarmonyMethod Hook(string name) => new(typeof(DecorationGpuPassModule), name);
        foreach (var method in new[] {
            AccessTools.DeclaredMethod(image, "OnDestroy", Type.EmptyTypes),
            AccessTools.DeclaredMethod(image, "SetDepth", new[] { typeof(int) }),
            AccessTools.DeclaredMethod(image, "SetBlendMode", new[] { typeof(DecorationBlendMode) }),
            AccessTools.DeclaredMethod(image, "SetMaskingDepth", new[] { typeof(bool), typeof(int?), typeof(int?) }),
            AccessTools.DeclaredMethod(image, "SetMaskingDepth", new[] { typeof(int?), typeof(int?) }),
            AccessTools.DeclaredMethod(image, "SetMaskingType", new[] { typeof(MaskingType) }),
            AccessTools.DeclaredMethod(image, "SetMaskingTarget", new[] { typeof(string) }),
            AccessTools.DeclaredMethod(image, "SetSprite", new[] { typeof(Sprite) }),
            AccessTools.DeclaredMethod(image, "SetSprite", new[] { typeof(TextureManager.CustomSprite), typeof(bool) })
        })
        {
            RenderGuard.Watch(method);
            harmony.Patch(method, prefix: Hook(nameof(Forget)));
        }
        harmony.Patch(update,
            prefix: new HarmonyMethod(typeof(DecorationGpuPassModule), nameof(Before)) { priority = Priority.Last },
            postfix: Hook(nameof(After)), finalizer: Hook(nameof(Finish)));
    }

    public void OnResetCaches()
    {
        RenderGuard.ResetLevel();
        Invalidate();
        if (RenderGuard.Active<DecorationGpuPassModule>()) RenderGuard.CheckOwners();
        else masks = filters = false;
    }

    internal static void Invalidate()
    {
        entries.Clear();
        immutable.Clear();
        manager = null;
        holder = null;
        pending = null;
        mergeShader = alphaShader = grayShader = invertShader = null;
    }

    private static void Forget(scrVisualDecoration __instance)
    {
        if (entries.Count != 0) entries.Remove(__instance);
        if (ReferenceEquals(pending?.Image, __instance)) pending = null;
    }

    private static bool Ready(scrVisualDecoration d, Material mat, out Texture2D source, out RenderTexture rt)
    {
        source = null;
        rt = null;
        if (!RenderGuard.Gameplay(editor: true) || ADOBase.controller.disableV15Features || d.manager != ADOBase.controller.decorationManager ||
            d.GetType() != typeof(scrVisualDecoration) || d.decType != DecorationType.Image || d.sourceLevelEvent == null ||
            (d.sourceLevelEvent.TryGet<string>("components", out var extra) && !string.IsNullOrEmpty(extra)) ||
            !d.GetVisible() || d.blendModeEffect == null || d.meshBlendModeEffect == null ||
            d.blendModeEffect.enabled || d.meshBlendModeEffect.enabled || d.spriteRenderer == null ||
            d.spriteRenderer.sprite == null || d.meshRenderer == null || !d.meshRenderer.enabled || !d.meshRenderer.isVisible ||
            d.meshRendererObj == null || !d.meshRendererObj.activeInHierarchy || d.meshRenderer.HasPropertyBlock() || mat == null ||
            d.meshRenderer.sharedMaterial != mat || mat.shader != scrDecorationManager.visualDecoShader ||
            mat.mainTexture is not RenderTexture output || output == null || output == RenderTexture.active ||
            !output.IsCreated() || output.antiAliasing != 1 || output.useMipMap || output.useDynamicScale ||
            output.memorylessMode != RenderTextureMemoryless.None ||
            output.dimension != TextureDimension.Tex2D || output.format != RenderTextureFormat.ARGB32 ||
            output.depth < 24 || output.enableRandomWrite || d.manager.imageHolder == null ||
            d.manager.imageHolder != ADOBase.customLevel.imgHolder || GL.invertCulling) return false;
        if (manager != d.manager || holder != d.manager.imageHolder)
        {
            Invalidate();
            manager = d.manager;
            holder = manager.imageHolder;
            foreach (var asset in holder.customSprites.Values)
                if (asset?.sprite != null && asset.texture != null && !asset.texture.isReadable)
                    immutable.Add(asset.sprite);
            mergeShader = Shader.Find("ADOFAI/MergeSprite");
            alphaShader = Shader.Find("ADOFAI/SpriteAlphaMask");
            grayShader = Shader.Find("CameraFilterPack/Color_GrayScale");
            invertShader = Shader.Find("CameraFilterPack/Color_Invert");
        }
        source = d.spriteRenderer.sprite.texture;
        rt = output;
        return Immutable(d.spriteRenderer.sprite, source) && source.width == rt.width && source.height == rt.height &&
            ValidMaterial(RDC.data.spriteAlphaMask, alphaShader, 3) && RDC.data.spriteAlphaMask.GetShaderPassEnabled("FORWARD") &&
            UnitUV(RDC.data.spriteAlphaMask, ShaderPropertyIds.MainTex) && UnitUV(RDC.data.spriteAlphaMask, ShaderPropertyIds.AlphaTex);
    }

    private static bool Immutable(Sprite sprite, Texture2D texture) =>
        immutable.Contains(sprite) && texture != null && !texture.isReadable && !texture.streamingMipmaps;

    private static bool UnitUV(Material mat, int id) =>
        mat.GetTextureScale(id).Equals(Vector2.one) && mat.GetTextureOffset(id).Equals(Vector2.zero);

    private static bool ValidMaterial(Material mat, Shader shader, int passes) =>
        mat != null && shader != null && shader.isSupported && mat.shader == shader && mat.passCount == passes &&
        !mat.enableInstancing && !mat.IsKeywordEnabled("STEREO_INSTANCING_ON") && !mat.IsKeywordEnabled("UNITY_SINGLE_PASS_STEREO") &&
        !mat.IsKeywordEnabled("STEREO_MULTIVIEW_ON") && !mat.IsKeywordEnabled("STEREO_CUBEMAP_RENDER_ON");

    // Both audited pass-0 fragments use texture UVs and mask uniforms only. All slots except
    // the first transform are rebound or explicitly disabled by Composite for each group.
    private static bool ValidMerge(Material m) => ValidMaterial(m, mergeShader, 3) && m.GetShaderPassEnabled("FORWARD") &&
        m.GetVector(ShaderPropertyIds.Texture1Scale).Equals(new Vector4(1, 1, 0, 0)) &&
        m.GetVector(ShaderPropertyIds.Texture1Pos).Equals(Vector4.zero) && m.GetFloat(ShaderPropertyIds.Texture1Rot) == 0 &&
        UnitUV(m, SpriteAlphaMask.ShaderProperty_Texture1) && UnitUV(m, SpriteAlphaMask.ShaderProperty_Texture2) &&
        UnitUV(m, SpriteAlphaMask.ShaderProperty_Texture3) && UnitUV(m, SpriteAlphaMask.ShaderProperty_Texture4) &&
        UnitUV(m, SpriteAlphaMask.ShaderProperty_Texture5);

    private static bool Before(scrVisualDecoration __instance, bool disable, MaskingType ___maskingType,
        DecorationBlendMode ___blendMode, bool ___meshRendererEnabled, Material ___meshRendererMat, out bool __state)
    {
        var d = __instance;
        __state = false;
        if (inside)
        {
            pending = null;
            entries.Remove(d);
            return true;
        }
        // Legacy LogicUpdate calls UpdateShader(true) even for invisible rows.
        // Once mesh mode is off the only stock write repeats the same false bit.
        if (disable && !___meshRendererEnabled && ___maskingType == MaskingType.None &&
            ___blendMode == DecorationBlendMode.None && entries.Count == 0 &&
            ADOBase.isScnGame && !ADOBase.isLevelEditor) return false;
        bool mask = ___maskingType == MaskingType.VisibleInsideMask || ___maskingType == MaskingType.VisibleOutsideMask;
        if (!mask && entries.Count > 0) entries.Remove(d);
        bool eligible = mask ? masks && Main.Settings.MaskCompositeCache && d.cfpCache is { Length: 0 } :
            filters && Main.Settings.DecorationFilterPingPong && ___maskingType == MaskingType.None && d.cfpCache is { Length: > 0 };
        if (!eligible || disable || !___meshRendererEnabled || ___blendMode != DecorationBlendMode.None ||
            !Ready(d, ___meshRendererMat, out var source, out var rt))
        {
            if (mask) entries.Remove(d);
            return true;
        }
        inside = __state = true;
        if (!mask) return !PingPong(d, source, rt, ___meshRendererMat);

        MaskCacheLookups++;
        bool outside = ___maskingType == MaskingType.VisibleOutsideMask;
        var sprite = d.spriteRenderer.sprite;
        var bounds = sprite.bounds;
        var size = (Vector3)((Vector2)bounds.size * d.scaleVec);
        var transform = d.transform;
        var position = transform.position;
        float rotation = transform.eulerAngles.z;
        var key = new MaskKey(position, size, rotation, position, position, bounds, source.updateCount);
        if (!key.Valid || !ValidMerge(RDC.data.mergeSprite))
        {
            MaskCacheMisses++;
            MaskTargetMisses++;
            entries.Remove(d);
            return true;
        }
        if (!entries.TryGetValue(d, out var entry))
        {
            MaskColdMisses++;
            if (entries.Count >= MaxTargets) entries.Clear();
            entries.Add(d, entry = new Entry { Image = d });
        }
        else if (!entry.Matches(d, ___meshRendererMat, rt, sprite, source, key, outside)) MaskTargetMisses++;
        else
        {
            if (entry.MatchesContacts(position, size, rotation))
            {
                Upload(d, source, rt, ___meshRendererMat, 1, 1);
                MaskCacheHits++;
                MaskContacts += entry.Count;
                MaskBlitsSkipped += BlitsSaved(entry.Count, outside);
                return false;
            }
            MaskContactMisses++;
        }
        MaskCacheMisses++;
        entry.Begin(d, ___meshRendererMat, rt, sprite, source, key, outside);
        pending = entry;
        return true;
    }

    internal static void Record(scrVisualDecoration d, RenderTexture rt, List<SpriteAlphaMask> hits, bool outside)
    {
        var e = pending;
        if (e == null || e.Image != d || e.Output != rt || e.Outside != outside) return;
        MaskContacts += hits.Count;
        e.Candidates = d.alphaMaskCache;
        e.Recorded = e.RecordContacts(hits);
    }

    private static void After(scrVisualDecoration __instance, bool __state)
    {
        var e = pending;
        if (!__state || e == null || !e.Recorded || e.Image != __instance || !e.Current ||
            !Ready(__instance, e.Material, out _, out var output) || output != e.Output ||
            e.Renderer != __instance.meshRenderer || e.Candidates != __instance.alphaMaskCache) return;
        e.OutputVersion = output.updateCount;
        e.Valid = true;
    }

    private static void Finish(scrVisualDecoration __instance, bool __state, Exception __exception)
    {
        if (__exception != null) entries.Remove(__instance);
        if (!__state) return;
        pending = null;
        inside = false;
    }

    public static int BlitsSaved(int contacts, bool outside) =>
        contacts == 0 ? (outside ? 2 : 1) : 2 + (contacts + 3) / 4;

    public readonly struct MaskKey
    {
        private readonly uint revision;
        private readonly float rotation;
        private readonly Vector3 position, size, pivot, center;
        private readonly Bounds bounds;

        public MaskKey(Vector3 position, Vector3 size, float rotation, Vector3 pivot, Vector3 center, Bounds bounds, uint revision)
        {
            this.position = position;
            this.size = size.x != 0 && size.y != 0 && MeshChunkBuilder.Finite(rotation) &&
                MeshChunkBuilder.Finite(position) && MeshChunkBuilder.Finite(size) && MeshChunkBuilder.Finite(pivot) &&
                MeshChunkBuilder.Finite(center) && MeshChunkBuilder.Finite(bounds.center) &&
                MeshChunkBuilder.Finite(bounds.extents) ? size : default;
            this.rotation = rotation;
            this.pivot = pivot;
            this.center = center;
            this.bounds = bounds;
            this.revision = revision;
        }

        internal bool Valid => size.x != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool Matches(in MaskKey a, in MaskKey b)
        {
            // Sequential, blittable key: revision + rotation, four vectors and two bounds vectors.
            // An invalid key has zero size, so matching a valid key also proves b is valid.
            if (!a.Valid || sizeof(MaskKey) != 10 * sizeof(ulong)) return false;
            fixed (MaskKey* left = &a, right = &b)
            {
                var x = (ulong*)left;
                var y = (ulong*)right;
                return x[0] == y[0] && x[1] == y[1] && x[2] == y[2] && x[3] == y[3] && x[4] == y[4] &&
                    x[5] == y[5] && x[6] == y[6] && x[7] == y[7] && x[8] == y[8] && x[9] == y[9];
            }
        }
    }

    private readonly struct Sampling
    {
        private readonly Texture texture;
        private readonly int width, height, format, mips, aniso;
        private readonly bool srgb;
        private readonly float bias;
        private readonly FilterMode filter;
        private readonly TextureWrapMode u, v;

        internal Sampling(Texture t)
        {
            texture = t;
            width = t.width;
            height = t.height;
            format = (int)t.graphicsFormat;
            mips = t.mipmapCount;
            srgb = t.isDataSRGB;
            filter = t.filterMode;
            aniso = t.anisoLevel;
            bias = t.mipMapBias;
            u = t.wrapModeU;
            v = t.wrapModeV;
        }

        internal bool Matches(Texture t) => ReferenceEquals(texture, t) && width == t.width && height == t.height &&
            format == (int)t.graphicsFormat && mips == t.mipmapCount && srgb == t.isDataSRGB && filter == t.filterMode &&
            aniso == t.anisoLevel && bias == t.mipMapBias && u == t.wrapModeU && v == t.wrapModeV;
    }

    private struct Contact
    {
        internal SpriteAlphaMask Mask;
        internal Sprite Sprite;
        internal Transform Pivot, Child;
        internal MaskKey Key;
        internal Sampling Source;
        internal string Tag;
    }

    private sealed class Entry
    {
        internal scrVisualDecoration Image;
        internal MeshRenderer Renderer;
        internal Material Material;
        internal RenderTexture Output;
        internal List<SpriteAlphaMask> Candidates;
        internal bool Valid, Recorded, Outside;
        internal uint OutputVersion;
        private Sprite sprite;
        private Material merge, alpha;
        private MaskKey target;
        private Sampling input, output;
        private RenderTextureDescriptor descriptor;
        private ColorSpace space;
        private bool srgbWrite;
        private int generation;
        private Contact[] contacts = Array.Empty<Contact>();
        internal int Count;
        internal bool Current => generation == LevelLifecycle.DecorationGeneration;

        internal void Begin(scrVisualDecoration d, Material mat, RenderTexture rt, Sprite s, Texture2D texture, in MaskKey key, bool outside)
        {
            Recorded = Valid = false;
            generation = LevelLifecycle.DecorationGeneration;
            Renderer = d.meshRenderer;
            Material = mat;
            sprite = s;
            Output = rt;
            Outside = outside;
            merge = RDC.data.mergeSprite;
            alpha = RDC.data.spriteAlphaMask;
            descriptor = rt.descriptor;
            target = key;
            input = new Sampling(texture);
            output = new Sampling(rt);
            space = QualitySettings.activeColorSpace;
            srgbWrite = GL.sRGBWrite;
        }

        internal bool Matches(scrVisualDecoration d, Material mat, RenderTexture rt, Sprite s, Texture2D texture, in MaskKey key, bool outside) =>
            Valid && Current && Outside == outside && ReferenceEquals(Image, d) && ReferenceEquals(Renderer, d.meshRenderer) &&
            ReferenceEquals(sprite, s) && ReferenceEquals(Material, mat) && ReferenceEquals(Output, rt) &&
            ReferenceEquals(merge, RDC.data.mergeSprite) && ReferenceEquals(alpha, RDC.data.spriteAlphaMask) &&
            Candidates == d.alphaMaskCache && Candidates != null && OutputVersion == rt.updateCount &&
            MaskKey.Matches(target, key) && input.Matches(texture) && output.Matches(rt) &&
            space == QualitySettings.activeColorSpace && srgbWrite == GL.sRGBWrite && SameDescriptor(descriptor, rt.descriptor);

        internal bool RecordContacts(List<SpriteAlphaMask> hits)
        {
            if (hits.Count > MaxContacts) return false;
            if (hits.Count > contacts.Length) contacts = new Contact[hits.Count];
            else if (hits.Count < Count) Array.Clear(contacts, hits.Count, Count - hits.Count);
            Count = hits.Count;
            for (int i = 0; i < hits.Count; i++)
            {
                var mask = hits[i];
                var s = mask.sprite;
                var pivot = mask.pivotTrans;
                var child = mask.childTrans;
                if (s == null || pivot == null) return false;
                var texture = s.texture;
                if (!Immutable(s, texture)) return false;
                var origin = pivot.position;
                var key = new MaskKey(mask.transform.position, mask.maskSize, pivot.eulerAngles.z, origin,
                    child == null ? origin : child.position, s.bounds, texture.updateCount);
                if (!key.Valid) return false;
                contacts[i] = new Contact { Mask = mask, Sprite = s, Pivot = pivot, Child = child, Key = key,
                    Source = new Sampling(texture), Tag = mask.targetTag };
            }
            return true;
        }

        internal bool MatchesContacts(Vector3 position, Vector3 size, float rotation)
        {
            // A stable list can still contain moving masks. Check overlap and ordered keys
            // in one pass, reading each transform and sprite bounds only once.
            var target = FastObbCollision.Prepare(position, size, rotation);
            int index = 0;
            foreach (var mask in Candidates)
            {
                if (!mask || !mask.gameObject.activeSelf) return false;
                var s = mask.sprite;
                var pivot = mask.pivotTrans;
                if (s == null || pivot == null) return false;
                var bounds = s.bounds;
                Vector3 extent = (Vector2)bounds.size * (Vector2)pivot.localScale;
                var pos = mask.transform.position;
                float angle = pivot.eulerAngles.z;
                bool hit = FastObbCollision.CheckTouched(target, FastObbCollision.Prepare(pos, extent, angle), out bool rejected);
                MaskArrayAllocsAvoided += 3;
                if (rejected) MaskObbChecksAvoided++;
                if (!hit) continue;
                if (index == Count) return false;
                ref var old = ref contacts[index++];
                var child = mask.childTrans;
                if (!ReferenceEquals(old.Mask, mask) || !ReferenceEquals(old.Sprite, s) ||
                    !ReferenceEquals(old.Pivot, pivot) || !ReferenceEquals(old.Child, child) || old.Tag != mask.targetTag)
                    return false;
                var texture = s.texture;
                if (!Immutable(s, texture)) return false;
                var origin = pivot.position;
                var key = new MaskKey(pos, extent, angle, origin, child == null ? origin : child.position, bounds, texture.updateCount);
                if (!MaskKey.Matches(old.Key, key) || !old.Source.Matches(texture)) return false;
            }
            return index == Count;
        }
    }

    private static bool SameDescriptor(in RenderTextureDescriptor a, in RenderTextureDescriptor b) =>
        a.width == b.width && a.height == b.height && a.volumeDepth == b.volumeDepth && a.msaaSamples == b.msaaSamples &&
        a.graphicsFormat == b.graphicsFormat && a.depthStencilFormat == b.depthStencilFormat && a.stencilFormat == b.stencilFormat &&
        a.dimension == b.dimension && a.flags == b.flags && a.mipCount == b.mipCount && a.sRGB == b.sRGB &&
        a.vrUsage == b.vrUsage && a.memoryless == b.memoryless && a.shadowSamplingMode == b.shadowSamplingMode;

    private static void Upload(scrVisualDecoration d, Texture2D texture, RenderTexture rt, Material mat, float x, float y)
    {
        mat.SetColor(ShaderPropertyIds.Color, d.color);
        mat.SetFloat(ShaderPropertyIds.Opacity, d.opacity);
        mat.SetVector(ShaderPropertyIds.Tile, new Vector4(x, y, 0, 0));
        if (d.spriteRenderer.enabled) d.spriteRenderer.enabled = false;
        d.meshRenderer.transform.localScale = new Vector3(texture.width / 100f, texture.height / 100f, 1);
        // Ready requires both meshRendererEnabled and activeSelf, so EnableMeshRenderer(true) is a no-op.
        mat.mainTexture = rt;
    }

    private static bool PingPong(scrVisualDecoration d, Texture2D source, RenderTexture output, Material mat)
    {
        // 2582/2584: one RGBA pass, Cull Off, ZTest Always, ZWrite Off, One/Zero, no discard.
        // The preceding stock frame must already have resolved the exact non-public overload and material.
        if (QualitySettings.activeColorSpace != ColorSpace.Gamma || output.sRGB || GL.sRGBWrite ||
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLCore || SystemInfo.graphicsUVStartsAtTop) return false;
        using var lease = ScratchList<(MonoBehaviour component, MethodInfo method)>.Rent();
        var chain = lease.Value;
        foreach (var effect in d.cfpCache)
        {
            if (!effect) return false;
            if (!effect.enabled) continue;
            MethodInfo method;
            Material material;
            if (effect.GetType() == typeof(CameraFilterPack_Color_GrayScale) &&
                effect is CameraFilterPack_Color_GrayScale g && g.SCShader == grayShader)
            {
                method = gray;
                material = grayMaterial(g);
            }
            else if (effect.GetType() == typeof(CameraFilterPack_Color_Invert) &&
                effect is CameraFilterPack_Color_Invert inv && inv.SCShader == invertShader)
            {
                method = invert;
                material = invertMaterial(inv);
            }
            else return false;
            if (method == null || !manager.filterOnRenderImageCache.TryGetValue(method.DeclaringType.Name, out var cached) ||
                cached != method || !ValidMaterial(material, method == gray ? grayShader : invertShader, 1) ||
                !UnitUV(material, ShaderPropertyIds.MainTex)) return false;
            chain.Add((effect, method));
        }
        if (chain.Count == 0) return false;
        var active = RenderTexture.active;
        RenderTexture a = null, b = null;
        try
        {
            a = source.GetTempRT();
            b = source.GetTempRT();
            if (a == null || b == null || a == b || a == output || b == output || a == active || b == active ||
                !Compatible(a, output) || !Compatible(b, output)) return false;
            output.Clear();
            Graphics.Blit(source, a);
            foreach (var (component, method) in chain)
            {
                FilterReflectionAndBlitFixModule.Invoke(method, component, a, b);
                if (method == gray) FilterGrayScale++;
                else FilterInvert++;
                (a, b) = (b, a);
            }
            var alpha = RDC.data.spriteAlphaMask;
            alpha.SetTexture(ShaderPropertyIds.AlphaTex, source);
            // The previous masked image may have rotated the shared alpha sampler.
            alpha.SetFloat(ShaderPropertyIds.ARot, 0f);
            alpha.SetFloat(ShaderPropertyIds.VisibleOutsideMask, 0f);
            // Blit supplies _MainTex. Do not store the temporary on the shared material.
            Graphics.Blit(a, output, alpha, 0);
            Upload(d, source, output, mat, d.repeatX, d.repeatY);
            FilterChains++;
            FilterPingPongBlitsSkipped += chain.Count;
            return true;
        }
        finally
        {
            RenderTexture.active = active;
            if (b != null && b != output && b != active && b != a) RenderTexture.ReleaseTemporary(b);
            if (a != null && a != output && a != active) RenderTexture.ReleaseTemporary(a);
        }
    }

    private static bool Compatible(RenderTexture temp, RenderTexture output) =>
        temp.IsCreated() && SameDescriptor(temp.descriptor, output.descriptor) &&
        temp.filterMode == output.filterMode && temp.wrapModeU == output.wrapModeU && temp.wrapModeV == output.wrapModeV &&
        temp.anisoLevel == output.anisoLevel && temp.mipMapBias == output.mipMapBias;
}
