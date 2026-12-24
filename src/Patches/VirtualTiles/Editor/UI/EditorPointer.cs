using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ADOFAI;
using UnityEngine;
using UnityEngine.EventSystems;
using static Potato.LogicalSelection;

namespace Potato;

internal sealed partial class EditorView
{
    private readonly List<Collider2D> foreground = new(16);
    private readonly List<int> decorations = new();
    private readonly GameObject[] winner = new GameObject[1];
    private readonly GameObject[] dragObjects = new GameObject[2];
    private GameObject selectedDecorationHit;
    private PickKey key;
    private BoundsHierarchy.Query query;
    private TileIntersection area;
    private EditorHit? top, following, cursor;
    private float topDistance, followingDistance, cursorDistance;
    private bool valid, pressedFloor, blockedPress, moving, boxing, free;
    private Vector2 start;
    private float angle;
    private Builder box;
    private int pointerGeneration;
    internal Vector3 PreviewDelta { get; private set; }

    private struct PickKey
    {
        internal long Epoch, Revision;
        internal Matrix4x4 Camera;
        internal Vector2 Pixel;
        internal Rect Viewport;
        internal int Mask, Decorations;
        internal LevelEventType Filter;
        internal bool FloorOnly;

        internal bool Same(in PickKey b) => Epoch == b.Epoch && Revision == b.Revision && Mask == b.Mask &&
            Filter == b.Filter && FloorOnly == b.FloorOnly && Decorations == b.Decorations &&
            Pixel.Equals(b.Pixel) && Viewport.Equals(b.Viewport) && Camera.Equals(b.Camera);
    }

    private PickKey Current(Vector2 pixel)
    {
        var camera = Editor.camera;
        return new PickKey { Pixel = pixel, Camera = camera.projectionMatrix * camera.worldToCameraMatrix,
            Mask = camera.cullingMask, Viewport = camera.pixelRect, Epoch = session.Epoch, Revision = Document.Revision,
            Filter = GCS.filteredEvent, Decorations = pointerGeneration, FloorOnly = scnEditor.selectingFloorID };
    }

    private Vector2 World(Vector2 pixel)
    {
        var ray = Editor.camera.ScreenPointToRay(pixel);
        return ray.GetPoint(-ray.origin.z / ray.direction.z);
    }

    private static bool Above(in EditorHit a, float da, in EditorHit b, float db) =>
        a.Floor >= 0 && b.Floor >= 0 && da != db ? da < db :
            a.Order > b.Order || a.Order == b.Order && a.StableKey < b.StableKey;

    private void Consider(in EditorHit hit, float distance = 0)
    {
        if (!top.HasValue || Above(hit, distance, top.Value, topDistance))
        {
            top = hit;
            topDistance = distance;
        }
        if (cursor.HasValue && Above(cursor.Value, cursorDistance, hit, distance) &&
            (!following.HasValue || Above(hit, distance, following.Value, followingDistance)))
        {
            following = hit;
            followingDistance = distance;
        }
    }

    private void StartPoint(in PickKey current)
    {
        if (!key.Same(current)) cursor = null;
        Release(ref pointer);
        key = current;
        valid = true;
        top = following = null;
        selectedDecorationHit = null;
        if (!key.Viewport.Contains(key.Pixel)) return;
        Vector2 point = World(key.Pixel);
        if (!float.IsFinite(point.x + point.y)) return;
        if (!key.FloorOnly)
        {
            var filter = new ContactFilter2D { useTriggers = true };
            filter.SetLayerMask(key.Mask & (1 << LayerMask.NameToLayer("Foreground") | 1 << LayerMask.NameToLayer("Floor")));
            Physics2D.OverlapPoint(point, filter, foreground);
            foreach (var collider in foreground)
            {
                var go = collider.name == "Parent" && collider.transform.parent
                    ? collider.transform.parent.gameObject : collider.gameObject;
                var dec = go.GetComponentInParent<scrDecoration>();
                var indicator = go.GetComponentInParent<EventIndicator>();
                if (indicator && !Owns(indicator)) continue;
                if (!indicator && (!dec || dec is scrPrefabDecoration || dec.forceLock || dec.sourceLevelEvent.locked ||
                    !dec.GetVisible())) continue;
                if (dec && Editor.selectedDecorations.Contains(dec.sourceLevelEvent)) selectedDecorationHit = go;
                var r = go.GetComponentInParent<Renderer>();
                var canvas = go.GetComponentInParent<Canvas>();
                // The editor collider can be a sibling of the visible sprite or text canvas.
                int depth = dec && !dec.syncFloorDepth ? dec.sourceLevelEvent.GetInt("depth") : 0;
                long order = r ? r.sortingOrder : canvas ? canvas.sortingOrder : dec ? -(long)depth : go.layer;
                if (indicator || depth < 0 || (r ? r.sortingLayerName == "Foreground" : canvas ? canvas.sortingLayerName == "Foreground" :
                    go.layer == LayerMask.NameToLayer("Foreground"))) order += 1L << 40;
                Consider(new EditorHit { Floor = -1, Foreground = go, Order = order, StableKey = go.GetInstanceID() });
            }
            PickDecoration(point);
        }
        PickFloor(point, Document, renderer, key.Filter, key.Mask);
    }

