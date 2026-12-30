using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using E = ADOFAI.LevelEventType;

namespace Potato;

// The first Play of a chart compiles its events and classifies its decorations. A worker does that on tables of its own while
// the editor is idle. Rows never change once a state has them. Play compares the result like that of an earlier play.
internal sealed partial class EditorDocument
{
    private sealed class PlayAhead
    {
        internal long State;
        internal EditorClock Clock;
        internal E Filter;
        internal readonly VirtualFloorStore Floors = new();
        internal DecoStore.Ahead Rows;
        internal readonly CancellationTokenSource Stop = new();
        internal Task Work;
    }

    private PlayAhead ahead;

    // Each state is prepared once, also when its result was of no use.
    internal long AheadState { get; private set; } = -1;

    internal void PrepareAhead(scnGame game, EditorClock clock, E filter)
    {
        StopAhead();
        if (busy || playing || !projected || current == null) return;
        AheadState = StateId;
        // SaveProgram keeps no smaller program. A repetition can turn few rows into many commands.
        int rows = 0;
        foreach (var page in current.Pages) rows += page.Rows.Count;
        if (rows < 1024 || Count <= 1 || Count > 250000 || !RowsAreStock()) return;
        var state = current;
        var next = new PlayAhead { State = StateId, Clock = clock, Filter = filter, Rows = DecoStore.Ahead.Begin(game, InGame(state)) };
        next.Floors.SetHitboxTags(game.decManager.hitboxEventTagDecorations.Keys.ToArray());
        next.Floors.SetDefaults(Facade);
        var token = next.Stop.Token;
        bool lend = Lends;
        var copier = EventData.Copier();
        next.Work = Task.Run(() =>
        {
            Prepare(next.Floors, state, state, 0, true, lend, copier, All);
            next.Floors.CompileEditor(0, clock, token);
            next.Floors.CompilePlay();
            token.ThrowIfCancellationRequested();
            next.Floors.SaveProgram(state.Id, clock, filter);
            next.Rows?.Classify(next.Floors, token);
        }, token);
        ahead = next;
    }

    private bool Preparing(in EditorClock clock)
    {
        if (ahead == null) return false;
        if (ahead.State == StateId && ahead.Filter == PlayFilter && ahead.Clock.Equals(clock)) return !ahead.Work.IsCompleted;
        StopAhead();
        return false;
    }

    // Every frame, and at Play, which takes what the worker is done with.
    internal void TakeAhead(bool now = false)
    {
        if (ahead is not { } done) return;
        if (done.State != StateId) { StopAhead(); return; }
        // Its rows exist once the worker has read them. Before that, this thread would wait for each.
        if (!done.Work.IsCompleted) return;
        if (!now && done.Rows is { Ready: false } rows)
        {
            rows.Compare(2);
            return;
        }
        ahead = null;
        // Play finds the error itself, if it is one.
        if (done.Work.IsFaulted) Main.Log($"Play was not prepared: {done.Work.Exception.GetBaseException().Message}");
        else if (!done.Work.IsCanceled)
        {
            Store.TakeProgram(done.Floors);
            done.Rows?.Keep();
        }
        done.Floors.Dispose();
        done.Stop.Dispose();
    }

    private void StopAhead()
    {
        if (ahead is not { } old) return;
        ahead = null;
        old.Stop.Cancel();
        // Reading the error keeps it from being reported as unseen.
        old.Work.ContinueWith(static (task, work) =>
        {
            _ = task.Exception;
            ((PlayAhead)work).Floors.Dispose();
            ((PlayAhead)work).Stop.Dispose();
        }, old);
    }
}
