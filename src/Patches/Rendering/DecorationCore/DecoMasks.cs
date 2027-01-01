using System.Collections.Generic;
using UnityEngine;

namespace Potato;

// A virtual mask source keeps one bare SpriteMask, so Unity writes the same stencil as for the stock prefab and native
// sprites and particles still read it. It is placed at the time of the manager's LateUpdate, like the native rows.
// For every mask that it draws, Unity copies its whole list of visible renderers. So a mask that meets nothing rests.
internal sealed partial class DecoStore
{
    // The area of a mask, or of an image that tests masks, and its range in the draw order. Both ends belong to it.
    internal struct MaskBox
    {
        internal Vector2 Min, Max;
        internal long Back, Front;

        internal static long Place(int layerValue, int order) => ((long)layerValue << 32) + order;

        // An image of this half size, shifted from a pivot that turns and scales it.
        internal void Cover(Vector2 pivot, Vector2 scale, float angle, Vector2 shift, Vector2 half)
        {
            float turn = angle * Mathf.Deg2Rad, cos = Mathf.Cos(turn), sin = Mathf.Sin(turn);
            float x = scale.x * shift.x, y = scale.y * shift.y;
            float width = Mathf.Abs(scale.x * half.x), height = Mathf.Abs(scale.y * half.y);
            var centre = new Vector2(pivot.x + cos * x - sin * y, pivot.y + sin * x + cos * y);
            var reach = new Vector2(Mathf.Abs(cos) * width + Mathf.Abs(sin) * height, Mathf.Abs(sin) * width + Mathf.Abs(cos) * height);
            Min = centre - reach;
            Max = centre + reach;
        }

        internal void Everywhere() => (Min, Max) = (Vector2.negativeInfinity, Vector2.positiveInfinity);

        // A number that is not finite counts as a hit.
        internal readonly bool Meets(in MaskBox other, float slack) => Back <= other.Front && other.Back <= Front &&
            !(Min.x - slack > other.Max.x) && !(other.Min.x - slack > Max.x) &&
            !(Min.y - slack > other.Max.y) && !(other.Min.y - slack > Max.y);
    }

    private sealed class MaskRow
    {
        internal int Id;
        internal SpriteMask Mask;
        internal Sprite Sprite;
        internal Transform Transform;
        internal Vector2 World, Scale, Shift, Local, Eye;
        internal float Angle = float.NaN, Zoom, CamAngle;
        internal int Version = -1;
        // The scale and the angle that its transform has. The angle is not known after a move while the manager is not level.
        internal Vector2 Size = Vector2.one;
        internal float Turn = float.NaN;
        internal MaskBox Box;
        // Rests: it meets nothing and is not drawn. Moved: its transform waits until it is needed again.
        internal bool Shown, Rests, Moved, Plain;
        internal DecoBatch.Shape Shape;
        // Draws its quad. Hidden: its own renderer does not draw.
        internal MaskGroup Group;
        // The group of its range and last texture.
        internal MaskGroup Home;
        internal Texture2D HomeTexture;
        // Changes with the corners.
        internal int Stamp;
        internal bool Hidden;

        internal void Corners(Vector2 origin, Vector3[] points, int at) => MaskCorners(World - origin, Scale, Angle, Shift, Shape.Local, points, at);
    }

    // What the transform of Move gives for the corners of the image.
    internal static void MaskCorners(Vector2 pivot, Vector2 scale, float angle, Vector2 shift, in DecoBatch.Quad q, Vector3[] points, int at)
    {
        float turn = angle * Mathf.Deg2Rad, cos = Mathf.Cos(turn), sin = Mathf.Sin(turn);
        points[at] = Corner(q.A);
        points[at + 1] = Corner(q.B);
        points[at + 2] = Corner(q.C);
        points[at + 3] = Corner(q.D);

        Vector3 Corner(Vector2 p)
        {
            float x = scale.x * (shift.x + p.x), y = scale.y * (shift.y + p.y);
            return new Vector3(pivot.x + (cos * x - sin * y), pivot.y + (sin * x + cos * y), 0);
        }
    }

