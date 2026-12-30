using System;
using System.Collections.Generic;
using ADOFAI;
using ADOFAI.Editor.Panels;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;

namespace Potato;

internal sealed class EventPage
{
    internal const int Capacity = 128;
    internal readonly EditorRow[] Rows = new EditorRow[Capacity];
    internal int First { get; private set; }
    internal int Total { get; private set; }
    internal int Bound => Math.Max(0, Math.Min(Capacity, Total - First));
    private string query;
    private long revision = -1;

    internal void Invalidate() => revision = -1;

    internal bool Bind(IEditorDocument doc, string search, int offset, int visible)
    {
        if (revision == doc.Revision && search == query && (offset < Total || Total == 0 && offset == 0) && offset >= First &&
            Math.Min(Total, offset + visible) <= First + Bound) return false;
        First = Math.Max(0, offset - (Capacity - Math.Min(visible, Capacity)) / 2);
        Total = doc.Search(search, First, Rows);
        if (First >= Total && First > 0)
        {
            First = Math.Max(0, Total - Capacity);
            Total = doc.Search(search, First, Rows);
        }
        revision = doc.Revision;
        query = search;
        return true;
    }
}

internal sealed partial class EditorView
{
    private static readonly AccessTools.FieldRef<PropertyControl_List, List<LevelEvent>> Filtered =
        AccessTools.FieldRefAccess<PropertyControl_List, List<LevelEvent>>("filteredEvents");
    private static readonly AccessTools.FieldRef<ListItem, TMPro.TMP_Text> TagText =
        AccessTools.FieldRefAccess<ListItem, TMPro.TMP_Text>("itemTagText");
    private readonly EventPage comments = new();
    private int commentIndex, selectedRow = -1;
    private string search, commentQuery;
    private double scrollRow;
    private float lastY;
    private const int ScrollLimit = 16384;

    internal void Filter(PropertyControl_EventsList list, string text, bool reset)
    {
        if (reset || text != search)
        {
            selectedRow = -1;
            lastY = 0;
            scrollRow = 0;
            list.contentRT.anchoredPosition = Vector2.zero;
        }
        search = text;
        events.Invalidate();
        list.RefreshItemsList(true);
    }

    internal void UpdateList(PropertyControl_EventsList list)
    {
        var content = list.contentRT;
        float h = list.listItemPool.itemPrefab.GetComponent<RectTransform>().rect.height;
        if (!(h > 0)) return;
        float height = list.viewportRect.rect.height;
        int visible = Math.Min(EventPage.Capacity, Mathf.CeilToInt(height / h) + 2);
        float y = content.anchoredPosition.y;
        double max = Math.Max(0, events.Total - (double)height / h);
        double extent = Math.Max(1, Math.Min(ScrollLimit, events.Total) * h - height);
        if (events.Total <= ScrollLimit || Math.Abs(y - lastY) > height || y <= 0 || y >= extent)
            scrollRow = y / extent * max;
        else scrollRow += (y - lastY) / h;
        scrollRow = Math.Clamp(scrollRow, 0, max);
        int start = (int)scrollRow;
        var filtered = Filtered(list);
        bool changed = events.Bind(Document, search, start, visible);
        max = Math.Max(0, events.Total - (double)height / h);
        if (scrollRow > max)
        {
            scrollRow = max;
            start = (int)scrollRow;
            changed |= events.Bind(Document, search, start, visible);
        }
        if (changed || filtered.Count != events.Bound)
        {
            filtered.Clear();
            for (int i = 0; i < events.Bound; i++) filtered.Add(((EditorDocument)Document).InspectorItem(events.Rows[i]).Copy(events.Rows[i].Floor));
        }
        content.sizeDelta = new Vector2(content.sizeDelta.x, Math.Min(ScrollLimit, events.Total) * h);
        // Keep the scrollbar proportional while small wheel steps move by individual rows.
        if (events.Total > ScrollLimit && max > 0)
        {
            y = (float)(scrollRow / max * (ScrollLimit * h - height));
            content.anchoredPosition = new Vector2(0, y);
        }
        lastY = y;
        list.noItemsText.gameObject.SetActive(events.Total == 0);
        int n = Math.Max(0, Math.Min(visible, events.Total - start));
        var shown = list.ShownItems;
        while (shown.Count > n)
        {
            int i = shown.Count - 1;
            list.listItemPool.SendItemBackToPool(shown[i].gameObject);
            shown.RemoveAt(i);
        }
        for (int i = 0; i < n; i++)
        {
            Vector2 position = new(0, -y + (float)(scrollRow - start - i) * h);
            if (i == shown.Count) shown.Add(list.listItemPool.GetPooledItem(content, position).GetComponent<ListItem>());
            var row = filtered[start + i - events.First];
            var item = shown[i];
            if (item.sourceLevelEvent != row)
            {
                item.SetEvent(row);
                string tag = row.GetString("tag") ?? row.GetString("eventTag");
                TagText(item).text = string.IsNullOrEmpty(tag) ? PropertyControl_EventsList.stringItemNoTag : tag;
            }
            item.rt.anchoredPosition = position;
            item.SetSelectedState(LogicalSelection.Contains(selection, row.floor));
        }
    }