    // Virtual decorations have no collider. Test the quads the batch draws.
    private void PickDecoration(Vector2 point)
    {
        DecoStore.Pick(point, decorations);
        foreach (int id in decorations)
        {
            var source = DecoStore.Current.At(id).Source;
            if (Editor.selectedDecorations.Contains(source)) selectedDecorationHit = DecoStore.Current.Handle(id);
            // Native images rank by depth on the foreground pick layer. Ties follow the draw order.
            Consider(new EditorHit { Floor = -1, Decoration = id + 1, Order = (1L << 40) - source.GetInt("depth"),
                StableKey = DecoStore.Current.TopKey(id) });
        }
    }

    private void PickFloor(Vector2 point, IEditorDocument document, VirtualFloorRenderer floors,
        LevelEventType filter, int mask)
    {
        // A bend can cover the next tile's center. Rank real polygon hits by distance,
        // then by draw order for coincident centers. BVH visits lower IDs first.
        var pointArea = new TileIntersection(point);
        var candidates = floors.EditorTree.Point(point);
        while (candidates.Next(out int id))
        {
            document.ReadEditor(id, filter, out var v);
            float distance = ((Vector2)v.Pose.Position - point).sqrMagnitude;
            if (distance < 1e-10f) distance = 0;
            if (!cursor.HasValue && top?.Floor >= 0 && distance >= topDistance) continue;
            if (!floors.Hit(v, pointArea, mask)) continue;
            Consider(new EditorHit { Floor = id, Order = (100L + document.Count - id) * 5, StableKey = id }, distance);
            if (distance == 0 && (!cursor.HasValue || following?.Floor >= 0 && followingDistance == 0)) break;
        }
    }

    private void AdvanceBox()
    {
        long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
        while (query.Next(out int id, until))
        {
            if (id < 0) return;
            Document.ReadEditor(id, key.Filter, out var v);
            if (renderer.Hit(v, area, key.Mask)) box.Add(id);
            if (Stopwatch.GetTimestamp() >= until) return;
        }
        var result = box.Finish();
        box = null;
        ChangeSelection(result);
    }

    private EditorHit? Result(bool advance)
    {
        if (!valid) return null;
        if (!advance) return top;
        cursorDistance = following.HasValue ? followingDistance : topDistance;
        cursor = following ?? top;
        valid = false;
        return cursor;
    }

    public IEnumerator Pick(Vector2 screen, bool advance, CancellationToken token, Action<EditorHit?> done)
    {
        if (!Editing || token.IsCancellationRequested || box != null) yield break;
        StartPoint(Current(screen));
        done(Result(advance));
    }

    private void EnsurePoint(Vector2 pixel)
    {
        var current = Current(pixel);
        if (valid && key.Same(current)) return;
        StartPoint(current);
    }

    internal GameObject[] Objects(bool advance)
    {
        if (!Editing || box != null || EventSystem.current.IsPointerOverGameObject()) return null;
        EnsurePoint(Input.mousePosition);
        var hit = Result(advance);
        if (!hit.HasValue) return null;
        int id = hit.Value.Floor;
        winner[0] = hit.Value.Decoration > 0 ? DecoStore.Current?.Handle(hit.Value.Decoration - 1) :
            id < 0 ? hit.Value.Foreground : Proxy(id, true).gameObject;
        if (!advance && selectedDecorationHit && selectedDecorationHit != winner[0])
        {
            dragObjects[0] = winner[0];
            dragObjects[1] = selectedDecorationHit;
            return dragObjects;
        }
        return winner[0] ? winner : null;
    }