    private readonly List<MaskRow> masks = new();
    // Virtual rows that test masks, now or before.
    private readonly List<int> masked = new();
    private bool[] listed;
    private readonly List<int> followers = new();
    // Images that stayed native, and particles, while they test masks.
    private static readonly HashSet<scrDecoration> testers = new(RefComparer<scrDecoration>.Instance);
    private static readonly List<MaskBox> tests = new();
    // The manager itself moves, turns and scales nothing.
    private bool level;

    private static bool IsMask(in DecoState s) => s.Mask == MaskingType.Mask;
    private static bool Tests(MaskingType type) => type is MaskingType.VisibleInsideMask or MaskingType.VisibleOutsideMask;

    private static void Test(scrDecoration __instance, MaskingType __0)
    {
        if (Tests(__0)) testers.Add(__instance);
        else testers.Remove(__instance);
    }

    private void AddMasked(int id)
    {
        if (listed == null || listed[id]) return;
        listed[id] = true;
        masked.Add(id);
    }

    private void CreateMasks()
    {
        if (manager is null) return;
        listed = new bool[Count];
        SpriteMask stock = null;
        for (int id = 0; id < Count; id++)
        {
            ref var s = ref states[id];
            if (s.Native is not null) continue;
            if (Planet(s.Placement)) followers.Add(id);
            if (Tests(s.Mask) || Tests(initial[id].Mask)) AddMasked(id);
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
            var row = new MaskRow { Id = id, Mask = mask, Transform = go.transform };
            (row.Box.Back, row.Box.Front) = !mask.isCustomRangeActive ? (long.MinValue, long.MaxValue) :
                (MaskBox.Place(SortingLayer.GetLayerValueFromID(mask.backSortingLayerID), mask.backSortingOrder),
                MaskBox.Place(SortingLayer.GetLayerValueFromID(mask.frontSortingLayerID), mask.frontSortingOrder));
            masks.Add(row);
        }
    }

    private void DestroyMasks()
    {
        foreach (var row in masks)
            if (row.Mask) Object.DestroyImmediate(row.Mask.gameObject);
        masks.Clear();
        DestroyGroups();
        masked.Clear();
        followers.Clear();
        testers.RemoveWhere(d => !d);
    }

    private void PlaceMasks(ref DecoBatch.Pose pose, ref bool read)
    {
        if (masks.Count == 0) return;
        bool plain = false, plainKnown = false;
        for (int i = 0; i < masks.Count; i++)
        {
            var row = masks[i];
            ref var s = ref states[row.Id];
            // A native lookup can replace the row at any time.
            bool visible = s.Native is null && s.Visible && !s.ForceHide && s.Sprite is not null;
            if (row.Shown != visible) row.Mask.enabled = row.Shown = visible;
            if (!visible) continue;
            bool changed = !ReferenceEquals(row.Sprite, s.Sprite);
            if (changed) row.Mask.sprite = row.Sprite = s.Sprite;
            if (!read)
            {
                pose = DecoBatch.Pose.ReadPlacement(manager.transform);
                read = true;
            }
            if (!plainKnown)
            {
                ref var m = ref pose.Parent;
                plain = m.m00 == 1 && m.m11 == 1 && m.m01 == 0 && m.m10 == 0;
                level = m.Equals(Matrix4x4.identity);
                plainKnown = true;
            }
            int ver = versions[row.Id];
            if (!changed && row.Version == ver && row.Plain == plain && !CameraRelative(s.Placement) &&
                (s.Parallax.x == 0 && s.Parallax.y == 0 || row.Eye.Equals(pose.Eye)) &&
                (!s.LockScale || row.Zoom == pose.Zoom) && (!s.LockRotation || row.CamAngle == pose.Angle))
                continue;
            row.Version = ver;
            row.Plain = plain;
            row.Eye = pose.Eye;
            row.Zoom = pose.Zoom;
            row.CamAngle = pose.Angle;
            DecoBatch.Place(s, pose, out var world, out var scale, out float angle, out var shift);
            if (!changed && row.Angle == angle && row.World.Equals(world) && row.Scale.Equals(scale) && row.Shift.Equals(shift) &&
                row.Local.Equals(s.World)) continue;
            (row.World, row.Scale, row.Angle, row.Shift, row.Local) = (world, scale, angle, shift, s.World);
            row.Shape = DecoBatch.Image(s.Sprite);
            if (plain && row.Shape is { } shape) row.Box.Cover(world, scale, angle, shift, shape.Size * .5f);
            else row.Box.Everywhere();
            row.Stamp++;
            row.Moved = true;
            if (!row.Hidden) Move(row);
        }
    }

