using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class EditorDocument
{
    private sealed class Record
    {
        internal State Before, After;
        internal EditorSelection OldSelection, NewSelection;
        internal Dirty Mask;
        internal int First, End;
        internal readonly Dictionary<object, long> Retained = new();

        internal void Account(State a, State b, EditorSelection selection)
        {
            if (selection.Bits != null) Retained[selection.Bits] = selection.Bits.LongLength * 8;
            if (selection.Runs != null) Retained[selection.Runs] = selection.Runs.Count * 8L;
            if (selection.DecorationKeys != null) Retained[selection.DecorationKeys] = selection.DecorationKeys.LongLength * 8;
            if (a == b) return;
            Retained[a] = 128L + a.Pages.Count * 16L;
            if (a.Settings != b.Settings) Retained[a.Settings] = a.SettingsRaw.Length * 3L + 16384;
            if (a.Decorations != b.Decorations)
            {
                Retained[a.Decorations] = a.Decorations.Count * 96L;
                var existing = new HashSet<byte[]>();
                foreach (var row in b.Decorations) existing.Add(row.Raw);
                foreach (var row in a.Decorations)
                    if (!existing.Contains(row.Raw)) Retained[row.Raw] = PayloadSize(row);
            }
            var shared = new HashSet<Page>(a.Pages);
            var payloads = new HashSet<byte[]>();
            foreach (var page in b.Pages)
                if (!shared.Contains(page))
                    foreach (var row in page.Rows)
                        if (row.Raw != null) payloads.Add(row.Raw);
            shared.Clear();
            shared.UnionWith(b.Pages);
            foreach (var page in a.Pages)
            {
                if (shared.Contains(page)) continue;
                Retained[page] = page.Bytes;
                foreach (var row in page.Rows)
                    if (row.Raw != null && !payloads.Contains(row.Raw)) Retained[row.Raw] = PayloadSize(row);
            }
        }
    }

    private static long PayloadSize(Item row) => row.Raw == null ? 0 :
        row.Raw.Length * 3L + 512L + row.Value.GetData().Count * 96L;

    private readonly List<Record> undo = new(), redo = new();
    private long nextState;
    private bool playing, projected, busy;
    private EditorClock lastClock;
    private Task running;
    internal E PlayFilter;

    internal static void Returned(ref EditImpact impact, long revision)
    {
        if (impact.Revision == revision && impact.OldCount == impact.NewCount)
            impact.Mask &= ~(Dirty.Assets | Dirty.Decorations);
    }

    private void CheckRevision(long revision, bool save = false)
    {
        if (current == null) throw new ObjectDisposedException(nameof(EditorDocument));
        if (revision != Revision || busy || playing && !save) throw new InvalidOperationException("Stale or busy editor document");
    }

    public IEditorEdit Begin(long revision, in EditorSelection before, bool clearRedo)
    {
        CheckRevision(revision);
        return new Edit(this, before, clearRedo);
    }

    public IEditorEdit History(bool redo)
    {
        CheckRevision(Revision);
        var stack = redo ? this.redo : undo;
        if (stack.Count == 0) return null;
        var r = stack[stack.Count - 1];
        return new Edit(this, redo ? r.OldSelection : r.NewSelection, false)
        {
            History = r, Redo = redo, Work = redo ? r.After : r.Before,
            After = redo ? r.NewSelection : r.OldSelection, First = r.First, End = r.End, Mask = r.Mask
        };
    }

    private int Retain(Record next, bool keepRedo)
    {
        var seen = new HashSet<object>();
        long bytes = 0;
        void Add(Record record)
        {
            foreach (var pair in record.Retained)
                if (seen.Add(pair.Key)) bytes += pair.Value;
        }
        Add(next);
        if (bytes > Budget) throw new InvalidOperationException("Command exceeds 64 MiB history budget");
        if (keepRedo) foreach (var r in redo) Add(r);
        if (keepRedo && (redo.Count >= 100 || bytes > Budget)) throw new InvalidOperationException("History budget exhausted");
        int count = keepRedo ? redo.Count : 0;
        for (int i = undo.Count - 1; i >= 0; i--)
        {
            Add(undo[i]);
            if (bytes > Budget || ++count >= 100) return i + 1;
        }
        return 0;
    }

    private void BindRows(State s, int start, bool play)
    {
        Store.BeginRows(start, play);
        // Another mod's decoder may write to what it is given.
        bool lend = play && RenderGuard.Exclusive(HarmonyLib.AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "Decode"));
        for (int i = s.Locate(start); i < s.Pages.Count; i++)
        {
            var p = s.Pages[i];
            int first = s.First[i], local = Math.Max(0, start - first);
            for (int j = local; j < p.Length; j += 64)
            {
                int word = j >> 6, shift = j & 63;
                ulong bits = p.Bits[word] >> shift;
                if (shift != 0 && word + 1 < p.Bits.Length) bits |= p.Bits[word + 1] << (64 - shift);
                if (bits != 0) Store.EditorBits(first + j, bits);
            }
            foreach (var row in p.Rows)
            {
                if (row.Floor < local || row.Outline is { info: { isActive: false } }) continue;
                int floor = first + row.Floor;
                bool borrowed = play && row.Type is not (E.Twirl or E.PositionTrack);
                Store.EditorAction(floor, borrowed ? PlayCopy(row, floor, lend) :
                    row.Outline?.floor == floor ? row.Outline : row.Value);
            }
        }
    }

    // The decoration scheduler and preflight only read a move, and no native effect ever receives one.
    private static LevelEvent PlayCopy(Item row, int floor, bool lend) =>
        lend && row.Type == E.MoveDecorations && row.Value.floor == floor ? row.Value : row.Copy(floor);

    private void Prepare(State s, int start, bool play, Dirty mask)
    {
        Store.ResizeEditor(s.Count);
        Store.LegacyPath = s.LegacyPath;
        if ((mask & Dirty.Path) != 0)
        {
            for (int i = s.Locate(start); i < s.Pages.Count; i++)
            {
                var p = s.Pages[i];
                if (s.Count == current.Count && i < current.Pages.Count && p == current.Pages[i] &&
                    current.First[i] == s.First[i] && s != current) continue;
                int skip = i == 0 ? 1 : 0;
                Array.Copy(p.Angles, skip, Store.Angles, s.First[i] + skip - 1, p.Length - skip);
            }
        }
        if ((mask & Dirty.Program) != 0) BindRows(s, start, play);
        if (start == 0) Store.SetDefaults(Facade);
    }

    private Task Compute(int start, EditorClock clock, CancellationToken token)
    {
        if (Store.Count - start <= 8192)
        {
            Store.CompileEditor(start, clock, token);
            return Task.CompletedTask;
        }
        return Task.Run(() => Store.CompileEditor(start, clock, token), token);
    }

    private Exception Finish(Exception error)
    {
        busy = false;
        if (error == null) return null;
        try
        {
            PublishFacade(current, true, true, true);
            if (projected)
            {
                Prepare(current, 0, playing, All);
                Store.CompileEditor(0, lastClock, default);
                if (playing) Store.CompilePlay();
            }
        }
        catch (Exception recovery) { return new AggregateException(error, recovery); }
        return error;
    }

    public IEnumerator Commit(IEditorEdit edit, EditorClock clock, CancellationToken token,
        Action<EditImpact, EditorSelection> publish, Action<Exception> fail)
    {
        var cmd = edit as Edit;
        Record record = null;
        int discard = 0;
        bool keepRedo = false;
        var impact = new EditImpact();
        bool started = false;
        Exception error = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (cmd == null || cmd.Owner != this || cmd.Submitted) throw new ArgumentException("Invalid editor edit");
            CheckRevision(cmd.Revision);
            cmd.Submitted = true;
            cmd.Seal();
            var work = cmd.Work;
            bool changed = current != work;
            if (cmd.History == null && (changed || !cmd.Before.Equals(cmd.After)))
            {
                if (changed) work.Id = checked(++nextState);
                record = new Record { Before = current, After = work, OldSelection = cmd.Before,
                    NewSelection = cmd.After, First = cmd.First, End = cmd.End, Mask = cmd.Mask };
                record.Account(current, work, cmd.Before);
                record.Account(work, current, cmd.After);
                keepRedo = !changed && !cmd.ClearRedo;
                discard = Retain(record, keepRedo);
            }
            int first = changed ? Math.Min(cmd.First, work.Count - 1) : 0;
            Dirty mask = cmd.Mask;
            if (!projected || !clock.Equals(lastClock)) { first = 0; mask = All; }
            bool compute = (mask & (Dirty.Path | Dirty.Position | Dirty.Timing | Dirty.Style)) != 0;
            if ((mask & Dirty.Path) != 0 && first != 0)
            {
                bool length = work.Count != Count;
                first = Math.Min(current.DependencyStart(first, length), work.DependencyStart(first, length));
            }
            int start = first / Block * Block;
            impact = new EditImpact { First = compute ? start : first, End = compute ? work.Count : Math.Min(work.Count, cmd.End),
                OldCount = Count, NewCount = work.Count, Mask = mask };
            started = busy = true;
            running = Task.CompletedTask;
            if (work.Settings != current.Settings)
            {
                PublishFacade(work, false, false, true);
                clock.Apply(Facade);
            }
            if (compute || (mask & Dirty.Program) != 0)
            {
                Prepare(work, start, false, mask);
                if (compute) running = Compute(start, clock, token);
                else if ((mask & Dirty.Icons) != 0) Store.RefreshIcons(first, impact.End);
            }
        }
        catch (Exception ex) { error = ex; }
        if (error == null)
        {
            while (!running.IsCompleted) yield return null;
            try
            {
                running.GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if ((cmd.Mask & Dirty.Assets) != 0)
                    PublishFacade(cmd.Work, true, (cmd.Mask & Dirty.Decorations) != 0, false);
                if (cmd.History != null)
                {
                    var source = cmd.Redo ? redo : undo;
                    (cmd.Redo ? undo : redo).Add(cmd.History);
                    source.RemoveAt(source.Count - 1);
                }
                else if (record != null)
                {
                    undo.Add(record);
                    if (!keepRedo) redo.Clear();
                    if (discard > 0) undo.RemoveRange(0, discard);
                }
                if (cmd.Clip != null) clipboard = cmd.Clip;
                nextKey = cmd.NextKey;
                current = cmd.Work;
                if (cmd.History != null || record != null) Revision++;
                impact.Revision = Revision;
                lastClock = clock; projected = true;
            }
            catch (Exception ex) { error = ex; }
        }
        if (started) error = Finish(error);
        if (error != null) fail(error); else publish(impact, cmd.After);
    }

    public IEnumerator Project(bool play, EditorClock clock, CancellationToken token,
        Action<EditImpact> publish, Action<Exception> fail)
    {
        Exception error = null;
        bool started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (busy || current == null) throw new InvalidOperationException("Editor unavailable");
            if (play && Count <= 1) throw new InvalidOperationException("Empty path");
            started = busy = true;
            Prepare(current, 0, play, All);
            running = Compute(0, clock, token);
        }
        catch (Exception ex) { error = ex; }
        if (error == null)
        {
            while (!running.IsCompleted) yield return null;
            try
            {
                running.GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (play && !Store.RestoreProgram(Revision, clock, PlayFilter))
                {
                    Store.CompilePlay();
                    Store.SaveProgram(Revision, clock, PlayFilter);
                }
                token.ThrowIfCancellationRequested();
                projected = true; playing = play; lastClock = clock;
            }
            catch (Exception ex) { error = ex; }
        }
        if (started) error = Finish(error);
        if (error != null) fail(error);
        else publish(new EditImpact { Revision = Revision, OldCount = Count, NewCount = Count, End = Count, Mask = All });
    }

    public void ReadEditor(int floor, E filter, out EditorVisual visual) => Store.ReadEditor(floor, filter, out visual);
    public void LeafBounds(int first, int end, out Bounds box) => Store.EditorBounds(first, end, out box);

    public void Dispose()
    {
        if (running != null && !running.IsCompleted)
        {
            try { running.GetAwaiter().GetResult(); }
            catch (Exception) when (running.IsCanceled || running.IsFaulted) { }
        }
        Store?.Dispose();
        current = null; clipboard = null; Facade = null;
        extensions = null; undo.Clear(); redo.Clear();
    }
}
