using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// Renders the rig with as few cameras as possible for one frame, then puts it back. A background camera with nothing
// to show is left out, and one with the main camera's view is drawn by the main camera, below everything else.
// EngineLoop brackets FinishFrameRendering, so scripts only ever see the stock cameras.
// The camera texture is always drawn. Drawing straight to the screen rounds differently (up to 10/255) and starves recorders.
internal static partial class CameraChain
{
    private sealed class Entry
    {
        internal Component Item;
        internal GameObject Owner;
        internal Renderer Renderer;
        internal SpriteRenderer Sprite;
        private Material material;
        private bool fades, faded;
        private int layerId, order;

        internal bool Mapped { get; private set; }
        internal int Rank;

        internal void Map()
        {
            layerId = Renderer.sortingLayerID;
            order = Renderer.sortingOrder;
            Renderer.sortingLayerID = lowestLayer;
            Renderer.sortingOrder = Rank;
            Mapped = true;
        }

        internal void Unmap()
        {
            if (!Mapped) return;
            Mapped = false;
            if (!Item) return;
            // A flash that set its own layer since then keeps it.
            if (Renderer.sortingLayerID == lowestLayer) Renderer.sortingLayerID = layerId;
            Renderer.sortingOrder = order;
        }

        // Not drawing a flash with no opacity left changes no pixel.
        internal void Fade()
        {
            if (!Item) return;
            bool clear = Clear();
            if (clear == faded) return;
            if (clear && Renderer.forceRenderingOff) return;
            Renderer.forceRenderingOff = faded = clear;
        }

        internal void Unfade()
        {
            if (faded && Item) Renderer.forceRenderingOff = false;
            faded = false;
        }

        private bool Clear()
        {
            var current = Renderer.sharedMaterial;
            if (!ReferenceEquals(current, material))
            {
                material = current;
                fades = current && current.shader.name == "Sprites/Default" && current.HasProperty(ShaderPropertyIds.Color);
            }
            return fades && material.GetColor(ShaderPropertyIds.Color).a == 0 && !Renderer.HasPropertyBlock();
        }

        internal bool Shown(int mask)
        {
            if (!Item) return false;
            if ((mask & (1 << Owner.layer)) == 0 || !Owner.activeInHierarchy) return false;
            if (Renderer is null) return Item is not Behaviour b || b.enabled;
            if (!Renderer.enabled || Renderer.forceRenderingOff) return false;
            if (Sprite is not null) return Sprite.sprite;
            return !Clear();
        }
    }

    private static readonly List<Entry> background = new();
    private static readonly List<MonoBehaviour> scripts = new();
    private static readonly Camera[] cameras = new Camera[4];
    private static scrCamera rig;
    private static MeshRenderer quad;
    private static bool stock;
    // Whatever was found last usually still shows.
    private static Entry lastStatic, lastMoving;
    private static bool noStatic, noMoving, noOverlay;
    // Filters and other scripts that draw with a background camera. Events turn them on and off.
    private static readonly List<MonoBehaviour> painters = new();
    private static int components;
    private static CameraClearFlags clear;
    private static Color color;
    private static Camera cleared;

    // Every renderer and canvas is transparent, so the main camera can draw the background first by sorting order alone.
    private static bool foldable, folded, mapped, copyable;
    private static int mask, lowestLayer;
    private static readonly List<Entry> flashes = new();
    private static readonly List<Renderer> solid = new(), overlays = new();
    private static readonly List<Material> materials = new();
    private static readonly AccessTools.FieldRef<scnGame, GameObject> FlashObject =
        AccessTools.FieldRefAccess<scnGame, GameObject>("flash");

    // The main camera is drawing to a rig already checked by Begin.
    internal static bool Collapsed { get; private set; }

