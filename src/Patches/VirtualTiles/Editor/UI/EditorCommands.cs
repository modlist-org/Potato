using System;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;
using Op = ADOFAI.FloorHelper.TransformOperation;
using static Potato.LogicalSelection;

namespace Potato;

internal sealed partial class EditorView
{
    private delegate float AngleField(scnEditor editor, out bool ok);
    private static readonly AngleField ReadAngle = AccessTools.MethodDelegate<AngleField>(
        AccessTools.Method(typeof(scnEditor), "GetArbitraryAngleFromField"));
    private static readonly AccessTools.FieldRef<scnEditor, bool> Absolute =
        AccessTools.FieldRefAccess<scnEditor, bool>("useAbsoluteArbitraryAngle");
    private LevelEvent color, sound;
    private int copied;
    private float firstAngle;
    private readonly List<(LevelEvent Value, EditorDocument.Item Source)> decorationClipboard = new();

    private bool Command(Action<IEditorEdit> apply, bool history = true)
    {
        if (!Editing || publishing || flushing) return false;
        IEditorEdit edit = null;
        try
        {
            WriteInputs(ref edit);
            edit ??= Document.Begin(Document.Revision, selection, history);
            apply(edit);
            var submitted = edit;
            edit = null;
            session.Submit(submitted);
            return true;
        }
        catch (Exception ex) { RejectInputs(ex); return false; }
        finally { edit?.Dispose(); }
    }

    private bool Valid(int id) => (uint)id < Document.Count;

    internal bool Delete(EditorSelection target, bool backwards)
    {
        int first = Math.Min(target.Anchor, target.Focus);
        if (Editor.lockPathEditing || first <= 0 || !Valid(Math.Max(target.Anchor, target.Focus))) return false;
        return Command(edit => Delete(edit, target, backwards));
    }

    private void Delete(IEditorEdit edit, EditorSelection target, bool backwards)
    {
        foreach (var span in Reverse(target)) edit.Splice(span.First, span.End - span.First, Array.Empty<float>());
        int id = Math.Min(target.Anchor, target.Focus);
        id = backwards ? id - 1 : Math.Min(id, Document.Count - target.Count - 1);
        edit.Select(Range(id, id));
    }

    internal void DeleteSelection(string name, bool backwards)
    {
        if (Count == 0) return;
        switch (name)
        {
            case "DeleteSingleSelection":
                int id = First + (backwards ? 0 : 1);
                Delete(Range(id, id), true);
                break;
            case "DeleteSubsequentFloors": Delete(Range(First + 1, Document.Count - 1), true); break;
            case "DeletePrecedingFloors":
                if (First > 0) Delete(Range(1, First), true);
                break;
            default: Delete(selection, backwards); break;
        }
    }

    internal void Transform(int id, Op operation, bool range)
    {
        if (Editor.lockPathEditing || (range ? Count == 0 : !Valid(id))) return;
        var target = range ? selection : Range(id, id);
        Command(edit =>
        {
            foreach (var span in Reverse(target))
                for (int i = Math.Max(1, span.First); i < span.End; i++)
                    edit.SetAngle(i, FloorHelper.Transform(Document.AngleOf(i), operation));
        });
    }

    internal float Direction(int id) => id <= 0 ? 0 : Document.AngleOf(id);

    internal float CharAngle(int id, char c)
    {
        if (FloorHelper.TryGetPathInDegrees(c, out float degrees)) return degrees;
        if ("56789hjty".IndexOf(c) < 0) throw new ArgumentException("Invalid tile direction.");
        return Direction(id) + FloorHelper.MigratePathData(c.ToString())[0];
    }

