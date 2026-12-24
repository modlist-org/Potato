using System;
using System.Collections.Generic;

namespace Potato;

internal static class LogicalSelection
{
    internal static EditorSelection Empty => new() { Anchor = -1, Focus = -1, Runs = Array.Empty<EditSpan>() };

    internal static EditorSelection Range(int anchor, int focus)
    {
        if (anchor < 0 || focus < 0) return Empty;
        // EditorEdit already represents a contiguous range by its two endpoints.
        return new EditorSelection { Anchor = anchor, Focus = focus, Count = Math.Abs(anchor - focus) + 1 };
    }

    internal static bool Contains(in EditorSelection s, int id)
    {
        if (id < 0 || s.Count == 0) return false;
        if (s.Bits != null) return id / 64 < s.Bits.Length && (s.Bits[id / 64] & (1UL << (id & 63))) != 0;
        if (s.Runs == null) return (uint)(id - Math.Min(s.Anchor, s.Focus)) < s.Count;
        int lo = 0, hi = s.Runs.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            var span = s.Runs[mid];
            if (id < span.First) hi = mid;
            else if (id >= span.End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    // Multi-target event paste skips floor zero, including disjoint box selections.
    internal static EditorSelection PasteTargets(EditorSelection s)
    {
        if (s.Count <= 1 || !Contains(s, 0)) return s;
        int first = 1;
        while (!Contains(s, first)) first++;
        if (s.Bits != null)
        {
            s.Bits = (ulong[])s.Bits.Clone();
            s.Bits[0] &= ~1UL;
        }
        else if (s.Runs != null)
        {
            var runs = new List<EditSpan>(s.Runs);
            if (runs[0].End == 1) runs.RemoveAt(0);
            else runs[0] = new EditSpan { First = 1, End = runs[0].End };
            s.Runs = runs;
        }
        if (s.Anchor == 0) s.Anchor = first;
        else s.Focus = first;
        s.Count--;
        return s;
    }

    internal static IEnumerable<EditSpan> Reverse(EditorSelection s)
    {
        if (s.Bits == null)
        {
            if (s.Runs == null && s.Count != 0)
            {
                yield return new EditSpan { First = Math.Min(s.Anchor, s.Focus), End = Math.Max(s.Anchor, s.Focus) + 1 };
                yield break;
            }
            if (s.Count == 0) yield break;
            for (int i = s.Runs.Count - 1; i >= 0; i--) yield return s.Runs[i];
            yield break;
        }
        for (int i = Math.Max(s.Anchor, s.Focus); i >= 0;)
        {
            if (s.Bits[i / 64] == 0) { i = (i & ~63) - 1; continue; }
            if (!Contains(s, i)) { i--; continue; }
            int end = i + 1;
            while (Contains(s, --i)) { }
            yield return new EditSpan { First = i + 1, End = end };
        }
    }

    // The exact BVH iterator yields monotonically increasing IDs, including across frame boundaries.
    internal sealed class Builder(int length)
    {
        private readonly List<EditSpan> spans = new();
        private EditorSelection result = Empty;

        internal void Add(int id)
        {
            if (id <= result.Focus || id >= length) throw new ArgumentOutOfRangeException(nameof(id));
            if (result.Count++ == 0) result.Anchor = id;
            if (result.Bits == null)
            {
                if (spans.Count > 0 && result.Focus + 1 == id)
                    spans[spans.Count - 1] = new EditSpan { First = spans[spans.Count - 1].First, End = id + 1 };
                else if (spans.Count < 4096)
                    spans.Add(new EditSpan { First = id, End = id + 1 });
                else
                {
                    result.Bits = new ulong[(length + 4095L) / 4096 * 64];
                    foreach (var span in spans)
                    {
                        int i = span.First;
                        while (i < span.End && (i & 63) != 0) Set(i++);
                        for (; i <= span.End - 64; i += 64) result.Bits[i / 64] = ulong.MaxValue;
                        while (i < span.End) Set(i++);
                    }
                }
            }
            if (result.Bits != null) Set(id);
            result.Focus = id;
        }

        private void Set(int id) => result.Bits[id / 64] |= 1UL << (id & 63);

        internal EditorSelection Finish()
        {
            result.Runs = result.Bits == null ? spans.ToArray() : null;
            return result;
        }
    }
}

internal sealed partial class EditorDocument
{
    // Endpoint-only navigation retains no pages or arrays. Preserve selection undo and redo
    // without entering the compiler, suspending the view or accounting the same pages again.
    internal void RecordSelection(in EditorSelection before, in EditorSelection after)
    {
        CheckRevision(Revision);
        if (after.Count < 1 || (uint)after.Anchor >= Count || (uint)after.Focus >= Count ||
            after.Count != Math.Abs(after.Focus - after.Anchor) + 1 ||
            before.Runs != null || after.Runs != null || before.Bits != null || after.Bits != null ||
            before.DecorationKeys != null || after.DecorationKeys != null)
            throw new ArgumentException("Expected a contiguous floor selection");
        // After a full rewind, leave every redo available. There is no undo slot to recycle.
        if (redo.Count >= 100)
        {
            Revision++;
            return;
        }
        Record record;
        if (undo.Count + redo.Count >= 100)
        {
            record = undo[0];
            undo.RemoveAt(0);
            record.Retained.Clear();
        }
        else record = new Record();
        record.Before = record.After = current;
        record.OldSelection = before;
        record.NewSelection = after;
        record.First = int.MaxValue;
        record.End = 0;
        record.Mask = Dirty.None;
        undo.Add(record);
        Revision++;
    }
}

internal sealed class EditorPins(IEditorSession session) : IDisposable
{
    private readonly int[] ids = new int[16];
    private scrFloor[] active = new scrFloor[16], pending = new scrFloor[16];
    private int count;

    private void Add(int id, int length, ref int n)
    {
        if ((uint)id >= length) return;
        for (int i = 0; i < n; i++) if (ids[i] == id) return;
        ids[n++] = id;
    }

    internal void Set(in EditorSelection s, int length, int previous)
    {
        int n = 0;
        Add(0, length, ref n);
        Add(1, length, ref n);
        Add(length - 1, length, ref n);
        Add(s.Anchor, length, ref n);
        if (s.Focus >= 0)
            for (int i = -2; i <= 2; i++) Add(s.Focus + i, length, ref n);
        if (previous >= 0)
            for (int i = -1; i <= 1; i++) Add(previous + i, length, ref n);
        int acquired = 0, reused = 0;
        try
        {
            var slots = session.Editor.floors;
            for (int i = 0; i < n; i++)
                if (ReferenceEquals(slots[ids[i]], null)) { session.Window(ids, n); break; }
            for (; acquired < n; acquired++)
            {
                int id = ids[acquired];
                int i = 0;
                while (i < count && !ReferenceEquals(active[i], slots[id])) i++;
                if (i == count)
                    pending[acquired] = session.Pin(id) ?? throw new InvalidOperationException("Editor proxy unavailable");
                else
                {
                    reused |= 1 << i;
                    pending[acquired] = active[i];
                }
            }
        }
        catch
        {
            while (acquired > 0)
                if (Array.IndexOf(active, pending[--acquired], 0, count) < 0) session.Release(pending[acquired]);
            throw;
        }
        for (int i = 0; i < count; i++)
            if ((reused & 1 << i) == 0) session.Release(active[i]);
        (active, pending) = (pending, active);
        count = n;
    }

    public void Dispose()
    {
        while (count > 0)
        {
            session.Release(active[--count]);
            active[count] = null;
        }
    }
}
