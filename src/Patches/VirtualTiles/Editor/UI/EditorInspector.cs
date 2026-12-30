using System;
using System.Collections;
using System.Collections.Generic;
using ADOFAI;
using ADOFAI.Editor.Models;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class EditorDocument
{
    // The inspector already has a floor and ordinal. Avoid the global key search in EditCopy.
    internal Item InspectorItem(in EditorRow row)
    {
        int i = current.Locate(row.Floor);
        var page = current.Pages[i];
        int local = row.Floor - current.First[i];
        var item = page.Has(local) ? new Item(local, page.Key(local)) : page.Rows[page.Lower(local) + row.Order];
        if (item.Key != row.Key || item.Floor != local) throw new InvalidOperationException("Stale inspector event");
        return item;
    }
}

internal sealed partial class EditorView
{
    private sealed class InputRow
    {
        internal EditorRow Row;
        internal LevelEvent Value, Original;
        internal long Revision;
    }

    private readonly Dictionary<long, InputRow> inputs = new();
    private readonly Dictionary<LevelEvent, InputRow> handles = new();
    private readonly EventPage events = new();
    private static readonly E[] Types = (E[])Enum.GetValues(typeof(E));
    private static readonly AccessTools.FieldRef<E> CachedTab =
        AccessTools.StaticFieldRefAccess<E>(AccessTools.Field(typeof(InspectorPanel), "cacheSelectedEventType"));
    private bool flushing;
    private E panelType;
    private PropertyControl browseControl;
    private LevelEvent browseEvent;
    private long browseRevision;

    internal void Browse(PropertyControl control)
    {
        browseControl = control;
        browseEvent = control.propertiesPanel.inspectorPanel.selectedEvent;
        browseRevision = Document.Revision;
    }

    internal bool AcceptFile(PropertyControl control)
    {
        if (!Editing) return false;
        if (control != browseControl) return true;
        browseControl = null;
        return browseRevision == Document.Revision && control.propertiesPanel.inspectorPanel.selectedEvent == browseEvent;
    }

    internal void DecorationMoved() => pointerGeneration++;

    internal void Initialized(LevelEvent value)
    {
        if (value == null || !handles.TryGetValue(value, out var input)) return;
        if (input.Original.ContainsKey("isNewlyAdded") && !value.ContainsKey("isNewlyAdded"))
            input.Original = DeepCopy(value);
    }

    internal static bool Same(LevelEvent a, LevelEvent b) =>
        a.floor == b.floor && a.active == b.active && a.locked == b.locked && a.visible == b.visible &&
        a.eventType == b.eventType && Equal(a.disabled, b.disabled) && Equal(a.GetData(), b.GetData());