    internal void Arbitrary(bool midspin)
    {
        if (Count != 1 || Editor.lockPathEditing) return;
        float degrees = ReadAngle(Editor, out bool ok);
        Editor.floorButtonArbitrary.text = ok ? degrees.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        if (!ok || !float.IsFinite(degrees) || degrees != 0 && Math.Abs(degrees) < .01f) return;
        Document.ReadEditor(First, E.None, out var v);
        degrees = (180 - degrees) * (v.Floor.CCW ? -1 : 1);
        if (!Absolute(Editor)) degrees += Direction(midspin && Direction(First) == 999 ? First - 1 : First);
        if (midspin && degrees != 0 && Math.Abs(degrees) <= .01f) return;
        Create(degrees, false, midspin);
    }

    internal void ReplaceAngle()
    {
        if (Count != 1 || First <= 0 || Editor.lockPathEditing) return;
        float degrees = ReadAngle(Editor, out bool ok);
        if (ok && float.IsFinite(degrees)) Command(edit => edit.SetAngle(First, degrees));
    }

    private bool Backwards(int id, float degrees, bool paste)
    {
        Document.ReadEditor(id, E.None, out var v);
        var f = v.Floor;
        double arc = scrMisc.GetAngleMoved(f.EntryAngle, f.ExitAngle, !f.CCW);
        return Mathf.Approximately(Mathf.Abs(450 - (float)(f.EntryAngle * Mathf.Rad2Deg)) % 360, degrees % 360) &&
            (paste || !scrMisc.ApproximatelyFloor(arc, 2 * Mathf.PI) && !scrMisc.ApproximatelyFloor(f.EntryAngle, f.ExitAngle));
    }

    internal void Create(float degrees, bool fullSpin, bool midspin)
    {
        if (Count != 1 || Editor.lockPathEditing || fullSpin && First == 0) return;
        if (!fullSpin && Backwards(First, degrees, false)) Delete(selection, true);
        else Insert(First, degrees, midspin, true);
    }

    internal void Insert(int after, float degrees, bool midspin, bool select)
    {
        if (!Valid(after) || Editor.lockPathEditing || !float.IsFinite(degrees)) return;
        Insert(after, midspin ? new[] { degrees, 999f } : new[] { degrees }, select);
    }

    internal void Polygon(int sides, float turn)
    {
        if (Count != 1 || Editor.lockPathEditing) return;
        float direction = Direction(First);
        var angles = new float[sides];
        for (int i = 0; i < sides; i++) angles[i] = direction += turn;
        Insert(First, angles, true);
    }

    private void Insert(int after, float[] angles, bool select)
    {
        Command(edit =>
        {
            edit.Splice(after + 1, 0, angles);
            int id = after + angles.Length;
            if (select)
            {
                edit.Select(Range(id, id));
                jumpOnPublish = id;
            }
        });
    }

    private void RemoveRows(IEditorEdit edit, int floor, E type, bool decorations = false)
    {
        for (int i = Document.CountRows(floor, type, decorations) - 1; i >= 0; i--)
            edit.Remove(Document.RowAt(floor, type, decorations, i).Key);
    }

    internal void Copy(EditorSelection source, bool cut, bool eventsOnly, bool sameType)
    {
        int first = Math.Min(source.Anchor, source.Focus);
        if (source.Count == 0 || cut && (Editor.lockPathEditing || source.Count > 1 && first == 0)) return;
        if (eventsOnly && source.EventKey == 0) return;
        float direction = Direction(first);
        if (!Command(edit =>
        {
            edit.Copy(source, eventsOnly, sameType, !eventsOnly);
            if (!cut) return;
            if (source.Count > 1) Delete(edit, source, true);
            else if (eventsOnly && !sameType) edit.Remove(source.EventKey);
            else
            {
                RemoveRows(edit, first, eventsOnly ? source.Tab : E.None);
                if (!eventsOnly) RemoveRows(edit, first, E.None, true);
            }
        }, cut)) return;
        copied = source.Count;
        firstAngle = direction;
        decorationClipboard.Clear();
        if (!cut) Flash(source);
    }

    private void Flash(EditorSelection target)
    {
        flash = target;
        flashUntil = Time.unscaledTime + .25f;
    }