    internal void Cycle()
    {
        if (!Editing || blockedPress || Editor.lastHoveredGizmo || Editor.draggingGizmo ||
            EventSystem.current.IsPointerOverGameObject()) return;
        // Use the press hit even if an in-flight camera tween moved before button-up.
        if (!pressedFloor || !valid) EnsurePoint(Input.mousePosition);
        pressedFloor = false;
        var hit = Result(true);
        if (hit == null)
        {
            ChangeSelection(Empty);
            Editor.DeselectAllDecorations();
        }
        else if (hit.Value.Floor >= 0)
        {
            int id = hit.Value.Floor;
            if (key.FloorOnly && Editor.selectedDecorations.Count > 0)
            {
                foreach (var e in Editor.selectedDecorations)
                    if (e.Get<DecPlacementType>("relativeTo") == DecPlacementType.Tile) e.floor = id;
                scnEditor.selectingFloorID = false;
                FlushInputs();
            }
            else Select(id, RDInput.holdingShift, !RDInput.holdingShift || Count == 0 || id == selection.Anchor);
        }
        else if (hit.Value.Decoration > 0)
        {
            if (DecoStore.Current is { } store) Editor.SelectDecoration(store.At(hit.Value.Decoration - 1).Source);
        }
        else if (hit.Value.Foreground)
        {
            if (hit.Value.Foreground.GetComponentInParent<scrDecoration>() is { } dec)
                Editor.SelectDecoration(dec.sourceLevelEvent);
            else if (hit.Value.Foreground.GetComponentInParent<EventIndicator>() is { } indicator && Owns(indicator))
                ShowEvent(Editor.levelEventsPanel, indicator.evnt);
        }
    }

    private void CancelPointer()
    {
        Release(ref pointer);
        winner[0] = selectedDecorationHit = dragObjects[0] = dragObjects[1] = null;
        foreground.Clear();
        pressedFloor = valid = moving = boxing = free = false;
        top = following = null;
        box = null;
        PreviewDelta = default;
        if (Editor) Editor.draggedEvIndicator = null;
    }

    internal void StartDrag()
    {
        if (!Editor.lockPathEditing && Count > 0 && Contains(selection, top?.Floor ?? -1))
        {
            moving = true;
            start = Input.mousePosition;
        }
    }

    private static Vector3 Snap(Vector3 delta)
    {
        if (RDInput.holdingShift) return delta;
        float step = (RDInput.holdingControl ? .707f : .5f) * ADOBase.controller.tileSize;
        return new Vector3(Mathf.Round(delta.x / step) * step, Mathf.Round(delta.y / step) * step, 0);
    }

    private Vector3 Offset(int id)
    {
        if (id < 0) return Vector3.zero;
        Document.ReadEditor(id, LevelEventType.None, out var v);
        return v.Pose.Position - v.Floor.StartPos;
    }

    internal void Drag(Vector3 delta)
    {
        if (!moving) return;
        var basis = Offset(First) - Offset(First - 1);
        PreviewDelta = Snap(basis + delta) - basis;
    }

    private void CommitDrag()
    {
        var translation = PreviewDelta;
        moving = false;
        PreviewDelta = default;
        if (translation == Vector3.zero) return;
        Command(edit =>
        {
            void Replace(int id, Vector3 shift)
            {
                const LevelEventType type = LevelEventType.PositionTrack;
                RemoveRows(edit, id, type);
                var value = new LevelEvent(id, type);
                value["positionOffset"] = (Vector2)Snap(Offset(id) - Offset(id - 1) + shift) / ADOBase.controller.tileSize;
                value.disabled["positionOffset"] = false;
                value["justThisTile"] = Count == 1;
                edit.Put(0, -1, value, false);
            }
            foreach (var span in Reverse(selection))
            {
                Replace(span.First, translation);
                if (Count > 1 && span.End < Document.Count) Replace(span.End, -translation);
            }
        });
    }

    private void Preview(int id, bool selected, ref EditorVisual v)
    {
        if (moving && selected) v.Pose.Position += PreviewDelta;
        if (!free) return;
        if (id == First) v.Floor.ExitAngle = Mathf.PI / 2 - angle;
        if (id == First + 1) v.Floor.EntryAngle = -Mathf.PI / 2 - angle;
        if (id > First) v.Pose.Position += PreviewDelta;
    }

