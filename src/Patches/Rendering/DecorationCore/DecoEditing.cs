using System;
using System.Collections.Generic;
using ADOFAI;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Potato;

// The editor's borders, gizmos and drags need a real decoration. Selected and hovered rows
// borrow one, but stay virtual: the batch draws them and follows the borrowed object.
internal sealed partial class DecoStore
{
    private sealed class EditLease
    {
        internal scrVisualDecoration Image;
        internal int Used;
        internal bool Preview; // The batch cannot draw the uncommitted value, so the object does.
    }

    private static readonly AccessTools.FieldRef<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>> textures =
        AccessTools.FieldRefAccess<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>>("decorationsWithSameTexture");
    private static readonly AccessTools.FieldRef<PropertyControl_DecorationsList, bool> hideAll =
        AccessTools.FieldRefAccess<PropertyControl_DecorationsList, bool>("forceHideAll");
    private static readonly AccessTools.FieldRef<PropertyControl_DecorationsList, bool> lockAll =
        AccessTools.FieldRefAccess<PropertyControl_DecorationsList, bool>("forceLockAll");
    private readonly Dictionary<int, EditLease> edits = new();
    private readonly List<int> expired = new();
    private scrVisualDecoration row;

    internal int EditCount => edits.Count;
    private static PropertyControl_DecorationsList List => ADOBase.editor ? ADOBase.editor.propertyControlDecorationsList : null;
    private static bool HideAll => List is { } list && list && hideAll(list);
    private static bool LockAll => List is { } list && list && lockAll(list);
    // Publish restores the selection while the session is still returning.
    private static bool Editing => EditorSession.Current is
        { Stage: not (EditorStage.StartingPlay or EditorStage.Playing or EditorStage.PausedPlay) };

    private scrDecoration Lookup(int id)
    {
        if (states[id].Native is { } native) return native;
        if (edits.TryGetValue(id, out var lease) && lease.Image)
        {
            lease.Used = Time.frameCount;
            return lease.Image;
        }
        // The pivot gizmo looks up the selection while its object is still being set up.
        if (creating && EditorSession.Current != null) return null;
        return Editing ? Lease(id).Image : Materialize(id);
    }

    private EditLease Lease(int id)
    {
        if (edits.TryGetValue(id, out var lease) && lease.Image) return lease;
        lease = new EditLease { Image = Configure(states[id].Source, null), Used = Time.frameCount };
        Force(lease.Image, states[id].Source);
        Render(lease.Image, false);
        return edits[id] = lease;
    }

    private static void Render(scrVisualDecoration d, bool visible) =>
        d.spriteRenderer.forceRenderingOff = d.meshRenderer.forceRenderingOff = !visible;

    private static void Force(scrVisualDecoration d, LevelEvent e)
    {
        d.forceHide = HideAll;
        d.forceLock = LockAll;
        d.SetVisible(e.visible && !d.forceHide);
    }

    // Manager lists contain only native rows, in document order.
    private scrVisualDecoration Configure(LevelEvent e, scrVisualDecoration d)
    {
        var all = manager.allDecorations;
        int end = all.Count;
        bool previous = creating;
        creating = true;
        replayFile = e.GetString("decorationImage");
        try
        {
            if (d)
            {
                d.Setup(e, out _);
                d.UpdateHitbox();
            }
            else
            {
                manager.CreateDecoration(e, out _);
                d = all.Count == end + 1 ? all[end] as scrVisualDecoration : null;
                if (all.Count > end) all.RemoveRange(end, all.Count - end);
                if (d is null) throw new InvalidOperationException("Decoration prefab did not produce an image");
            }
        }
        finally { creating = previous; replayFile = null; }
        // Setup expects the entries of its previous tags to exist. Leave them empty.
        foreach (string tag in d.tags)
            if (manager.taggedDecorations.TryGetValue(tag, out var tagged)) tagged.Remove(d);
        foreach (string tag in d.hitboxEventTags)
            if (manager.hitboxEventTagDecorations.TryGetValue(tag, out var hit) && hit.Remove(d) && hit.Count == 0)
                manager.hitboxEventTagDecorations.Remove(tag);
        if (d.activeCollider is not null) manager.hitboxCollidersToDecorations.Remove(d.activeCollider);
        if (e.GetString("decorationImage") is { Length: > 0 } file && textures(manager).TryGetValue(file, out var shared)) shared.Remove(d);
        DecorationRuntimeFastPathModule.InvalidateTags();
        // Picking uses the drawn quads. The object stays active because stock walks up from it.
        if (d.editorCollider) d.editorCollider.enabled = false;
        return d;
    }

