using System;
using System.Collections.Generic;
using UnityEngine;

namespace Potato;

internal static partial class DecoBatch
{
    internal static DecoStore owner;
    internal static uint[] effective;
    internal static Row[] rows;
    private static int[] pending;
    private static DecoDirty[] marks;
    private static int count;
    private static readonly Dictionary<Sprite, Shape> shapes = new();
    private static readonly List<View> views = new();
    private static View current;
    private static Shader legacy, modern;
    private static Transform parent;
    private static readonly Dictionary<Texture2D, int> repeats = new();
    private static readonly Dictionary<(DecorationBlendMode, bool), Material> blends = new();
    private static Material grab;

    internal static bool PrepareBlend(scrDecorationManager manager, in DecoState state)
    {
        if (!Draws(state)) return true;
        if ((state.Blend != DecorationBlendMode.None || state.Mask != MaskingType.None) &&
            (!state.Legacy || !ProgramReady() || blendPrograms == null)) return false;
        if (state.Blend == DecorationBlendMode.None) return true;
        if (!state.Tile.Equals(Vector2.one)) return false;
        var key = (state.Blend, state.Smooth);
        if (blends.TryGetValue(key, out var existing)) return existing;
        blends[key] = null;
        var go = UnityEngine.Object.Instantiate(manager.prefab_visualDecoration, manager.transform);
        try
        {
            var image = go.GetComponent<scrVisualDecoration>();
            image.smoothing = state.Smooth;
            image.spriteRenderer.sprite = state.Sprite;
            image.SetBlendMode(state.Blend);
            var effect = image.blendModeEffect;
            effect.InitializeComponentExtension();
            if (!effect.IsComponentExtensionValid || effect.MaskMode != BlendModes.MaskMode.Disabled ||
                effect.RenderMode != BlendModes.RenderMode.SelfWithScreen ||
                effect.ShaderFamily != "SpritesDefault" || effect.UsePointSampling == state.Smooth ||
                !PlainBlock(image.spriteRenderer)) return false;
            var name = BlendModes.ShaderUtilities.BuildShaderName(effect.ShaderFamily, effect.RenderMode, false,
                effect.FramebufferEnabled, effect.UnifiedGrabEnabled);
            var original = image.spriteRenderer.sharedMaterial;
            if (!original || !original.shader.isSupported || original.shader.name != name ||
                original.renderQueue != 3000 || original.passCount < 1 || !original.HasProperty("_MainTex") ||
                original.GetColor("_Color") != Color.white || original.GetColor("_RendererColor") != Color.white ||
                !original.IsKeywordEnabled(BlendModes.ShaderUtilities.ToShaderKeyword(effect.BlendMode))) return false;
            // Copy the initialized stock variant, including stencil, keywords and pass state.
            blends[key] = new Material(original) { hideFlags = HideFlags.HideAndDontSave };
            // The queue puts the one screen copy of a depth in front of all its rows.
            if (!grab) grab = new Material(original) { hideFlags = HideFlags.HideAndDontSave, renderQueue = 2999 };
            return true;
        }
        finally
        {
            go.SetActive(false);
            UnityEngine.Object.Destroy(go);
        }
    }

    // SpriteRenderer always publishes its texture in a block. Any other override would be lost in the batch.
    private static bool PlainBlock(SpriteRenderer renderer)
    {
        var block = new MaterialPropertyBlock();
        renderer.GetPropertyBlock(block);
        if (block.isEmpty) return true;
        if (block.GetTexture("_MainTex") != renderer.sprite.texture) return false;
        foreach (string name in new[] { "_Color", "_RendererColor", "_Flip", "_AlphaTex", "_EnableExternalAlpha", "_MainTex_ST" })
            if (block.HasProperty(name)) return false;
        return true;
    }

    internal struct Row
    {
        internal bool Owned;
        internal Shape Image;
        internal int Leaf, LayerValue;
        internal Quad Fixed;
    }

    internal sealed class Shape
    {
        internal Texture2D Texture;
        internal Vector2 Size;
        internal Quad Local;
        internal Vector2 A, B, C, D;
        internal bool Alternate;
        internal OpaqueParts Opaque;
    }