    private void FreeAngle(Vector2 pixel)
    {
        free = true;
        Document.ReadEditor(First, LevelEventType.None, out var v);
        Vector2 d = World(pixel) - (Vector2)v.Pose.Position;
        float degrees = Vector3.Angle(Vector3.up, d);
        if (d.x < 0) degrees = 360 - degrees;
        if (!RDInput.holdingShift) degrees = Mathf.Round(degrees / 15) * 15;
        angle = Mathf.PI / 2 - degrees * Mathf.Deg2Rad;
        if (First + 1 < Document.Count)
        {
            Document.ReadEditor(First + 1, LevelEventType.None, out var next);
            PreviewDelta = v.Floor.StartPos - next.Floor.StartPos +
                ADOBase.controller.tileSize * new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
        }
    }

    // Only capture floor gestures. Stock handles gizmos, decoration drags, UI, middle pan and zoom.
    internal bool Mouse(bool dragging, bool popup)
    {
        if (!Editing) return false;
        Vector2 pixel = Input.mousePosition;
        bool up = Input.GetMouseButtonUp(0), down = Input.GetMouseButtonDown(0);
        bool blocked = popup || EventSystem.current.IsPointerOverGameObject();
        if (down) blockedPress = blocked || Editor.lastHoveredGizmo;
        if (Input.GetKeyDown(KeyCode.Escape) || popup)
        {
            CancelPointer();
            cursor = null;
            return false;
        }
        if (box != null)
        {
            if (!Current(key.Pixel).Same(key) || down) CancelPointer();
            else { AdvanceBox(); return false; }
        }
        if (moving)
        {
            Drag(World(pixel) - World(start));
            if (up) CommitDrag();
            return false;
        }
        if (boxing)
        {
            if (up)
            {
                boxing = false;
                area = new TileIntersection(World(start), World(new Vector2(pixel.x, start.y)), World(pixel),
                    World(new Vector2(start.x, pixel.y)));
                key = Current(pixel);
                query = renderer.EditorTree.Rectangle(area.Bounds);
                box = new Builder(Document.Count);
                valid = false;
            }
            return false;
        }
        if (Editor.draggedEvIndicator)
        {
            if (!up) return true;
            var indicator = Editor.draggedEvIndicator;
            Editor.draggedEvIndicator = null;
            if (indicator.editable && dragging)
            {
                var floor = indicator.floor;
                double moved = scrMisc.GetAngleMoved((float)floor.entryangle,
                    -indicator.transform.rotation.eulerAngles.z * Mathf.Deg2Rad, !floor.isCCW);
                indicator.evnt["angleOffset"] = Mathf.Round((float)moved * Mathf.Rad2Deg) % 360;
                FlushInputs();
            }
            indicator.circle.color = Color.white;
            return false;
        }
        if (Input.GetMouseButton(1) || Input.GetMouseButtonUp(1))
        {
            if (Editor.draggingGizmo || Editor.lastHoveredGizmo) { free = false; PreviewDelta = default; return false; }
            if (Input.GetMouseButtonUp(1)) { free = false; PreviewDelta = default; return false; }
            if (!blocked && !Editor.userIsEditingAnInputField && !Editor.lockPathEditing && Count == 1)
            {
                FreeAngle(pixel);
                if (up) { free = false; PreviewDelta = default; Create(angle * Mathf.Rad2Deg, false, false); }
            }
            return false;
        }
        if (down)
        {
            pressedFloor = valid = false;
            if (blockedPress) { cursor = null; return true; }
            StartPoint(Current(pixel));
            pressedFloor = top?.Floor >= 0 && !selectedDecorationHit;
            if (RDInput.holdingControl && RDInput.holdingShift && !RDInput.holdingAlt && !top.HasValue)
            {
                start = pixel;
                boxing = true;
                cursor = null;
                return false;
            }
        }
        else if (pressedFloor && !moving)
        {
            int threshold = EventSystem.current.pixelDragThreshold;
            if (dragging || blocked || (pixel - key.Pixel).sqrMagnitude > threshold * threshold)
                pressedFloor = false;
            else if (!up && Input.GetMouseButton(0)) return false;
        }
        return true;
    }
}