    internal static void Prepare()
    {
        stock = false;
        Release();
        background.Clear();
        flashes.Clear();
        solid.Clear();
        overlays.Clear();
        foldable = copyable = false;
        lastStatic = lastMoving = null;
        painters.Clear();
        components = 0;
        rig = scrCamera.instance;
        var data = scnGame.instance.levelData;
        if (!RenderGuard.Active<RenderCullingModule>() || !rig || data == null || !Stock(data)) return;
        cameras[0] = rig.Bgcamstatic;
        cameras[1] = rig.BGcam;
        cameras[2] = rig.camobj;
        cameras[3] = rig.Overlaycam;
        foreach (var camera in cameras)
            if (!camera || camera.rect != new Rect(0, 0, 1, 1) || camera.stereoEnabled || camera.targetDisplay != 0) return;
        if (!FindPainters()) return;
        int back = cameras[0].cullingMask | cameras[1].cullingMask, front = cameras[2].cullingMask;
        foldable = (cameras[0].cullingMask & cameras[1].cullingMask) == 0 && (back & (front | cameras[3].cullingMask)) == 0 &&
            SortingLayer.layers.Length != 0;
        var others = new List<MonoBehaviour>();
        copyable = Painters(cameras[3], others) && !On(others) && rig.quad.TryGetComponent(out quad) && quad.sharedMaterial &&
            quad.sharedMaterial.shader.name == "Mobile/Unlit (Supports Lightmap)";
        lowestLayer = foldable ? SortingLayer.layers[0].id : 0;
        var flash = FlashObject(scnGame.instance);
        foreach (var renderer in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (renderer.hideFlags == HideFlags.HideAndDontSave && renderer.name == "Decoration occluders") continue;
            int layer = 1 << renderer.gameObject.layer;
            // Flash effects move these two between layers.
            bool moves = renderer == rig.flashPlusRendererBg || renderer == rig.flashPlusRendererFg;
            bool behind = (back & layer) != 0;
            var entry = new Entry { Item = renderer, Owner = renderer.gameObject, Renderer = renderer, Sprite = renderer as SpriteRenderer };
            if (behind || moves) background.Add(entry);
            if (moves || renderer == rig.flashEndscreen || flash && renderer.gameObject == flash) flashes.Add(entry);
            if ((cameras[3].cullingMask & layer) != 0 && renderer.gameObject != rig.quad) overlays.Add(renderer);
            if (!behind && (front & layer) == 0) continue;
            renderer.GetSharedMaterials(materials);
            foreach (var material in materials)
            {
                if (!material || material.renderQueue > (int)RenderQueue.GeometryLast) continue;
                if (behind) foldable = false;
                else solid.Add(renderer);
                break;
            }
            if (!behind && renderer.sortingLayerID == lowestLayer && renderer.sortingOrder < short.MinValue + 4096) foldable = false;
        }
        materials.Clear();
        foreach (var canvas in UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (canvas.renderMode != RenderMode.ScreenSpaceOverlay &&
                (canvas.worldCamera == cameras[3] || (cameras[3].cullingMask & (1 << canvas.gameObject.layer)) != 0)) copyable = false;
            if ((back & (1 << canvas.gameObject.layer)) != 0)
            {
                background.Add(new Entry { Item = canvas, Owner = canvas.gameObject });
                foldable = false;
            }
        }
        if (background.Count > 4096) foldable = false;
        stock = true;
        PrepareFrozen(data);
    }

    // Gives the background the lowest sorting orders. Equal orders stay equal, so ties resolve as before.
    private static void Map()
    {
        var order = new List<Entry>();
        int fixedMask = cameras[0].cullingMask, back = fixedMask | cameras[1].cullingMask;
        foreach (var entry in background)
            if (entry.Item && (back & (1 << entry.Owner.layer)) != 0) order.Add(entry);
        (int, int, int) Key(Entry e) => ((fixedMask & (1 << e.Owner.layer)) != 0 ? 0 : 1,
            SortingLayer.GetLayerValueFromID(e.Renderer.sortingLayerID), e.Renderer.sortingOrder);
        order.Sort((a, b) => Key(a).CompareTo(Key(b)));
        int rank = short.MinValue;
        for (int i = 0; i < order.Count; i++)
        {
            if (i != 0 && !Key(order[i]).Equals(Key(order[i - 1]))) rank++;
            order[i].Rank = rank;
        }
        foreach (var entry in order) entry.Map();
        mapped = true;
    }

    internal static void Release()
    {
        Rest();
        foreach (var entry in background) entry.Unmap();
        foreach (var entry in flashes) entry.Unfade();
        mapped = false;
    }

    private static bool Drawn(List<Renderer> renderers)
    {
        foreach (var renderer in renderers)
            if (renderer && renderer.enabled && renderer.gameObject.activeInHierarchy) return true;
        return false;
    }

    private static bool Foldable(int back)
    {
        if (!foldable) return false;
        if (Drawn(solid)) return false;
        if (!mapped) Map();
        foreach (var entry in flashes)
        {
            if (!entry.Item) return false;
            bool behind = (back & (1 << entry.Owner.layer)) != 0;
            if (!behind) entry.Unmap();
            else if (!entry.Mapped || entry.Renderer.sortingOrder != entry.Rank || entry.Renderer.sortingLayerID != lowestLayer) return false;
        }
        return true;
    }

    internal static bool Stock(LevelData data)
    {
        if (data.levelEvents == null || data.decorations == null || data.miscSettings == null ||
            data.miscSettings.TryGet<string>("customClass", out var custom) && !string.IsNullOrEmpty(custom)) return false;
        foreach (var e in data.levelEvents)
            if (e == null || e.eventType is LevelEventType.AddComponent or LevelEventType.CallMethod) return false;
        foreach (var e in data.decorations)
            if (e == null || e.TryGet<string>("components", out var extra) && !string.IsNullOrEmpty(extra)) return false;
        return true;
    }