    // TextureManager uses centered, full-texture FullRect sprites. Read actual
    // vertex positions once; regenerating them from pixels can round differently.
    internal static Shape Image(Sprite sprite)
    {
        if (sprite is null) return null;
        if (shapes.TryGetValue(sprite, out var result)) return result;
        if (!sprite || sprite.packed || sprite.pixelsPerUnit != 100 || !sprite.texture) return null;
        var t = sprite.texture;
        if (!sprite.rect.Equals(new Rect(0, 0, t.width, t.height)) ||
            !sprite.pivot.Equals(new Vector2(t.width * .5f, t.height * .5f))) return null;
        var p = sprite.vertices;
        var uv = sprite.uv;
        var triangles = sprite.triangles;
        if (p.Length != 4 || uv.Length != 4 || triangles.Length != 6) return null;
        result = new Shape();
        Quad local = default;
        int mask = 0;
        for (int i = 0; i < 4; i++)
        {
            float x = Mathf.Round(uv[i].x), y = Mathf.Round(uv[i].y);
            if (x is not (0 or 1) || y is not (0 or 1) ||
                Mathf.Abs(uv[i].x - x) > .000001f || Mathf.Abs(uv[i].y - y) > .000001f) return null;
            if (x == 0)
            {
                if (y == 0) { local.A = p[i]; result.A = uv[i]; mask |= 1; }
                else { local.B = p[i]; result.B = uv[i]; mask |= 2; }
            }
            else if (y == 1) { local.C = p[i]; result.C = uv[i]; mask |= 4; }
            else { local.D = p[i]; result.D = uv[i]; mask |= 8; }
        }
        if (mask != 15 || local.A.x != local.B.x || local.B.y != local.C.y ||
            local.C.x != local.D.x || local.D.y != local.A.y) return null;
        // Preserve the stock diagonal even for FullRect sprites with rounded UVs.
        int shared = 0;
        foreach (var index in triangles) if (index >= 4) return null;
        for (int j = 0; j < 6; j += 3)
            if (triangles[j] == triangles[j + 1] || triangles[j] == triangles[j + 2] ||
                triangles[j + 1] == triangles[j + 2]) return null;
        for (int i = 0; i < 3; i++)
        {
            var k = triangles[i];
            if (k != triangles[3] && k != triangles[4] && k != triangles[5]) continue;
            shared |= uv[k].Equals(result.A) ? 1 : uv[k].Equals(result.B) ? 2 : uv[k].Equals(result.C) ? 4 : 8;
        }
        if (shared is not (5 or 10)) return null;
        result.Alternate = shared == 10;
        result.Texture = t;
        result.Local = local;
        result.Size = new(t.width / 100f, t.height / 100f);
        return shapes[sprite] = result;
    }

    internal static bool Supports(in DecoState state)
    {
        if (state.Placement is not (DecPlacementType.Tile or DecPlacementType.Global or
            DecPlacementType.Camera or DecPlacementType.CameraAspect or DecPlacementType.RedPlanet or DecPlacementType.BluePlanet or DecPlacementType.GreenPlanet) ||
            state.Multiplier.x == 0 || state.Multiplier.y == 0 ||
            state.TextureScale.x == 0 || state.TextureScale.y == 0 ||
            !MeshChunkBuilder.Finite(state.Tile) || !MeshChunkBuilder.Finite(state.Color) ||
            !MeshChunkBuilder.Finite(state.Opacity) || Image(state.Sprite) == null) return false;
        if (state.Legacy)
        {
            var shader = scrDecorationManager.tileShader;
            if (legacy is not null && legacy == shader) return true;
            // sharedassets4:23 multiplies COLOR0 by white and UV by RepeatX/Y.
            if (!shader || !shader.isSupported || shader != Shader.Find("Sprites/Tile") ||
                shader.passCount != 1 || QualitySettings.activeColorSpace != ColorSpace.Gamma ||
                shader.FindPropertyIndex("RepeatX") < 0 || shader.FindPropertyIndex("RepeatY") < 0 ||
                shader.FindPropertyIndex("_MainTex") < 0 || shader.FindPropertyIndex("_Color") < 0) return false;
            legacy = shader;
        }
        else
        {
            var shader = scrDecorationManager.visualDecoShader;
            if (modern is not null && modern == shader) return true;
            if (!shader || !shader.isSupported || shader != Shader.Find("Hidden/BlendModes/VisualDeco/Grab") ||
                shader.passCount is < 1 or > 2 || shader.FindPropertyIndex("_MainTex") < 0 ||
                shader.FindPropertyIndex("_Color") < 0 || shader.FindPropertyIndex("_Opacity") < 0 ||
                shader.FindPropertyIndex("_Tile") < 0) return false;
            modern = shader;
        }
        return true;
    }

