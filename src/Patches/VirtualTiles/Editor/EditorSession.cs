using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using UnityEngine.SceneManagement;
using Runtime = Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class EditorSession : IEditorSession, IDisposable
{
    internal static EditorSession Current { get; private set; }
    private static EditorSession opening;
    private static long epoch;
    private static readonly IEditorLoader loader = new EditorLoader();
    private static readonly AccessTools.FieldRef<scnEditor, scrFloor> last =
        AccessTools.FieldRefAccess<scnEditor, scrFloor>("lastSelectedFloor");
    private static readonly AccessTools.FieldRef<scnEditor, bool> dirty =
        AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges");
    private static readonly Action<scnEditor> filename = EditorMethod("RefreshFilenameText");
    private static readonly Action<scnEditor> clearOffsets = EditorMethod("ClearAllFloorOffsets");
    private static readonly Action<scnEditor> quit = EditorMethod("DoQuitAction");
    private static Action<scnEditor> EditorMethod(string name) =>
        AccessTools.MethodDelegate<Action<scnEditor>>(AccessTools.DeclaredMethod(typeof(scnEditor), name));

    internal static bool Opening => waiting != null || opening != null || collecting;
    internal static bool Busy => waiting != null || opening != null || Current != null || download != null;
    internal bool CanDraw => Stage is EditorStage.Editing or EditorStage.Opening || Stage == EditorStage.Saving && !recoverySave;
    public long Epoch { get; } = ++epoch;
    public EditorStage Stage { get; private set; }
    public scnEditor Editor { get; }
    public IEditorDocument Document { get; private set; }
    internal IEditorView View { get; private set; }
    private readonly scnGame game;
    private readonly scrLevelMaker maker;
    private readonly Scene scene;
    private readonly CancellationTokenSource lifetime = new();
    private VirtualFloorProxyPool pool;
    private Binding baseline;
    private Action afterCommit, failedCommit;
    private bool clearRedo = true, dataChanged;
    private EditorSelection? beforeScope;
    private long commits;
    private IEditorEdit submitting;

    private EditorSession(scnEditor editor)
    {
        Editor = editor;
        game = editor.customLevel;
        maker = ADOBase.lm;
        scene = editor.gameObject.scene;
        SceneManager.sceneUnloaded += Unload;
    }

    public bool Owns(scnEditor editor) => ReferenceEquals(Editor, editor) && ReferenceEquals(editor.customLevel, game)
        && Stage != EditorStage.Closing && ReferenceEquals(game.levelData, Document?.Facade);

    internal static bool OwnsFacade(LevelData value) => value != null &&
        (ReferenceEquals(Current?.Document?.Facade, value) || ReferenceEquals(opening?.Document?.Facade, value));

    public scrFloor Pin(int id) => pool.PinUi(id);
    public void Release(scrFloor floor) => pool.ReleaseUi(floor);
    public void Window(int[] ids, int count)
    {
        if (count > VirtualFloorProxyPool.UiLimit) throw new InvalidOperationException("Editor window exceeds 32 floors");
        pool.Window(ids, count);
    }

    private void Unload(Scene unloaded)
    {
        if (unloaded == scene) Dispose();
    }

    internal static void Destroy(scnGame owner)
    {
        if (waiting != null && ReferenceEquals(waiting.Editor.customLevel, owner)) waiting = null;
        if (download != null && ReferenceEquals(downloader.customLevel, owner))
        {
            download.Cancel();
            download = null;
            downloader = null;
        }
        try { if (ReferenceEquals(opening?.game, owner)) opening?.Dispose(); }
        finally { if (ReferenceEquals(Current?.game, owner)) Current?.Dispose(); }
    }

    public void Dispose()
    {
        if (Stage == EditorStage.Closing) return;
        Stage = EditorStage.Closing;
        SceneManager.sceneUnloaded -= Unload;
        lifetime.Cancel();
        afterCommit = null;
        failedCommit = null;
        if (opening == this) opening = null;
        if (Current == this) Current = null;
        try
        {
            FinishWrite();
            FinishBackup();
            if (extracting != null && !extracting.IsCompleted)
                try { extracting.GetAwaiter().GetResult(); } catch (Exception ex) { Main.Warn(ex.Message); }
            if (extracted != null) DeleteTemp(extracted);
            if (Runtime.Borrower == this && Runtime.HasAttempt) Runtime.StopAttempt();
        }
        finally
        {
            try { View?.Dispose(); }
            finally
            {
                if (Runtime.Borrower == this)
                {
                    Runtime.Park();
                    baseline?.RestoreOwned(this);
                }
                try { pool?.Clear(); }
                finally
                {
                    try { Document?.Dispose(); }
                    finally
                    {
                        submitting?.Dispose();
                        lifetime.Dispose();
                    }
                }
            }
        }
    }

    private static void Report(scnEditor editor, Exception error)
    {
        if (error is OperationCanceledException) return;
        Main.Error(Runtime.Reason = "Virtual Tiles: " + error.GetBaseException().Message);
        try { if (editor && editor.filenameText) editor.ShowNotificationPopup(Runtime.Reason); }
        catch (Exception ex) { Main.Warn(ex.Message); }
    }

    // Unity does not propagate exceptions from nested IEnumerator objects to their parent.
    private static IEnumerator Run(IEnumerator job, Action<Exception> fail, bool hold = false)
    {
        var stack = new Stack<IEnumerator>();
        stack.Push(job);
        Exception failure = null;
        try
        {
            while (stack.Count != 0)
            {
                object value;
                bool held = hold && HoldCollections();
                try
                {
                    var top = stack.Peek();
                    if (!top.MoveNext())
                    {
                        (stack.Pop() as IDisposable)?.Dispose();
                        continue;
                    }
                    value = top.Current;
                }
                catch (Exception ex) { failure = ex; break; }
                finally { if (held) ReleaseCollections(); }
                if (value is IEnumerator child) stack.Push(child);
                else yield return value;
            }
        }
        finally
        {
            while (stack.Count != 0) (stack.Pop() as IDisposable)?.Dispose();
        }
        if (failure != null) fail(failure);
    }

    private EditorClock Clock(bool play)
    {
        var clock = new EditorClock
        {
            GameWorld = play, CustomTileSize = ADOBase.controller.customFloorDimensions.x * 2f,
            CountdownSpeed = ADOBase.conductor.countdownSpeedMultiplier
        };
        clock.Apply(Document.Facade, play ? Editor.playbackSpeed : 1f);
        return clock;
    }

    private void Configure()
    {
        var level = Document.Facade;
        Document.Store.AnimateSpeed = Persistence.animateSpeedChange;
        maker.leveldata = "";
        maker.isOldLevel = false;
        maker.lm2.BigTiles = level.tileShape == TileShape.Long;
        ADOBase.controller.tileShape = level.tileShape;
        ADOBase.conductor.SetupConductorWithLevelData(level);
        ADOBase.conductor.countdownTicks = level.countdownTicks;
    }

    private void UpdateDirty()
    {
        dirty(Editor) = Document.SavedStateId != Document.StateId;
        if (Editor.filenameText) filename(Editor);
    }

    private void Publish(EditImpact change, EditorSelection selection, bool restore = false)
    {
        UpdateDirty();
        if (restore || change.Mask != Dirty.None || Stage == EditorStage.Returning)
        {
            Runtime.Rebind();
            Configure();
            pool.RefreshAll();
            // This reads the song, sounds, video and images again. Stock does so only for a changed file.
            if ((change.Mask & Dirty.Assets) != 0 && change.Files) game.ReloadAssets(true, false);
            if ((change.Mask & Dirty.Decorations) != 0 || change.NewCount != change.OldCount) Editor.UpdateDecorationObjects();
            else if (Stage == EditorStage.Returning || (change.Mask & (Dirty.Position | Dirty.Path)) != 0)
                game.decManager.FinishUpdateDecorations();
        }
        View.Publish(change, selection);
    }

    private void Flush(Action next, Action rejected = null, bool waitForRebuild = false)
    {
        if (waitForRebuild && Stage == EditorStage.Rebuilding && afterCommit == null)
        {
            afterCommit = next;
            failedCommit = rejected;
            return;
        }
        if (Stage != EditorStage.Editing) { rejected?.Invoke(); return; }
        long before = commits;
        try
        {
            bool clean = View.FlushInputs();
            if (Stage == EditorStage.Rebuilding) { afterCommit = next; failedCommit = rejected; }
            else if (Stage == EditorStage.Editing && (clean || commits != before)) next?.Invoke();
            else rejected?.Invoke();
        }
        catch (Exception ex) { Report(Editor, ex); rejected?.Invoke(); }
    }

    public void Submit(IEditorEdit edit)
    {
        if (edit == null) return;
        if (Stage != EditorStage.Editing) { edit.Dispose(); return; }
        beforeScope = null;
        Stage = EditorStage.Rebuilding;
        submitting = edit;
        Editor.StartCoroutine(Run(Commit(edit), ex =>
        {
            submitting = null;
            afterCommit = null;
            if (Stage != EditorStage.Closing) Stage = EditorStage.Recovery;
            Report(Editor, ex);
            var reject = failedCommit;
            failedCommit = null;
            reject?.Invoke();
        }));
    }

    private IEnumerator Commit(IEditorEdit edit)
    {
        using (edit)
        {
            var original = View.Capture();
            var selection = original;
            EditImpact? change = null;
            Exception failure = null;
            View.Suspend();
            yield return Document.Commit(edit, Clock(false), lifetime.Token,
                (impact, result) => { change = impact; selection = result; }, ex => failure = ex);
            if (Stage == EditorStage.Closing) yield break;
            if (Stage == EditorStage.Recovery || !change.HasValue || failure != null)
            {
                if (Stage == EditorStage.Recovery || failure is AggregateException)
                {
                    Stage = EditorStage.Recovery;
                    UpdateDirty();
                }
                else
                {
                    Publish(default, original, restore: true);
                    Stage = EditorStage.Editing;
                }
                afterCommit = null;
                submitting = null;
                if (!change.HasValue || failure != null)
                    Report(Editor, failure ?? new InvalidOperationException("Edit was not published"));
                var reject = failedCommit;
                failedCommit = null;
                reject?.Invoke();
                yield break;
            }
            Publish(change.Value, selection);
            commits++;
            Stage = EditorStage.Editing;
        }
        var resume = afterCommit;
        var rejectPending = failedCommit;
        submitting = null;
        afterCommit = failedCommit = null;
        // Drain edits made during the rebuild before resuming a pending save or play.
        Flush(resume, rejectPending);
    }
}