    private void FollowEdits()
    {
        if (edits.Count == 0) return;
        bool legacy = ADOBase.controller.disableV15Features;
        int frame = Time.frameCount;
        foreach (var pair in edits)
        {
            int id = pair.Key;
            var lease = pair.Value;
            var d = lease.Image;
            // UpdateBordersSizes has just looked up every selected or hovered row.
            if (!d || !lease.Preview && frame > lease.Used + 1) { expired.Add(id); continue; }
            d.LogicUpdate(legacy);
            if (lease.Preview) continue;
            ref var s = ref states[id];
            if (s.Position.Equals(d.pivotPosVec) && s.Pivot.Equals(d.pivotOffsetVec) &&
                s.Scale.Equals(d.scaleVec) && s.Rotation == d.rotAngle) continue;
            s.Position = d.pivotPosVec;
            s.Pivot = d.pivotOffsetVec;
            s.Scale = d.scaleVec;
            s.Rotation = d.rotAngle;
            initial[id] = s;
            Mark(id, DecoDirty.Pose);
        }
        foreach (int id in expired)
        {
            Discard(edits[id].Image);
            edits.Remove(id);
        }
        expired.Clear();
    }

    private static void Discard(scrVisualDecoration d)
    {
        if (!d) return;
        d.gameObject.SetActive(false);
        Object.Destroy(d.gameObject);
    }

    private void DropEdits()
    {
        foreach (var lease in edits.Values) Discard(lease.Image);
        edits.Clear();
    }

    internal static void EndEditing()
    {
        if (Current == null) return;
        Current.DropEdits();
        Current.manager.hoveredDecoration = null;
    }

    private void PlaceEdits()
    {
        foreach (var lease in edits.Values)
        {
            var d = lease.Image;
            if (!d) continue;
            d.SetPlacementType(d.placementType);
            d.SetPosition(d.startPos, d.pivotOffsetVec);
        }
    }

    // An inspector control changed the source before its commit.
    internal void Refresh(LevelEvent e)
    {
        if (e == null || !sources.TryGetValue(e, out int id) || states[id].Native is not null) return;
        var lease = Lease(id);
        Configure(e, lease.Image);
        Force(lease.Image, e);
        lease.Image.ShowHitboxBorders(true);
        ref var old = ref states[id];
        var next = new DecoState { Source = e, CanSwap = old.CanSwap };
        manager.imageHolder.customSprites.TryGetValue(e.GetString("decorationImage") ?? "", out var image);
        bool drawable = Own(ref next, ADOBase.controller.disableV15Features) == Reject.None && image != null && image.sprite && image.texture;
        if (drawable)
        {
            Setup(ref next, image, ADOBase.controller.disableV15Features, VirtualTileRuntime.Store.Count);
            // The batch reserves depths and texture runs when it binds.
            bool ownRun = old.CanSwap || !old.Legacy || old.Blend != DecorationBlendMode.None;
            drawable = !IsMask(old) && !IsMask(next) && (old.Blend == DecorationBlendMode.None) == (next.Blend == DecorationBlendMode.None) && Slots.TryGetValue(Slot(next.Depth), out var members) && members.Contains(id) &&
                (ownRun || ReferenceEquals(next.Sprite, initial[id].Sprite) && next.Smooth == initial[id].Smooth &&
                    next.Tile.Equals(initial[id].Tile) && next.Blend == DecorationBlendMode.None) &&
                DecoBatch.Supports(in next) && DecoBatch.PrepareBlend(manager, in next);
        }
        lease.Preview = !drawable;
        Render(lease.Image, !drawable);
        if (!drawable)
        {
            old.Visible = false;
            Mark(id, DecoDirty.Visibility);
            return;
        }
        old = initial[id] = next;
        Mark(id, DecoDirty.All);
        DecoBatch.RefreshWrap();
    }

    internal bool ShowRow(LevelEvent e)
    {
        if (e == null || !sources.TryGetValue(e, out int id) || states[id].Native is not null) return false;
        Show(id, HideAll);
        return true;
    }