    internal scnEditor.FloorData CopyOf(int id, bool selectedOnly, bool same)
    {
        var actions = new List<LevelEvent>();
        var decorations = new List<LevelEvent>();
        if (!Valid(id)) return default;
        E type = selectedOnly ? selection.Tab : E.None;
        int n = Document.CountRows(id, type, false);
        for (int i = 0; i < n; i++)
        {
            var row = Document.RowAt(id, type, false, i);
            if (selectedOnly && !same && row.Key != selection.EventKey) continue;
            var value = Document.EditCopy(row.Key);
            value.floor = -1;
            actions.Add(value);
        }
        if (!selectedOnly)
            for (int i = 0; i < Document.CountRows(id, E.None, true); i++)
            {
                var value = Document.EditCopy(Document.RowAt(id, E.None, true, i).Key);
                if (value.Get<DecPlacementType>("relativeTo") == DecPlacementType.Tile) decorations.Add(value);
            }
        return new scnEditor.FloorData('R', Direction(id), actions, decorations);
    }

    internal void Paste(bool eventsOnly, bool decorations, bool forcePath = false)
    {
        if (!eventsOnly && decorationClipboard.Count > 0) { PasteDecorations(false); return; }
        if (Count == 0 || copied == 0 || Editor.lockPathEditing) return;
        bool replace = !eventsOnly && (forcePath || copied > 1);
        if (eventsOnly && Count > 1 && copied != 1 || replace && Count > 1 && First == 0) return;
        var target = replace ? selection : PasteTargets(selection);
        if (replace && Count > 1) target = Range(First - 1, First - 1);
        if (replace && Backwards(target.Focus, firstAngle, true)) return;
        if (Command(edit =>
        {
            if (replace && Count > 1) Delete(edit, selection, true);
            edit.Paste(target, !replace, !eventsOnly, decorations);
        })) Flash(replace ? Range(target.Focus + 1, target.Focus + copied) : target);
    }

    private static E Conflict(E type) => type switch
    {
        E.Hold => E.Pause, E.Pause => E.Hold, E.Twirl => E.FreeRoam, E.FreeRoam => E.Twirl, _ => E.None
    };

    internal void PasteEvents(int id, scnEditor.FloorData source, bool decorations, bool overwrite, bool select)
    {
        if (!Valid(id) || Editor.lockPathEditing || source.levelEventData == null) return;
        if (source.levelEventData.Count == 0 && (!decorations || source.attachedDecorations?.Count is null or 0)) return;
        Command(edit =>
        {
            if (overwrite) RemoveRows(edit, id, E.None);
            var used = new HashSet<E>();
            bool Has(E t) => t != E.None && (used.Contains(t) || !overwrite && Document.CountRows(id, t, false) > 0);
            foreach (var value in source.levelEventData)
            {
                var type = value.eventType;
                if (id == 0 && !value.info.allowFirstFloorCheck || EditorConstants.soloTypes.Contains(type) && Has(type) ||
                    Has(Conflict(type)) || type == E.FreeRoam && id + 1 == Document.Count) continue;
                used.Add(type);
                var copy = DeepCopy(value);
                copy.floor = id;
                edit.Put(0, -1, copy, false);
            }
            if (decorations && source.attachedDecorations != null)
                foreach (var value in source.attachedDecorations)
                {
                    var copy = DeepCopy(value);
                    copy.floor = id;
                    edit.Put(0, -1, copy, true);
                }
            if (select) edit.Select(Range(id, id));
        });
    }

    private bool Allowed(E type) => !Editor.lockPathEditing || type is E.Checkpoint or E.Bookmark;

