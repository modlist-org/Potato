using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace Potato;

internal sealed partial class DecoStore
{
    // OFF mode keeps every native object. The batch owns a separate snapshot only
    // while the source has no camera dependency, scheduled writes or native readers.
    private static readonly Dictionary<scrVisualDecoration, int> leases = new();
    private static scrDecorationManager scanned;

    internal static bool Leased(scrVisualDecoration image) => leases.Count != 0 && leases.ContainsKey(image);

    internal static void ReleaseLease(scrVisualDecoration image)
    {
        if (leases.Count == 0 || !leases.TryGetValue(image, out int id)) return;
        leases.Remove(image);
        DecoBatch.Remove(id);
        if (image && image.spriteRenderer) image.spriteRenderer.forceRenderingOff = false;
    }

    internal static void ReleaseLeases()
    {
        if (scanned is null) return;
        scanned = null;
        foreach (var image in leases.Keys)
            if (image && image.spriteRenderer) image.spriteRenderer.forceRenderingOff = false;
        leases.Clear();
        Unbind();
    }

    private static void LeaseStatic(scrDecorationManager __instance)
    {
        if (Current is { } store && ReferenceEquals(store.manager, __instance))
        {
            store.FollowEdits();
            store.FollowPlanets();
            store.PlaceMasks();
            store.PlaceObjects();
        }
        if (scanned is not null || Current != null || VirtualTileRuntime.Active || !ADOBase.isScnGame ||
            ADOBase.isLevelEditor || ADOBase.isInternalLevel || !ADOBase.controller.disableV15Features) return;
        var game = ADOBase.customLevel;
        if (!game || game.isLoading || !ReferenceEquals(game.decManager, __instance)) return;
        scanned = __instance;
        var all = __instance.allDecorations;
        if (all.Count == 0 || !string.IsNullOrEmpty(game.levelData.miscSettings.GetString("customClass"))) return;
        var candidates = new List<scrVisualDecoration>();
        foreach (var d in all)
        {
            if (d is not scrVisualDecoration v || !v.GetVisible() || v.GetType() != typeof(scrVisualDecoration) ||
                v.placementType is not (DecPlacementType.Global or DecPlacementType.Tile) ||
                v.lockRotation || v.lockScale || v.useHitbox || v.stickToFloor || v.syncFloorDepth ||
                v.followPlanet || v.hasConditionalChange || v.eventTweens.Count != 0 || v.hitEffects.Count != 0 ||
                v.parallax.enabled || v.parallax.multiplier_x != 0 || v.parallax.multiplier_y != 0 ||
                !v.parallaxOffset.Equals(Vector2.zero) || v.cfpCache is not { Length: 0 } ||
                v.sourceLevelEvent == null || !Plain(v.sourceLevelEvent)) continue;
            var r = v.spriteRenderer;
            if (r.enabled && !r.forceRenderingOff && r.sprite && !r.HasPropertyBlock() &&
                r.sharedMaterial && r.sharedMaterial.shader == scrDecorationManager.tileShader &&
                r.maskInteraction == SpriteMaskInteraction.None && !v.spriteMask.enabled &&
                v.repeatX == 1 && v.repeatY == 1) candidates.Add(v);
        }
        if (candidates.Count == 0) return;
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new HashSet<Texture2D>();
        var depths = new HashSet<int>();
        var occupied = new HashSet<int>();
        foreach (var d in all)
        {
            if (d.sourceLevelEvent == null) return;
            int depth = Slot(d.sourceLevelEvent.GetInt("depth"));
            if (!occupied.Add(depth)) depths.Add(depth);
            if (d is scrVisualDecoration mask && mask.isMask()) excluded.Add(mask.spriteAlphaMask.targetTag);
            if (d is scrVisualDecoration other && (other.repeatX != 1 || other.repeatY != 1) && other.spriteRenderer.sprite)
                repeated.Add(other.spriteRenderer.sprite.texture);
        }
        foreach (var e in game.events)
        {
            if (e.eventType == LevelEventType.CallMethod) return;
            if (e.eventType == LevelEventType.SetFilterAdvanced) excluded.Add(TargetTagField.Get<string>(e));
            if (e.eventType != LevelEventType.MoveDecorations) continue;
            if (MaskingTypeField.Used(e)) return;
            if (DepthField.Used(e)) depths.Add(Slot(DepthField.Get<int>(e)));
            string tag = TagField.Get<string>(e);
            if (string.IsNullOrEmpty(tag)) excluded.Add("NO TAG");
            else if (tag.IndexOf(' ') < 0) excluded.Add(tag);
            else excluded.UnionWith(Split(tag));
        }
        var snapshots = new List<DecoState>();
        try
        {
            foreach (var v in candidates)
            {
                var e = v.sourceLevelEvent;
                int depth = DepthField.Get<int>(e);
                if (depths.Contains(Slot(depth)) || v.tags.Overlaps(excluded)) continue;
                var r = v.spriteRenderer;
                if (repeated.Contains(r.sprite.texture)) continue;
                var s = new DecoState
                {
                    Source = e, Sprite = r.sprite, Start = v.startPos, Position = v.pivotPosVec,
                    Pivot = v.pivotOffsetVec, Crop = v.croppedPivotOffset, Scale = v.scaleVec,
                    Multiplier = Vector2.one * v.scaleMultiplier, TextureScale = v.textureScaleMultiplier,
                    Tile = Vector2.one, StartRotation = v.startRot, Rotation = v.rotAngle,
                    Color = v.color, Opacity = v.opacity, Placement = v.placementType,
                    Floor = v.parentFloorNum, Depth = depth, Layer = r.gameObject.layer,
                    SortingLayer = r.sortingLayerID, Order = r.sortingOrder,
                    Visible = true, Legacy = true, Smooth = v.smoothing
                };
                if (!DecoBatch.Supports(in s)) continue;
                leases.Add(v, snapshots.Count);
                snapshots.Add(s);
            }
            if (snapshots.Count == 0) return;
            var batch = new DecoStore(snapshots.Count);
            snapshots.CopyTo(batch.states);
            batch.Bind();
            foreach (var v in leases.Keys) v.spriteRenderer.forceRenderingOff = true;
        }
        catch (Exception ex)
        {
            ReleaseLeases();
            scanned = __instance;
            Main.Warn($"Static decoration batch disabled: {ex.Message}");
        }
    }
}