    private void Show(int id, bool hidden)
    {
        ref var s = ref states[id];
        if (edits.TryGetValue(id, out var lease) && lease.Image)
        {
            Force(lease.Image, s.Source);
            if (lease.Preview) return;
        }
        bool visible = s.Source.visible && !hidden;
        if (s.Visible == visible) return;
        s.Visible = initial[id].Visible = visible;
        Mark(id, DecoDirty.Visibility);
    }

    // The list's eye and lock buttons apply to every row. Stock handles the native ones.
    internal static void ForceRows()
    {
        var store = Current;
        if (store == null || !Editing) return;
        bool hidden = HideAll;
        for (int id = 0; id < store.Count; id++)
            if (store.states[id].Native is null) store.Show(id, hidden);
        if (store.row) (store.row.forceHide, store.row.forceLock) = (hidden, LockAll);
    }

    // List items and searches read a name and a tag at once. One inactive object serves all rows.
    internal static scrDecoration ListRow(LevelEvent e) =>
        Current != null && EditorSession.Current != null && Current.sources.TryGetValue(e, out int id)
            ? Current.ListRow(id, e) : scrDecorationManager.GetDecoration(e);

    internal static scrDecoration ListRow(int index) =>
        Current != null && EditorSession.Current != null && (uint)index < Current.Count
            ? Current.ListRow(index, Current.states[index].Source) : scrDecorationManager.GetDecoration(index);

    private scrDecoration ListRow(int id, LevelEvent e)
    {
        if (states[id].Native is { } native) return native;
        if (states[id].External) return Materialize(id);
        if (!row)
        {
            var go = Object.Instantiate(manager.prefab_visualDecoration, manager.transform);
            go.SetActive(false);
            row = go.GetComponent<scrVisualDecoration>();
            row.manager = manager;
            row.decType = DecorationType.Image;
            (row.forceHide, row.forceLock) = (HideAll, LockAll);
        }
        row.sourceLevelEvent = e;
        row.name = row.gameObjectName ?? "";
        string tag = e.GetString("tag");
        row.decorationTag = string.IsNullOrEmpty(tag) ? PropertyControl_DecorationsList.stringItemNoTag : $"<noparse>{tag}</noparse>";
        return row;
    }

    internal GameObject Handle(int id)
    {
        if (Lookup(id) is not { } d || !d.editorCollider) return null;
        var t = d.editorCollider.transform;
        return t.name == "Parent" && t.parent ? t.parent.gameObject : t.gameObject;
    }

    internal static void Pick(Vector2 point, List<int> hits)
    {
        hits.Clear();
        var store = Current;
        if (store == null || !ReferenceEquals(DecoBatch.owner, store) || !DecoBatch.pose.Camera || LockAll) return;
        // The camera can move after the last draw. The batch only compares the parent and aspect.
        var pose = DecoBatch.Pose.Read();
        if (pose.Parent.Equals(DecoBatch.pose.Parent) && pose.Aspect == DecoBatch.pose.Aspect) DecoBatch.pose = pose;
        for (int id = 0; id < store.Count; id++)
            if ((DecoBatch.effective[id >> 5] & (1u << (id & 31))) != 0 && Inside(DecoBatch.Evaluate(id), point) &&
                !store.states[id].Source.locked) hits.Add(id);
        foreach (var row in store.masks)
            if (row.Mask.enabled && DecoBatch.Image(store.states[row.Id].Sprite) is { } shape &&
                Inside(DecoBatch.Corners(store.states[row.Id], shape, DecoBatch.pose), point) && !store.states[row.Id].Source.locked) hits.Add(row.Id);
    }

    internal static bool Inside(in DecoBatch.Quad q, Vector2 point)
    {
        float ax = q.D.x - q.A.x, ay = q.D.y - q.A.y, bx = q.B.x - q.A.x, by = q.B.y - q.A.y;
        float px = point.x - q.A.x, py = point.y - q.A.y, area = ax * by - ay * bx;
        if (area == 0) return false;
        float u = (px * by - py * bx) / area, v = (ax * py - ay * px) / area;
        return u >= 0 && u <= 1 && v >= 0 && v <= 1;
    }

    private static bool Hover() => Current == null || EditorSession.Current == null || Editing;

    private static void ClearBorders()
    {
        if (Current == null) return;
        foreach (var lease in Current.edits.Values)
        {
            if (!lease.Image) continue;
            lease.Image.ShowSelectionBorders(false);
            lease.Image.ShowHitboxBorders(false);
        }
    }
}