    internal void Add(int id, E type, bool toggle)
    {
        if (!Valid(id) || type == E.None || !Allowed(type)) return;
        E conflict = Conflict(type);
        if (conflict != E.None && Document.CountRows(id, conflict, false) > 0 ||
            type == E.FreeRoam && id == Document.Count - 1) { Editor.ShowNotification("Incompatible tile event."); return; }
        int count = Document.CountRows(id, type, false);
        if (count > 0 && toggle && (EditorConstants.toggleableTypes.Contains(type) || type == E.Bookmark))
        {
            Command(edit => edit.Remove(Document.RowAt(id, type, false, 0).Key));
            return;
        }
        if (count > 0 && EditorConstants.soloTypes.Contains(type)) return;
        Command(edit =>
        {
            // Put supplies FreeRoam companion events, filter defaults and predecessor hitsound volume.
            var e = new LevelEvent(id, type);
            var current = Editor.levelEventsPanel.selectedEvent;
            if (!Persistence.disableAutoAngleOffset && current != null && current.ContainsKey("angleOffset") &&
                e.ContainsKey("angleOffset") && type != E.SetSpeed) e["angleOffset"] = current["angleOffset"];
            var after = selection;
            after.EventKey = edit.Put(0, -1, e, false);
            after.Tab = type;
            after.TabIndex = count;
            edit.Select(after);
        });
    }

    internal void RemoveSelected(E type)
    {
        if (type == E.None || !Allowed(type)) return;
        if (Editor.selectedDecorations.Count != 0) { Remove(Editor.selectedDecorations); return; }
        int index = Editor.levelEventsPanel.EventNumOfTab(type);
        if ((uint)index < RowCount(type)) Command(edit => edit.Remove(Document.RowAt(First, type, false, index).Key));
    }

    internal void Remove(IList<LevelEvent> values)
    {
        if (values == null || values.Count == 0) return;
        Command(edit =>
        {
            foreach (var value in values)
                if (value != null && Allowed(value.eventType)) edit.Remove(KeyOf(value));
        });
    }

    internal void Flag(string name, LevelEvent value, bool state)
    {
        if (value == null || !Allowed(value.eventType)) return;
        Command(edit =>
        {
            void Set(LevelEvent row)
            {
                long key = KeyOf(row);
                var copy = DeepCopy(row);
                if (name == "EnableEvent") copy.active = state;
                else if (name == "ShowEvent") copy.visible = state;
                else copy.locked = state;
                edit.Put(key, handles[row].Row.Order, copy, row.IsDecoration);
            }
            if (value.isFake) foreach (var row in value.realEvents) Set(row);
            else Set(value);
        });
    }

