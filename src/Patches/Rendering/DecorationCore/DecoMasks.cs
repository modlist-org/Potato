using System.Collections.Generic;
using UnityEngine;

namespace Potato;

// A virtual mask source keeps one bare SpriteMask, so Unity writes the same stencil as for the stock prefab and native
// sprites and particles still read it. It is placed at the time of the manager's LateUpdate, like the native rows.
internal sealed partial class DecoStore
{
    private sealed class MaskRow
    {
        internal int Id;
        internal SpriteMask Mask;
        internal Transform Transform;
        internal Vector2 World, Scale, Shift, Local;
        internal float Angle = float.NaN;
    }

    private readonly List<MaskRow> masks = new();
    private readonly List<int> followers = new();

    private static bool IsMask(in DecoState s) => s.Mask == MaskingType.Mask;

    private void CreateMasks()
    {
        if (manager is null) return;
        SpriteMask stock = null;
        for (int id = 0; id < Count; id++)
        {
            ref var s = ref states[id];
            if (s.Native is not null) continue;
            if (Planet(s.Placement)) followers.Add(id);
            if (!IsMask(s)) continue;
            stock ??= manager.prefab_visualDecoration.GetComponent<scrVisualDecoration>().spriteMask;
            var go = new GameObject("Decoration mask") { hideFlags = HideFlags.DontSave, layer = stock.gameObject.layer };
            go.transform.SetParent(manager.transform, false);
            var mask = go.AddComponent<SpriteMask>();
            mask.enabled = false;
            mask.alphaCutoff = stock.alphaCutoff;
            mask.spriteSortPoint = stock.spriteSortPoint;
            mask.renderingLayerMask = stock.renderingLayerMask;
            mask.sortingLayerID = stock.sortingLayerID;
            mask.sortingOrder = stock.sortingOrder;
            var e = s.Source;
            // scrVisualDecoration.SetMaskingDepth.
            int front = MaskingFrontDepthField.Get<int>(e), back = MaskingBackDepthField.Get<int>(e);
            if (back < front) (front, back) = (back, front);
            mask.isCustomRangeActive = UseMaskingDepthField.Get<bool>(e);
            mask.frontSortingLayerID = SortingLayer.NameToID(front >= 0 ? "Bg" : "Default");
            mask.frontSortingOrder = -front + 1;
            mask.backSortingLayerID = SortingLayer.NameToID(back >= 0 ? "Bg" : "Default");
            mask.backSortingOrder = -back;
            masks.Add(new MaskRow { Id = id, Mask = mask, Transform = go.transform });
        }
    }

    private void DestroyMasks()
    {
        foreach (var row in masks)
            if (row.Mask) Object.DestroyImmediate(row.Mask.gameObject);
        masks.Clear();
        followers.Clear();
    }

    private void PlaceMasks()
    {
        DecoBatch.Pose pose = default;
        bool read = false;
        foreach (var row in masks)
        {
            ref var s = ref states[row.Id];
            // A native lookup can replace the row at any time.
            bool visible = s.Native is null && s.Visible && !s.ForceHide && s.Sprite is not null;
            if (row.Mask.enabled != visible) row.Mask.enabled = visible;
            if (!visible) continue;
            if (!ReferenceEquals(row.Mask.sprite, s.Sprite)) row.Mask.sprite = s.Sprite;
            if (!read) { pose = DecoBatch.Pose.Read(manager.transform); read = true; }
            DecoBatch.Place(s, pose, out var world, out var scale, out float angle, out var shift);
            if (row.Angle == angle && row.World.Equals(world) && row.Scale.Equals(scale) && row.Shift.Equals(shift) &&
                row.Local.Equals(s.World)) continue;
            (row.World, row.Scale, row.Angle, row.Shift, row.Local) = (world, scale, angle, shift, s.World);
            var t = row.Transform;
            t.localPosition = s.World;
            t.rotation = Quaternion.Euler(0, 0, angle);
            t.localScale = new Vector3(scale.x, scale.y, 1);
            t.position = new Vector3(world.x, world.y, t.position.z);
            t.position = t.TransformPoint(shift);
        }
    }

    private static bool Planet(DecPlacementType placement) =>
        placement is DecPlacementType.RedPlanet or DecPlacementType.BluePlanet or DecPlacementType.GreenPlanet;

    // scrDecoration.UpdatePosition adds the planet's position on every frame, except while the game is paused.
    private void FollowPlanets()
    {
        var c = ADOBase.controller;
        foreach (int id in followers)
        {
            ref var s = ref states[id];
            if (s.Native is not null) continue;
            var planet = c.paused ? null : s.Placement switch
            {
                DecPlacementType.RedPlanet => c.planetRed,
                DecPlacementType.BluePlanet => c.planetBlue,
                DecPlacementType.GreenPlanet => c.planetGreen,
                _ => null
            };
            Vector2 next = planet ? planet.transform.position : Vector3.zero;
            if (s.Anchor.Equals(next)) continue;
            s.Anchor = next;
            Mark(id, DecoDirty.Pose);
        }
    }
}