    // Every script that takes part in the rendering of a camera, on or off. False when one cannot be told.
    private static bool Painters(Camera camera, List<MonoBehaviour> found)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        camera.GetComponents(scripts);
        foreach (var script in scripts)
        {
            if (!script) return false;
            if (Paints(script.GetType())) found.Add(script);
        }
        return true;

        static bool Paints(Type type)
        {
            for (; type != typeof(MonoBehaviour); type = type.BaseType)
                foreach (string name in new[] { "OnRenderImage", "OnPreCull", "OnPreRender", "OnPostRender", "OnRenderObject" })
                    if (type.GetMethod(name, flags) != null) return true;
            return false;
        }
    }

    private static int Components() => cameras[0].gameObject.GetComponentCount() + cameras[1].gameObject.GetComponentCount();

    private static bool FindPainters()
    {
        painters.Clear();
        components = Components();
        return Painters(cameras[0], painters) && Painters(cameras[1], painters);
    }

    private static bool On(List<MonoBehaviour> scripts)
    {
        foreach (var script in scripts)
            if (script && script.enabled) return true;
        return false;
    }

    internal static void Begin()
    {
        if (!Freeze()) Collapse();
    }

    private static void Collapse()
    {
        if (!stock || !rig || rig.enableCustomFPS || Camera.allCamerasCount != 4) return;
        foreach (var camera in cameras)
            if (!camera || !camera.isActiveAndEnabled || camera.commandBufferCount != 0) return;
        // A filter of a background camera reads what the background cameras drew, so they stay apart while one is on.
        if (Components() != components) stock = FindPainters();
        if (!stock) return;
        Camera fixedCamera = cameras[0], moving = cameras[1], main = cameras[2], overlay = cameras[3];
        var target = main.targetTexture;
        if (!target) return;
        var video = scnGame.instance.videoBG;
        // The hall of mirrors keeps the last picture and clears only the depth.
        var start = fixedCamera.clearFlags;
        bool foldBg = !On(painters) && start is (CameraClearFlags.SolidColor or CameraClearFlags.Depth) &&
            !(video && video.isActiveAndEnabled) && moving.targetTexture == target && fixedCamera.targetTexture == target;
        noStatic = noMoving = folded = false;
        if (foldBg)
        {
            foreach (var entry in flashes) entry.Fade();
            int fixedMask = fixedCamera.cullingMask, movingMask = moving.cullingMask;
            noStatic = !Shown(fixedMask, ref lastStatic);
            if (moving.clearFlags == CameraClearFlags.Depth)
            {
                noMoving = !Shown(movingMask, ref lastMoving);
                if (!noMoving && main.clearFlags == CameraClearFlags.Nothing)
                {
                    var view = main.cullingMatrix;
                    if (view.Equals(moving.cullingMatrix) && Foldable(fixedMask | movingMask))
                    {
                        noMoving = folded = true;
                        mask = main.cullingMask;
                        int all = mask | movingMask;
                        if (!noStatic && view.Equals(fixedCamera.cullingMatrix))
                        {
                            noStatic = true;
                            all |= fixedMask;
                        }
                        main.cullingMask = all;
                    }
                }
            }
        }
        noOverlay = copyable && quad && quad.enabled && rig.quad.activeInHierarchy && !Drawn(overlays);
        if (noOverlay) ScreenCopy.Show(main, overlay, quad);
        Collapsed = noStatic || noMoving || noOverlay;
        if (noStatic || folded)
        {
            cleared = noMoving ? main : moving;
            clear = cleared.clearFlags;
            color = cleared.backgroundColor;
            cleared.clearFlags = noStatic ? start : CameraClearFlags.Depth;
            if (noStatic) cleared.backgroundColor = fixedCamera.backgroundColor;
        }
        if (noStatic) fixedCamera.enabled = false;
        if (noMoving) moving.enabled = false;
        if (noOverlay) overlay.enabled = false;
    }

    private static bool Shown(int mask, ref Entry last)
    {
        if (last != null && last.Shown(mask)) return true;
        foreach (var entry in background)
            if (entry.Shown(mask))
            {
                last = entry;
                return true;
            }
        return false;
    }

    internal static void End()
    {
        Thaw();
        // The game may draw the next frame itself before Begin runs, and an event may have shown the flash by then.
        foreach (var entry in flashes) entry.Unfade();
        if (!Collapsed) return;
        Collapsed = false;
        if (cleared)
        {
            cleared.clearFlags = clear;
            cleared.backgroundColor = color;
        }
        cleared = null;
        if (folded && cameras[2]) cameras[2].cullingMask = mask;
        folded = false;
        if (noStatic && cameras[0]) cameras[0].enabled = true;
        if (noMoving && cameras[1]) cameras[1].enabled = true;
        if (noOverlay) ScreenCopy.Hide();
        if (noOverlay && cameras[3]) cameras[3].enabled = true;
    }
}