    // DecoStore.PlaceMasks handles the mask sources, and PlaceObjects the external rows.
    private static bool Draws(in DecoState s) => s.Native is null && !s.External && s.Mask != MaskingType.Mask;

    internal static void Bind(DecoStore store)
    {
        if (owner != null) Clear();
        if (store == null) return;
        owner = store;
        parent = scrDecorationManager.instance.transform;
        int n = store.Count;
        int owned = 0;
        for (int id = 0; id < n; id++) if (Draws(store.At(id))) owned++;
        if (owned == 0) { Clear(); return; }
        effective = new uint[(n + 31) >> 5];
        rows = new Row[n];
        pending = new int[owned];
        marks = new DecoDirty[n];
        BuildTrees(owned);
        for (int id = 0; id < n; id++)
        {
            ref var s = ref store.At(id);
            if (!Draws(s)) continue;
            if (!PrepareBlend(scrDecorationManager.instance, s)) throw new InvalidOperationException("Blend template invalidated");
            rows[id].Owned = true;
            Dirty(id, DecoDirty.All);
        }
        // A rebind can follow a Clear after preflight.
        legacy = scrDecorationManager.tileShader;
        modern = scrDecorationManager.visualDecoShader;
        RefreshWrap();
        CompileSlots(store);
        CreateCells(store);
        foreach (var camera in Camera.allCameras) Warm(camera);
        Warm(ADOBase.controller.camy.camobj);
        Warm(ADOBase.controller.camy.BGcam);
        Warm(ADOBase.controller.camy.Bgcamstatic);
        Warm(ADOBase.controller.camy.Overlaycam);
        Warm(ADOBase.controller.camy.PausePlanetsCam);
        WarmShaders();
        if (owned < DecoWorkers.Threshold) return;
        DecoWorkers.Start();
        // Scripts have moved the rows and the camera by now, and the canvases keep this thread busy.
        Canvas.willRenderCanvases += Prepare;
    }

    private static void WarmShaders()
    {
        var collection = new ShaderVariantCollection();
        void Add(Material m)
        {
            if (!m) return;
            var variant = new ShaderVariantCollection.ShaderVariant(m.shader,
                UnityEngine.Rendering.PassType.Normal, m.shaderKeywords);
            collection.Add(variant);
        }
        try
        {
            foreach (var template in blends.Values) Add(template);
            if (views.Count > 0) views[0].Warm(Add);
            if (collection.variantCount != 0) collection.WarmUp();
        }
        catch (ArgumentException ex)
        {
            // Some player builds strip variant metadata but retain the actual pass.
            Main.Warn($"Decoration shader warm-up unavailable: {ex.Message}");
        }
        finally { UnityEngine.Object.Destroy(collection); }
    }

    private static void Warm(Camera camera)
    {
        if (!camera || (camera.cullingMask & ((1 << 7) | (1 << 9))) == 0) return;
        foreach (var view in views) if (ReferenceEquals(view.Camera, camera)) return;
        views.Add(new View(camera));
    }

    // Native LateUpdate aggregates repeats across a source image, including
    // hidden rows. SetSprite swaps alone do not request another tiling pass.
    internal static void RefreshWrap()
    {
        repeats.Clear();
        if (owner == null || !ADOBase.controller.disableV15Features) return;
        for (int id = 0; id < rows.Length; id++)
        {
            ref var s = ref owner.At(id);
            if (rows[id].Owned && s.Legacy && rows[id].Image != null) Include(rows[id].Image.Texture, s.Tile.x, s.Tile.y);
        }
        if (repeats.Count == 0) return;
        for (int id = 0; id < rows.Length; id++)
        {
            if (owner.At(id).Native is scrVisualDecoration d && d.spriteRenderer.sprite &&
                repeats.ContainsKey(d.spriteRenderer.sprite.texture))
                Include(d.spriteRenderer.sprite.texture, d.repeatX, d.repeatY);
        }
        void Include(Texture2D texture, float x, float y)
        {
            repeats.TryGetValue(texture, out int bits);
            repeats[texture] = bits | (x != 1 ? 1 : 0) | (y != 1 ? 2 : 0);
        }
    }

    private static bool Visible(in DecoState s) => s.Visible && !s.ForceHide &&
        s.Color.a * s.Opacity > 0 && s.Scale.x != 0 && s.Scale.y != 0;