    private LevelEvent Previous(E type, int id)
    {
        string query = "type:" + type;
        var page = new EditorRow[1];
        int lo = 0, hi = Document.Search(query, 0, page);
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            Document.Search(query, mid, page);
            if (page[0].Floor <= id) lo = mid + 1;
            else hi = mid;
        }
        while (lo > 0)
        {
            Document.Search(query, --lo, page);
            var e = Document.EditCopy(page[0].Key);
            if (e.active) return e;
        }
        return null;
    }

    internal void Style(string name, int id)
    {
        if (!Valid(id)) return;
        bool track = name.Contains("TrackColor");
        E type = track ? E.ColorTrack : E.SetHitsound;
        if (name.StartsWith("Copy", StringComparison.Ordinal))
        {
            if (Document.CountRows(id, type, false) == 0) { Editor.ShowNotification("No event to copy."); return; }
            var value = Document.EditCopy(Document.RowAt(id, type, false, 0).Key);
            if (track) color = value; else sound = value;
            return;
        }
        var source = track ? color : sound;
        if (source == null || id == 0 || Editor.lockPathEditing) return;
        bool single = name.EndsWith("SingleTile", StringComparison.Ordinal);
        var prior = single ? Previous(type, id) : null;
        if (single && (prior == null || prior.floor == 0)) return;
        Command(edit =>
        {
            RemoveRows(edit, id, type);
            var value = DeepCopy(source);
            value.floor = id;
            edit.Put(0, -1, value, false);
            if (single && id < Document.Count - 2 && Document.CountRows(id + 1, type, false) == 0)
            {
                prior.floor = id + 1;
                edit.Put(0, -1, prior, false);
            }
        });
    }

    internal LevelEvent AddDecoration(E type, LevelEvent value, int index)
    {
        if (value == null)
        {
            value = new LevelEvent(Count == 1 ? First : -1, type);
            if (Count == 1) value["relativeTo"] = DecPlacementType.Tile;
            value["position"] = Count == 1 ? Vector2.zero : (Vector2)Editor.camera.transform.position / ADOBase.controller.tileSize;
        }
        return Command(edit =>
        {
            var next = Empty;
            next.DecorationKeys = new[] { edit.Put(0, index < 0 ? -1 : index + 1, value, true) };
            edit.Select(next);
        }) ? value : null;
    }

    internal void CopyDecorations(LevelEvent one, bool clear, bool cut)
    {
        var values = one == null ? new List<LevelEvent>(Editor.selectedDecorations) : new List<LevelEvent> { one };
        values.Sort((x, y) => Document.Facade.decorations.IndexOf(x).CompareTo(Document.Facade.decorations.IndexOf(y)));
        if (clear) decorationClipboard.Clear();
        foreach (var e in values) decorationClipboard.Add((DeepCopy(e), Document.DecorationSource(KeyOf(e))));
        copied = 0;
        if (cut) Remove(values);
    }

    internal void Reorder(List<scrDecoration> dragged, LevelEvent target, bool below)
    {
        if (!Editing || dragged.Count == 0 || !TrackDecoration(target)) return;
        int at = handles[target].Row.Order;
        var rows = new List<InputRow>(dragged.Count);
        foreach (var decoration in dragged)
        {
            if (!decoration || !TrackDecoration(decoration.sourceLevelEvent)) return;
            rows.Add(handles[decoration.sourceLevelEvent]);
        }
        rows.Sort((x, y) => x.Row.Order.CompareTo(y.Row.Order));
        if (!rows.Exists(r => r.Value == target)) at += (below ? 1 : 0) - rows.FindAll(r => r.Row.Order < at).Count;
        at = Math.Clamp(at, 0, Document.Facade.decorations.Count - rows.Count);
        Command(edit =>
        {
            // Move rightmost entries first when shifting right to preserve the intervening rows.
            for (int i = rows.Count - 1; i >= 0; i--)
                if (rows[i].Row.Order < at + i) edit.Put(rows[i].Row.Key, at + i, rows[i].Value, true);
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Row.Order > at + i) edit.Put(rows[i].Row.Key, at + i, rows[i].Value, true);
        });
    }

    internal void PasteDecorations(bool duplicate)
    {
        if (duplicate) CopyDecorations(null, true, false);
        if (decorationClipboard.Count == 0) return;
        long size = checked((long)decorationClipboard.Count * Math.Max(1, Count));
        if (size + Document.Facade.decorations.Count > 1000000) { Editor.ShowNotification("Paste limit exceeded"); return; }
        Command(edit =>
        {
            var after = Empty;
            after.DecorationKeys = new long[size];
            int n = 0, order = -1;
            var indices = new List<int>();
            foreach (var e in Editor.selectedDecorations) indices.Add(Document.Facade.decorations.IndexOf(e));
            indices.Sort();
            if (indices.Count > 0) order = indices[indices.Count - 1] + 1;
            void Put(int id)
            {
                foreach (var source in decorationClipboard)
                {
                    var e = DeepCopy(source.Value);
                    if (id >= 0) { e.floor = id; e["relativeTo"] = DecPlacementType.Tile; }
                    int at = duplicate && n < indices.Count ? indices[n] + 1 : order;
                    after.DecorationKeys[n] = edit.Put(0, at < 0 ? -1 : at + n, e, true, source.Source);
                    n++;
                }
            }
            if (Count == 0) Put(-1);
            else foreach (var span in Reverse(selection)) for (int i = span.First; i < span.End; i++) Put(i);
            edit.Select(after);
        });
    }
}