    private void Move(MaskRow row)
    {
        row.Moved = false;
        var t = row.Transform;
        if (level)
        {
            if (row.Turn != row.Angle)
            {
                t.rotation = Quaternion.Euler(0, 0, row.Angle);
                row.Turn = row.Angle;
            }
            if (!row.Size.Equals(row.Scale))
            {
                t.localScale = new Vector3(row.Scale.x, row.Scale.y, 1);
                row.Size = row.Scale;
            }
            t.position = new Vector3(row.World.x, row.World.y, 0);
            if (row.Shift.x != 0 || row.Shift.y != 0) t.position = t.TransformPoint(row.Shift);
            return;
        }
        row.Turn = float.NaN;
        row.Size = row.Scale;
        t.localPosition = row.Local;
        t.rotation = Quaternion.Euler(0, 0, row.Angle);
        t.localScale = new Vector3(row.Scale.x, row.Scale.y, 1);
        t.position = new Vector3(row.World.x, row.World.y, t.position.z);
        t.position = t.TransformPoint(row.Shift);
    }

    // Runs for each camera, after the batch knows which rows it sees and before Unity collects the renderers.
    private void RestMasks(Camera camera)
    {
        if (masks.Count == 0 || (camera.cullingMask & 1 << masks[0].Mask.gameObject.layer) == 0) return;
        bool all = Samurai(), any = false;
        foreach (var row in masks) if (row.Shown) { any = true; break; }
        tests.Clear();
        if (!all && any)
        {
            DecoBatch.Seen(camera, masked, tests);
            foreach (var d in testers) if (d && d.gameObject.activeInHierarchy) tests.Add(Area(d));
        }
        bool none = !all && tests.Count == 0;
        // Five pixels at the size that charts are made for.
        float slack = none ? 0 : camera.orthographicSize * .01f;
        foreach (var row in masks)
        {
            if (!row.Shown) continue;
            bool rests = !all;
            for (int i = 0; rests && i < tests.Count; i++) rests = !row.Box.Meets(tests[i], slack);
            row.Rests = rests;
        }
        MergeMasks(none ? default : camera.transform.position);
        foreach (var row in masks)
        {
            if (!row.Shown) continue;
            bool hidden = row.Rests || row.Group != null;
            if (!hidden && row.Moved) Move(row);
            if (row.Hidden != hidden) row.Mask.forceRenderingOff = row.Hidden = hidden;
        }
    }

    private static MaskBox Area(scrDecoration d)
    {
        MaskBox box = default;
        // The bounds of particles are those of their last update.
        if (d is scrVisualDecoration { spriteRenderer: { } r } && r)
        {
            var bounds = r.bounds;
            (box.Min, box.Max) = (bounds.min, bounds.max);
            box.Back = box.Front = MaskBox.Place(SortingLayer.GetLayerValueFromID(r.sortingLayerID), r.sortingOrder);
            return box;
        }
        box.Everywhere();
        (box.Back, box.Front) = (long.MinValue, long.MaxValue);
        return box;
    }

    // A planet in this mode shows only inside masks, and those of the chart count too.
    private static bool Samurai()
    {
        var c = ADOBase.controller;
        return !c || c.planetRed && c.planetRed.planetRenderer.samuraiMode || c.planetBlue && c.planetBlue.planetRenderer.samuraiMode;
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