    private static bool Equal(object a, object b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is Dictionary<string, object> data && b is Dictionary<string, object> original)
        {
            if (data.Count != original.Count) return false;
            foreach (var item in data)
                if (!original.TryGetValue(item.Key, out var value) || !Equal(item.Value, value)) return false;
            return true;
        }
        if (a is Dictionary<string, bool> flags && b is Dictionary<string, bool> saved)
        {
            if (flags.Count != saved.Count) return false;
            foreach (var item in flags)
                if (!saved.TryGetValue(item.Key, out bool value) || value != item.Value) return false;
            return true;
        }
        if (a is Vector2 p && b is Vector2 q) return p.x.Equals(q.x) && p.y.Equals(q.y);
        if (a is SerializedMinMaxGradient g && b is SerializedMinMaxGradient h)
            return g.mode == h.mode && g.color1 == h.color1 && g.color2 == h.color2 &&
                Equal(g.gradient1, h.gradient1) && Equal(g.gradient2, h.gradient2);
        if (a is SerializedGradient u && b is SerializedGradient v)
            return u.mode == v.mode && Equal(u.alphaKeys, v.alphaKeys) && Equal(u.colorKeys, v.colorKeys);
        if (a is IDictionary x && b is IDictionary y)
        {
            if (x.Count != y.Count) return false;
            foreach (DictionaryEntry item in x)
                if (!y.Contains(item.Key) || !Equal(item.Value, y[item.Key])) return false;
            return true;
        }
        if (a is IList l && b is IList r)
        {
            if (l.Count != r.Count) return false;
            for (int i = 0; i < l.Count; i++) if (!Equal(l[i], r[i])) return false;
            return true;
        }
        return Equals(a, b);
    }

    private static bool Changed(InputRow input) => !Same(input.Value, input.Original);

    private static object Snapshot(object value)
    {
        if (value is SerializedMinMaxGradient g)
        {
            if (g.gradient1.HasValue) g.gradient1 = (SerializedGradient)Snapshot(g.gradient1.Value);
            if (g.gradient2.HasValue) g.gradient2 = (SerializedGradient)Snapshot(g.gradient2.Value);
            return g;
        }
        if (value is SerializedGradient gradient)
        {
            gradient.alphaKeys = (SerializedGradient.AlphaKey[])gradient.alphaKeys?.Clone();
            gradient.colorKeys = (SerializedGradient.ColorKey[])gradient.colorKeys?.Clone();
            return gradient;
        }
        if (value is IDictionary dict)
        {
            var result = (IDictionary)Activator.CreateInstance(value.GetType());
            foreach (DictionaryEntry pair in dict) result.Add(pair.Key, Snapshot(pair.Value));
            return result;
        }
        if (value is Array array)
        {
            var result = (Array)array.Clone();
            for (int i = 0; i < array.Length; i++) result.SetValue(Snapshot(array.GetValue(i)), i);
            return result;
        }
        if (value is IList list)
        {
            var result = (IList)Activator.CreateInstance(value.GetType());
            foreach (var item in list) result.Add(Snapshot(item));
            return result;
        }
        return value;
    }

    private static LevelEvent DeepCopy(LevelEvent e)
    {
        var copy = e.Copy();
        foreach (var pair in e.GetData())
            copy[pair.Key] = Snapshot(pair.Value);
        return copy;
    }

    private void ClearInputs()
    {
        inputs.Clear();
        handles.Clear();
        events.Invalidate();
    }

    private LevelEvent Track(EditorRow row, LevelEvent value = null)
    {
        if (inputs.TryGetValue(row.Key, out var cached)) return cached.Value;
        value ??= !row.Decoration && Document is EditorDocument doc
            ? doc.InspectorItem(row).Copy(row.Floor) : Document.EditCopy(row.Key);
        var input = new InputRow { Row = row, Value = value, Original = DeepCopy(value), Revision = Document.Revision };
        inputs.Add(row.Key, input);
        handles[value] = input;
        return value;
    }

    private bool RebindInspector(EditorDocument doc, ref EditorSelection next)
    {
        bool single = Count == 1 && next.Count == 1 && First != 0 && next.Focus != 0 &&
            indicatorCount == 0 && next.EventKey == 0 && next.Tab == E.None;
        var panel = Editor.levelEventsPanel;
        bool reuse = false;
        if (single && selection.Tab == panel.selectedEventType)
        {
            int n = doc.CountRows(next.Focus, E.None, false);
            if (n == 0 && selection.Tab == E.None && panel.selectedEvent == null)
                reuse = doc.CountRows(First, E.None, false) == 0;
            else if (n == 1 && selection.Tab == E.Twirl && inputs.Count == 1 &&
                inputs.TryGetValue(selection.EventKey, out var input) && input.Value == panel.selectedEvent &&
                doc.CountRows(First, E.None, false) == 1 && doc.InspectorItem(input.Row).Value == null)
            {
                var row = doc.RowAt(next.Focus, E.None, false, 0);
                // Only bitset Twirls are guaranteed identical, active and property-free.
                if (row.Type == E.Twirl && doc.InspectorItem(row).Value == null)
                {
                    inputs.Remove(input.Row.Key);
                    input.Row = row;
                    input.Value.floor = input.Original.floor = row.Floor;
                    inputs.Add(row.Key, input);
                    next.Tab = row.Type;
                    next.EventKey = row.Key;
                    reuse = true;
                }
            }
        }
        if (!reuse)
        {
            foreach (var input in inputs.Values) handles.Remove(input.Value);
            inputs.Clear();
        }
        foreach (var input in handles.Values) input.Revision = doc.Revision;
        return reuse;
    }

    internal void TrackSettings(LevelEvent value)
    {
        if (value == null || !value.eventType.IsSetting() || handles.ContainsKey(value)) return;
        var row = new EditorRow { Type = value.eventType };
        // Controls can edit the live facade while the previous settings are still compiling.
        handles[value] = new InputRow { Row = row, Value = value, Original = Document.SettingsCopy(row.Type), Revision = Document.Revision };
    }

    internal bool TrackDecoration(LevelEvent value)
    {
        if (value == null || !Editing && !publishing) return false;
        if (handles.TryGetValue(value, out var known)) return known.Revision == Document.Revision && known.Row.Decoration;
        int index = Document.Facade.decorations.IndexOf(value);
        if (index < 0) return false;
        int lo = 0, hi = Document.CountRows(value.floor, E.None, true);
        while (lo < hi)
        {
            int i = (lo + hi) / 2;
            var row = Document.RowAt(value.floor, E.None, true, i);
            if (row.Order < index) { lo = i + 1; continue; }
            if (row.Order > index) { hi = i; continue; }
            if (row.Type != value.eventType) return false;
            Track(row, value);
            return true;
        }
        return false;
    }

    private long[] SelectedDecorationKeys()
    {
        var selected = Editor.selectedDecorations;
        var keys = selected.Count == 0 ? null : new long[selected.Count];
        for (int i = 0; i < selected.Count; i++)
            if (TrackDecoration(selected[i])) keys[i] = handles[selected[i]].Row.Key;
        return keys;
    }

    internal void DecorationsChanged()
    {
        if (publishing || !Editing) return;
        var keys = SelectedDecorationKeys();
        bool restoreFloor = Count == 1 && keys == null && selection.DecorationKeys?.Length > 0;
        // Ctrl-toggle nests two deselections. Keep the undo selection until the outer scope commits.
        if (restoreFloor && Editor.changingState != 0) return;
        selection.DecorationKeys = keys;
        if (keys != null) HideFloorControls();
        else if (restoreFloor) Editor.OnSelectedFloorChange();
    }

    private void RestoreDecorations(long[] keys)
    {
        if (keys == null || keys.Length == 0) return;
        var selected = Editor.selectedDecorations;
        selected.Clear();
        var rows = Document.Facade.decorations;
        foreach (var row in ((EditorDocument)Document).DecorationRows(new HashSet<long>(keys)))
        {
            if (row.Order >= rows.Count) break;
            var value = rows[row.Order];
            // TrackDecoration would search both lists for every row.
            if (value.floor == row.Floor && value.eventType == row.Type && !handles.ContainsKey(value)) Track(row, value);
            if (TrackDecoration(value)) Editor.SelectDecoration(value, false, false, true, true);
        }
        if (selected.Count != 0)
        {
            HideFloorControls();
            Editor.levelEventsPanel.ShowInspector(true, true);
            Editor.levelEventsPanel.ShowPanel(selected[0].eventType);
        }
        else selection.DecorationKeys = null;
    }

    internal long KeyOf(LevelEvent e)
    {
        if (e != null && (handles.TryGetValue(e, out var handle) || TrackDecoration(e) && handles.TryGetValue(e, out handle)) &&
            handle.Revision == Document.Revision) return handle.Row.Key;
        throw new InvalidOperationException("This event is no longer open.");
    }

    private void WriteInputs(ref IEditorEdit edit)
    {
        foreach (var input in handles.Values)
        {
            if (input.Revision != Document.Revision || !Changed(input)) continue;
            edit ??= Document.Begin(Document.Revision, selection, true);
            var value = input.Value;
            if (value.eventType != input.Row.Type || !value.eventType.IsSetting() && !input.Row.Decoration &&
                (uint)value.floor >= Document.Count) throw new ArgumentException("Invalid event type or floor.");
            foreach (var pair in value.GetData())
                if (pair.Value is float f && !float.IsFinite(f) || pair.Value is double d && !double.IsFinite(d) ||
                    pair.Value is Vector2 v && (float.IsInfinity(v.x) || float.IsInfinity(v.y)))
                    throw new ArgumentException("Invalid number: " + pair.Key);
            if (value.eventType.IsSetting()) edit.Settings(value);
            else edit.Put(input.Row.Key, input.Row.Decoration || value.floor == input.Row.Floor ? input.Row.Order : -1,
                value, input.Row.Decoration);
        }
    }

    private void RejectInputs(Exception ex)
    {
        foreach (var input in handles.Values)
        {
            if (!Changed(input)) continue;
            EditorDocument.Restore(input.Value, DeepCopy(input.Original));
            var panel = input.Row.Type.IsSetting() ? Editor.settingsPanel : Editor.levelEventsPanel;
            if (panel.selectedEvent == input.Value) panel.GetPanelOfType(input.Value)?.SetProperties(input.Value);
        }
        Editor.ShowNotification(ex.Message);
    }

    public bool FlushInputs()
    {
        if (flushing || publishing) return true;
        if (!Editing) return false;
        IEditorEdit edit = null;
        flushing = true;
        try
        {
            WriteInputs(ref edit);
            if (edit == null) return true;
            // Stock closes its save scope before the decoration selection postfix runs.
            if (Count == 1 && (Editor.selectedDecorations.Count != 0 || selection.DecorationKeys != null))
            {
                var after = selection;
                after.DecorationKeys = SelectedDecorationKeys();
                edit.Select(after);
            }
            var submitted = edit;
            edit = null;
            session.Submit(submitted);
            return false;
        }
        catch (Exception ex)
        {
            RejectInputs(ex);
            return false;
        }
        finally { edit?.Dispose(); flushing = false; }
    }

    internal int RowCount(E type) => Count == 1 ? Document.CountRows(First, type, false) : 0;

    internal List<LevelEvent> FloorEvents(int id, E type)
    {
        if (type.IsSetting()) return null;
        int n = (uint)id < Document.Count ? Document.CountRows(id, type, false) : 0;
        if (n > EventPage.Capacity) throw new NotSupportedException("Use the paged inspector for more than 128 events.");
        var result = new List<LevelEvent>(n);
        for (int i = 0; i < n; i++) result.Add(Track(Document.RowAt(id, type, false, i)));
        return result;
    }

    internal void Tabs(InspectorPanel panel, int floor)
    {
        if (Count != 1 || floor != First || (uint)floor >= Document.Count) return;
        int count = Document.CountRows(floor, E.None, false);
        if (count == 0) { panel.HideAllInspectorTabs(); return; }
        Span<bool> held = stackalloc bool[256];
        for (int i = 0; i < count; i++) held[(byte)Document.RowAt(floor, E.None, false, i).Type] = true;
        E tab = E.None;
        int n = 0;
        E preferred = selection.Tab == E.None ? CachedTab() : selection.Tab;
        foreach (var type in Types)
        {
            if (type == E.None || !held[(byte)type]) continue;
            if (tab == E.None || type == preferred) tab = type;
            n++;
        }
        if (n == 0) { panel.HideAllInspectorTabs(); return; }
        if (!Editor.SelectionDecorationIsEmpty()) Editor.DeselectAllDecorations();
        panel.titleCanvas.SetActive(true);
        float height = panel.tabs.rect.height;
        float step = n * 68 < height ? 68 : height / n + (height - n * 68) / (n * n);
        int pos = 0;
        foreach (RectTransform t in panel.tabs)
        {
            var item = t.GetComponent<InspectorTab>();
            bool active = item && item.levelEventType != E.None && held[(byte)item.levelEventType];
            t.gameObject.SetActive(active);
            if (active) t.anchoredPosition = new Vector2(t.anchoredPosition.x, -step * pos++);
        }
        panel.ShowPanel(tab, Math.Clamp(selection.TabIndex, 0, RowCount(tab) - 1));
        panel.ShowInspector(true);
    }

    internal void ShowEvent(InspectorPanel panel, LevelEvent e)
    {
        if (e == null || e.floor != First || !handles.TryGetValue(e, out var handle)) return;
        int index = IndexOf(handle.Row);
        if (index >= 0) panel.ShowPanel(e.eventType, index);
    }

    private int IndexOf(EditorRow row)
    {
        int lo = 0, hi = Document.CountRows(row.Floor, row.Type, false);
        while (lo < hi)
        {
            int i = (lo + hi) / 2;
            var other = Document.RowAt(row.Floor, row.Type, false, i);
            if (other.Key == row.Key) return i;
            if (other.Order < row.Order) lo = i + 1;
            else hi = i;
        }
        return -1;
    }

    internal void PanelOpened(InspectorPanel panel, E type)
    {
        if (type.IsSetting()) { TrackSettings(panel.selectedEvent); return; }
        if (panel != Editor.levelEventsPanel) return;
        if (type == E.None) panel.selectedEvent = null;
        // Keep the floor's event and index while the decoration panel opens or closes.
        if (Count == 1 && (Editor.selectedDecorations.Count != 0 || selection.DecorationKeys?.Length > 0)) return;
        if (type == E.None)
        {
            selection.Tab = E.None;
            selection.TabIndex = 0;
            selection.EventKey = 0;
            return;
        }
        if (panel.selectedEvent == null || !handles.TryGetValue(panel.selectedEvent, out var input)) return;
        selection.Tab = type;
        selection.TabIndex = panel.EventNumOfTab(type);
        selection.EventKey = input.Row.Key;
    }

    internal List<LevelEvent> PanelRows(E type)
    {
        panelType = type;
        return null;
    }

    internal int PanelCount => RowCount(panelType);
    internal LevelEvent PanelRow(int index)
    {
        if (inputs.Count >= EventPage.Capacity)
        {
            long discard = 0;
            foreach (var pair in inputs)
            {
                if (pair.Value.Row.Decoration || pair.Key == selection.EventKey) continue;
                bool visible = false;
                for (int i = 0; i < indicatorCount; i++) visible |= indicators[i].evnt == pair.Value.Value;
                if (!visible && !Changed(pair.Value)) { discard = pair.Key; break; }
            }
            if (discard != 0) { handles.Remove(inputs[discard].Value); inputs.Remove(discard); }
        }
        return Track(Document.RowAt(First, panelType, false, index));
    }
}