    internal void ListStep(PropertyControl_EventsList list, int delta)
    {
        if (events.Total == 0) return;
        if (delta != 0)
            selectedRow = selectedRow < 0 ? 0 : (selectedRow + events.Total + delta) % events.Total;
        if ((uint)selectedRow >= events.Total) return;
        float h = list.listItemPool.itemPrefab.GetComponent<RectTransform>().rect.height;
        double max = Math.Max(0, events.Total - list.viewportRect.rect.height / h);
        scrollRow = Math.Min(selectedRow, max);
        lastY = max == 0 ? 0 : (float)(scrollRow / max *
            Math.Max(0, Math.Min(events.Total, ScrollLimit) * h - list.viewportRect.rect.height));
        list.contentRT.anchoredPosition = new Vector2(0, lastY);
        list.RefreshItemsList(true);
        if (delta == 0) return;
        if (events.Bind(Document, search, selectedRow, 1)) Filtered(list).Clear();
        JumpRow(events.Rows[selectedRow - events.First]);
    }

    private void JumpRow(EditorRow row)
    {
        var next = LogicalSelection.Range(row.Floor, row.Floor);
        next.Tab = row.Type;
        next.EventKey = row.Key;
        next.TabIndex = Math.Max(0, IndexOf(row));
        ChangeSelection(next, true);
    }

    internal void Item(ListItem item)
    {
        if (item is ListItem_Event)
        {
            int i = Filtered(Editor.propertyControlEventsList).IndexOf(item.sourceLevelEvent);
            if ((uint)i >= events.Bound) return;
            selectedRow = events.First + i;
            JumpRow(events.Rows[i]);
        }
        else if (item.sourceLevelEvent != null)
            Select(Math.Clamp(item.sourceLevelEvent.floor, 0, Document.Count - 1), false, true);
    }

    internal int[] SearchComments(string text)
    {
        var page = new EditorRow[EventPage.Capacity];
        string term = "comment:" + text;
        int total = Document.Search(term, 0, page);
        var result = new int[total];
        for (int i = 0; i < total; i += page.Length)
        {
            if (i > 0) Document.Search(term, i, page);
            for (int j = 0; j < page.Length && i + j < total; j++) result[i + j] = page[j].Floor;
        }
        return result;
    }

    internal void Comment(FindCommentPanel panel, int direction)
    {
        string query = "comment:" + panel.findValue.control.text;
        if (commentQuery != query || direction == 0) commentIndex = 0;
        else commentIndex = Math.Clamp(commentIndex + direction, 0, Math.Max(0, comments.Total - 1));
        commentQuery = query;
        comments.Bind(Document, query, commentIndex, 1);
        commentIndex = Math.Min(commentIndex, Math.Max(0, comments.Total - 1));
        panel.matchText.text = comments.Total == 0 ? RDString.Get("editor.findComment.noMatches") :
            RDString.Get("editor.findComment.matches", new Dictionary<string, object>
                { { "current", commentIndex + 1 }, { "total", comments.Total } });
        Select(comments.Total == 0 ? 0 : comments.Rows[commentIndex - comments.First].Floor, false, true);
    }
}