    internal static void Dirty(int id, DecoDirty dirty)
    {
        if (owner == null || (uint)id >= rows.Length || !rows[id].Owned || dirty == 0) return;
        Finish();
        ref var row = ref rows[id];
        ref var s = ref owner.At(id);
        if ((dirty & DecoDirty.Image) != 0)
        {
            row.Image = Image(s.Sprite);
            if (!s.Legacy && row.Image != null) row.Image.Texture.wrapMode = TextureWrapMode.Clamp;
        }
        if ((dirty & DecoDirty.Order) != 0) row.LayerValue = SortingLayer.GetLayerValueFromID(s.SortingLayer);
        bool next = row.Image != null && Visible(s), previous = Effective(id);
        if (!next && !previous) return;
        if (next != previous) { SetLive(id, next); dirty = DecoDirty.All; }
        if (marks[id] == 0) pending[count++] = id;
        marks[id] |= dirty;
    }

    // Runs on worker threads. True when Dirty would only record the change of a shown row or ignore that of a hidden one.
    internal static bool Steady(int id, DecoStore store, in DecoState s, DecoDirty dirty, out bool shown)
    {
        shown = false;
        if (!ReferenceEquals(owner, store) || !rows[id].Owned || (dirty & ~(DecoDirty.Pose | DecoDirty.Color)) != 0) return false;
        shown = rows[id].Image != null && Visible(s);
        return shown == Effective(id);
    }

    // Dirty for a steady, shown row. The workers must be idle.
    internal static void Note(int id, DecoDirty dirty)
    {
        if (marks[id] == 0) pending[count++] = id;
        marks[id] |= dirty;
    }

    internal static void Remove(int id)
    {
        if (owner == null || (uint)id >= rows.Length || !rows[id].Owned) return;
        Finish();
        ref var row = ref rows[id];
        row.Owned = false;
        if (Effective(id)) SetLive(id, false);
        if (marks[id] == 0) pending[count++] = id;
        marks[id] = DecoDirty.All;
    }

    // The view whose rows the workers read now.
    private static View ahead;

    // Cameras without decorations render first. The workers use that time for the last view,
    // and Draw repeats the work if its camera moves in the meantime.
    private static void Prepare()
    {
        if (ahead != null || count == 0 || liveCount < DecoWorkers.Threshold || current == null || !current.Camera) return;
        Flush(current);
        if (flat && current.Resume()) ahead = current;
    }

    internal static void Finish()
    {
        if (ahead is not { } view) return;
        ahead = null;
        view.End();
    }

    internal static void Draw(Camera camera, int frame, int pass)
    {
        if (owner == null || !camera) return;
        int mask = camera.cullingMask & ((1 << 7) | (1 << 9));
        if (mask == 0) { Prepare(); return; }
        Finish();
        // The manager has now applied its native-only LateUpdate to shared textures.
        if (repeats.Count != 0)
        {
            foreach (var pair in repeats)
            {
                pair.Key.wrapModeU = (pair.Value & 1) == 0 ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
                pair.Key.wrapModeV = (pair.Value & 2) == 0 ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
            }
            repeats.Clear();
        }
        View view = null;
        foreach (var v in views) if (ReferenceEquals(v.Camera, camera)) { view = v; break; }
        if (view == null) views.Add(view = new View(camera));
        if (current != view)
        {
            current?.Enable(false);
            current = view;
            view.Enable(true);
        }
        Flush(view);
        view.Draw(mask);
    }

    internal static void Clear()
    {
        DecoWorkers.Stop();
        Canvas.willRenderCanvases -= Prepare;
        ahead = null;
        foreach (var v in views) v.Dispose();
        views.Clear();
        repeats.Clear();
        pose = default;
        current = null;
        shapes.Clear();
        ReleaseCells();
        foreach (var m in blends.Values) if (m) UnityEngine.Object.Destroy(m);
        blends.Clear();
        if (grab) UnityEngine.Object.Destroy(grab);
        grab = null;
        pages = null;
        ranks = null;
        runCapacity = null;
        offsets = null;
        legacy = modern = null;
        owner = null;
        parent = null;
        effective = null;
        rows = null;
        pending = null;
        marks = null;
        count = 0;
        trees = null;
        linear = null;
        ancestors = null;
        refits = null;
        live = liveSlot = null;
        liveCount = 0;
    }
}
