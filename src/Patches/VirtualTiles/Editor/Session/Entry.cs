using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;
using Runtime = Potato.VirtualTileRuntime;
using Object = UnityEngine.Object;

namespace Potato;

internal sealed partial class EditorSession
{
    internal static bool GateReady;
    private static bool approved;
    private static bool urlApproved, openingUrl;
    private static Request active;
    private static Request waiting;
    private Task<string> extracting;
    private string extracted;
    private static readonly AccessTools.FieldRef<scnEditor, bool> popup =
        AccessTools.FieldRefAccess<scnEditor, bool>("showingPopup");
    private static readonly AccessTools.FieldRef<scnEditor, Dictionary<string, string>> imageErrors =
        AccessTools.FieldRefAccess<scnEditor, Dictionary<string, string>>("errorImageResult");
    private static readonly AccessTools.FieldRef<scnEditor, bool> unauthorized =
        AccessTools.FieldRefAccess<scnEditor, bool>("isUnauthorizedAccess");
    private static readonly Action<scnEditor> imageResult = EditorMethod("ShowImageLoadResult");
    private static readonly AccessTools.FieldRef<scnEditor, List<GameObject>> connectors =
        AccessTools.FieldRefAccess<scnEditor, List<GameObject>>("floorConnectorGOs");
    private static readonly AccessTools.FieldRef<scnEditor, int> lastCount =
        AccessTools.FieldRefAccess<scnEditor, int>("lastSelectedFloorsCount");
    private static readonly AccessTools.FieldRef<scrLevelMaker, List<GameObject>> holdObjects =
        AccessTools.FieldRefAccess<scrLevelMaker, List<GameObject>>("holdGOs");
    private sealed class Request
    {
        internal scnEditor Editor;
        internal IEnumerator Work;
        internal bool Approved;
        internal string Picked;
    }

    internal static void InstallGate(Harmony h, MethodInfo factory)
    {
        GateReady = false;
        h.Patch(factory, prefix: First(nameof(BeforeOpen)),
            postfix: new HarmonyMethod(typeof(EditorSession), nameof(CaptureOpen)) { priority = int.MaxValue },
            finalizer: new HarmonyMethod(typeof(EditorSession), nameof(AfterOpen)) { priority = int.MinValue });
        h.Patch(AccessTools.DeclaredMethod(typeof(scnEditor), "OpenLevelFromURL", new[] { typeof(System.Threading.CancellationToken) }),
            prefix: First(nameof(Url)));
        h.Patch(AccessTools.DeclaredMethod(typeof(scnEditor), "CancelDownload", Type.EmptyTypes), prefix: First(nameof(CancelDownload)));
    }

    private static bool BeforeOpen(scnEditor __instance, string __0, ref IEnumerator __result)
    {
        if (waiting == null && opening == null && (download == null || openingUrl) && (Current == null || Current.Stage == EditorStage.Editing) &&
            (GateReady || __0 != null && Current == null && !Runtime.Active && !Candidate(__0))) return true;
        __result = Empty();
        Report(__instance, new InvalidOperationException("Editor is busy or the open gate is unavailable"));
        return false;
    }

    private static IEnumerator Empty() { yield break; }

    private static void CaptureOpen(IEnumerator __result, out IEnumerator __state) => __state = __result;

    // Finalizers run after both ref and pass-through postfixes. Never advance a preloader on a virtual path.
    private static void AfterOpen(scnEditor __instance, string __0, bool __runOriginal, IEnumerator __state, ref IEnumerator __result)
    {
        if (!__runOriginal || __state == null) return;
        bool dialog = __0 == null;
        var work = dialog || Candidate(__0) ? __state : __result;
        if (work != null)
            __result = OpenLevelCoWait(work, new Request { Editor = __instance, Approved = approved || openingUrl && urlApproved },
                dialog ? __result : null);
    }

    internal static string PickedPath(string path)
    {
        if (active != null) active.Picked = path;
        return path;
    }

    private static IEnumerator OpenLevelCoWait(IEnumerator original, Request request, IEnumerator wrapped)
    {
        try
        {
            if (waiting != null || opening != null) yield break;
            waiting = request;
            for (;;)
            {
                var previous = active;
                active = request;
                bool more;
                try { more = original.MoveNext(); }
                finally { active = previous; }
                if (!more) break;
                yield return original.Current;
                // The stock picker yields once before consuming its result. Resume stock wrappers only for stock files.
                if (wrapped != null && !string.IsNullOrEmpty(request.Picked))
                {
                    if (!Candidate(VirtualTileModule.LocalPath(request.Picked, dialog: true))) original = wrapped;
                    wrapped = null;
                }
            }
            if (request.Work != null)
                while (request.Work.MoveNext()) yield return request.Work.Current;
        }
        finally
        {
            if (waiting == request) waiting = null;
            (request.Work as IDisposable)?.Dispose();
            (original as IDisposable)?.Dispose();
        }
    }

    private static void Popup(bool __0, scnEditor.PopupType __1)
    {
        if (__0 && __1 == scnEditor.PopupType.OpenURL) urlApproved = approved;
        else if (!__0 && download == null) urlApproved = false;
    }

    private static bool Confirm(scnEditor __instance, ref Action __0, bool __1)
    {
        var action = __0;
        var owner = Current;
        if (VirtualEditor.Owns(__instance) && Current.Stage == EditorStage.Editing)
        {
            bool proceed = false, immediate = true;
            Current.Flush(() =>
            {
                if (immediate) proceed = true;
                else __instance.CheckUnsavedChanges(action, __1);
            });
            immediate = false;
            if (!proceed) return false;
        }
        __0 = () =>
        {
            if (Current != owner) return;
            bool prior = approved;
            approved = true;
            try { action(); }
            finally { approved = prior; }
        };
        return true;
    }

    internal static bool Candidate(string path) =>
        Main.Settings.VirtualTileMode == VirtualTileMode.On && !string.IsNullOrEmpty(path) &&
        !ADOBase.isInternalLevel && !ADOBase.isBundleLevel;

    internal static bool Route(scnGame game, string path)
    {
        var editor = active?.Editor ?? scnEditor.instance;
        try
        {
            if (!Candidate(path)) { game.levelPath = path; return false; }
            if (opening != null || waiting != active || Current != null && Current.Stage != EditorStage.Editing) return true;
            path = VirtualTileModule.LocalPath(path);
            CheckSupport();
            if (ReferenceEquals(editor, null) || !ReferenceEquals(editor.customLevel, game))
                throw new InvalidOperationException("Editor changed while opening chart");
            var work = Run(ConfirmOpen(editor, path, approved || active?.Approved == true), ex => Report(editor, ex));
            if (active != null) active.Work = work;
            else editor.StartCoroutine(work);
        }
        catch (Exception ex) { Report(editor, ex); }
        return true;
    }

    private static IEnumerator ConfirmOpen(scnEditor editor, string path, bool confirmed)
    {
        var prior = Current;
        if (prior != null)
        {
            bool? flushed = null;
            long before = prior.Document.StateId;
            prior.Flush(() => flushed = true, () => flushed = false);
            while (!flushed.HasValue && Current == prior) yield return null;
            if (flushed != true || Current != prior) yield break;
            if (before != prior.Document.StateId) confirmed = false;
        }
        if (!confirmed && dirty(editor))
        {
            yield return null; // OpenLevel(string) closes its popup after starting the iterator.
            while (animating(editor)) yield return null;
            editor.CheckUnsavedChanges(() => confirmed = true);
            while (!confirmed && popup(editor)) yield return null;
            if (!confirmed || prior != Current) yield break;
        }
        yield return Open(editor, path, false);
    }

    private static void CheckSupport()
    {
        if (!VirtualTileModule.installed || !GateReady) throw new InvalidOperationException("Virtual editor patches unavailable");
    }

    // Opening a large chart mostly allocates objects that stay. Collecting while they pile up only rescans them.
    private static long collectAt;
    private static bool collecting;

    private static void DeferCollections()
    {
        if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled) return;
        collectAt = GC.GetTotalMemory(false) + Math.Clamp((long)SystemInfo.systemMemorySize << 17, 256L << 20, 3072L << 20);
        GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
        Application.onBeforeRender += Collect;
        collecting = true;
    }

    // Leaving the scene ends the opening coroutine without its cleanup, so this cannot be part of it.
    private static void Collect()
    {
        bool busy = opening != null && opening.Editor;
        if (busy && GC.GetTotalMemory(false) < collectAt) return;
        if (!busy)
        {
            TexturePrefetch.Stop();
            // One full collection would block the first frame of the new chart. Spread it over the next frames.
            if (GarbageCollector.isIncremental && GarbageCollector.GCMode is GarbageCollector.Mode.Disabled or GarbageCollector.Mode.Manual)
            {
                GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
                if (GarbageCollector.CollectIncremental(3_000_000)) return;
            }
        }
        Application.onBeforeRender -= Collect;
        collecting = false;
        GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
        // Allocating during a sliced collection would make it finish in one go.
        if (!busy) Current?.PrepareAhead();
    }

    // The chart is on screen. Do what the first Play would wait for.
    private void PrepareAhead()
    {
        (Document as EditorDocument)?.BuildRows();
        onScreen = true;
        if (Stage == EditorStage.Editing) (View as EditorView)?.WarmAhead();
    }

    private bool onScreen;
    private long idleState = -1;
    private double idleSince = double.NegativeInfinity;

    // Every frame. An edit is worth it only after a break, because the next one makes the work useless.
    private void PrepareNextPlay()
    {
        if (!onScreen || Stage != EditorStage.Editing || Document is not EditorDocument document) return;
        document.TakeAhead();
        if (document.AheadState == document.StateId) return;
        double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
        if (idleState != document.StateId)
        {
            if (idleState != -1) idleSince = now;
            idleState = document.StateId;
        }
        if (now - idleSince < 2) return;
        document.PrepareAhead(game, Clock(true), GCS.filteredEvent);
    }

    private static IEnumerator Open(scnEditor editor, string path, bool create)
    {
        if (opening != null || Current != null && Current.Stage != EditorStage.Editing) yield break;
        CheckSupport();
        var old = Current;
        var candidate = opening = new EditorSession(editor) { Stage = EditorStage.Opening };
        if (old != null) old.Stage = EditorStage.Opening;
        var token = candidate.lifetime.Token;
        using var cancellation = download == null ? default : download.Token.Register(candidate.lifetime.Cancel);
        bool success = false;
        bool migrate = LevelData.shouldTryMigrate;
        try
        {
            while (old != null && old.BackingUp) yield return null;
            bool untitled = create && path == null;
            if (!untitled && Archive(path))
            {
                bool downloaded = download != null;
                var extract = candidate.extracting = Task.Run(() => Extract(path, downloaded, out candidate.extracted, token), token);
                while (!extract.IsCompleted) yield return null;
                path = extract.GetAwaiter().GetResult();
                candidate.extracting = null;
            }
            if (!untitled) path = Path.GetFullPath(path);
            if (create)
            {
                candidate.Document = loader.New(new LevelData());
                if (!untitled) yield return candidate.Write(SaveKind.New, path);
            }
            string reason;
            var route = loader.Probe(path, Main.Settings.VirtualTileMode, out reason);
            if (route == OpenRoute.Reject) throw new InvalidDataException(reason);
            if (!untitled) candidate.source = Stamp(path);
            if (route == OpenRoute.Virtual)
            {
                Exception error = null;
                int floors = 0;
                if (!candidate.maker || !candidate.maker.meshFloor || !candidate.maker.lm2 || candidate.game.forceOldLevelStyle)
                    throw new InvalidOperationException("Virtual editing requires a mesh floor maker");
                DeferCollections();
                if (!create)
                    yield return loader.Open(path, token, d => candidate.Document = d, (status, text, count) =>
                    {
                        error = new InvalidDataException($"{status}: {text}");
                        floors = count;
                    });
                if (error == null)
                {
                    var doc = candidate.Document ?? throw new InvalidDataException("No editor document");
                    floors = doc.Count;
                    yield return doc.Project(false, candidate.Clock(false), token, _ => { }, ex => error = ex);
                }
                if (error != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (create || !VirtualTileModule.StockCanLoad(path, floors)) throw error;
                    Main.Warn($"Virtual Tiles: {error.GetBaseException().Message}. Opening in the stock editor.");
                    candidate.Document?.Dispose();
                    candidate.Document = null;
                    route = OpenRoute.Stock;
                }
            }
            token.ThrowIfCancellationRequested();
            if (opening != candidate || Current != old || old != null && old.Stage != EditorStage.Opening ||
                !editor || editor.gameObject.scene != candidate.scene ||
                editor.customLevel != candidate.game || ADOBase.lm != candidate.maker ||
                (untitled ? dirty(editor) || !string.IsNullOrEmpty(candidate.game.levelPath) : Stamp(path) != candidate.source))
                throw new IOException("Scene or chart changed during open");
            CheckSupport();
            candidate.InstallDocument(old, path, route);
            candidate.extracted = null; // The extracted chart is now the live asset directory.
            success = true;
            if (route == OpenRoute.Stock) candidate.Dispose();
            else if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled) candidate.PrepareAhead();
        }
        finally
        {
            TexturePrefetch.Stop();
            if (opening == candidate) opening = null;
            if (!success)
            {
                LevelData.shouldTryMigrate = migrate;
                if (old != null && old.Stage == EditorStage.Opening) old.Stage = EditorStage.Editing;
                candidate.Dispose();
            }
        }
    }

    private sealed class Binding
    {
        internal readonly scnGame Game;
        internal readonly LevelData Data;
        internal readonly string Path, Text;
        internal readonly scrLevelMaker Maker;
        internal readonly List<scrFloor> Floors, Clone;
        internal readonly IReadOnlyList<scrFloor> Hits;
        internal readonly float[] Angles;
        internal readonly bool Old, Big;
        internal readonly TileShape Shape;

        internal Binding(scnGame game, scrLevelMaker m)
        {
            Game = game; Maker = game.levelMaker; Data = game.levelData; Path = game.levelPath;
            Text = m.leveldata; Floors = m.listFloors; Clone = m.lm2.listFloorClone; Hits = m.PlayerHitFloors;
            Angles = m.floorAngles; Old = m.isOldLevel; Big = m.lm2.BigTiles; Shape = ADOBase.controller.tileShape;
        }

        internal void RestoreOwned(EditorSession s)
        {
            var m = s.maker;
            if (Game && ReferenceEquals(Game.levelData, s.Document.Facade))
            {
                Game.levelData = Data;
                Game.levelPath = Path;
                if (Game.levelMaker == m) Game.levelMaker = Maker;
            }
            if (!m) return;
            if (m.lm2 && ReferenceEquals(m.lm2.listFloorClone, s.pool.Slots)) m.lm2.listFloorClone = Clone;
            if (ReferenceEquals(m.listFloors, s.pool.Slots)) RestoreMaker(m);
        }

        internal void RestoreMaker(scrLevelMaker m)
        {
            m.listFloors = Floors; m.PlayerHitFloors = Hits; m.floorAngles = Angles;
            m.leveldata = Text; m.isOldLevel = Old;
            if (m.lm2) m.lm2.BigTiles = Big;
            if (ADOBase.controller) ADOBase.controller.tileShape = Shape;
        }
    }

    private void InstallDocument(EditorSession old, string path, OpenRoute route)
    {
        Stage = EditorStage.Installing;
        var prior = new Binding(game, maker);
        var selection = old?.View.Capture() ?? default;
        var camera = Editor.camera;
        var position = camera.transform.position;
        var rotation = camera.transform.rotation;
        float zoom = camera.orthographicSize;
        var song = ADOBase.conductor.song;
        float pitch = song.pitch, volume = song.volume;
        int checkpoint = GCS.checkpointNum;
        var levelId = GCS.customLevelId;
        var filtered = GCS.filteredEvent;
        var selected = Editor.selectedFloors;
        var decorations = Editor.selectedDecorations;
        var previousLast = last(Editor);
        var previousCount = lastCount(Editor);
        var cached = Editor.selectedFloorCached;
        bool changed = dirty(Editor), wasLoading = game.isLoading, editorLoading = Editor.isLoading;
        var multi = Editor.multiSelectPoint;
        bool installed = false;
        var undo = Editor.undoStates;
        var redo = Editor.redoStates;
        var errors = imageErrors(Editor);
        bool access = unauthorized(Editor);
        var root = GameObject.Find("Floors");
        var lines = connectors(Editor);
        var holds = maker.holdContainer;
        var held = holdObjects(maker);
        bool holdsVisible = holds && holds.activeSelf;
        var areas = maker.listFreeroam;
        var starts = maker.listFreeroamStartTiles;
        var controller = ADOBase.controller;
        var planets = controller.dummyPlanets;
        var planetLines = controller.multiPlanetLines;
        bool standalone = Runtime.Active && old == null;
        if (standalone)
        {
            Runtime.RestoreStandaloneFields();
            baseline = new Binding(game, maker);
        }
        var resume = Runtime.Park();
        bool assets = false, virtualRows = DecoStore.Current != null;
        try
        {
            Main.RestoreRendering();
            if (root) root.SetActive(false);
            old?.pool.Show(false);
            connectors(Editor) = new();
            if (holdsVisible) holds.SetActive(false);
            maker.holdContainer = null;
            holdObjects(maker) = new();
            maker.listFreeroam = new();
            maker.listFreeroamStartTiles = new();
            controller.dummyPlanets = new();
            controller.multiPlanetLines = new();
            Editor.isLoading = game.isLoading = true;
            imageErrors(Editor) = new();
            unauthorized(Editor) = false;
            Editor.selectedFloors = new();
            Editor.selectedDecorations = new();
            Editor.multiSelectPoint = null;
            Editor.undoStates = new();
            Editor.redoStates = new();
            last(Editor) = null;
            game.levelPath = path;
            game.levelMaker = maker;
            Current = null;
            if (route == OpenRoute.Stock)
            {
                game.levelData = new LevelData();
                maker.listFloors = maker.lm2.listFloorClone = new();
                if (!game.LoadLevel(path, out var status)) throw new InvalidDataException(status.ToString());
                Editor.RemakePath();
                Editor.SelectFirstFloor();
            }
            else
            {
                baseline ??= old?.baseline ?? prior;
                pool = new VirtualFloorProxyPool(Document.Count, maker);
                Current = this;
                Runtime.Borrow(this, pool);
                Configure();
                View = new EditorView(this);
                if (old?.View is EditorView last) ((EditorView)View).Inherit(last);
                var first = Single(0);
                View.Publish(new EditImpact { Revision = Document.Revision, End = Document.Count,
                    NewCount = Document.Count, Mask = Dirty.Path | Dirty.Bounds }, first);
                if (View.Capture().Focus != 0 || !pool.Owns(pool.Slots[0])) throw new InvalidOperationException("Cannot select first floor");
            }
            Editor.UpdateSongAndLevelSettings();
            assets = true;
            if (path != null) game.ReloadAssets(true, false);
            Editor.UpdateDecorationObjects();
            if (route == OpenRoute.Virtual) scrUIController.instance.LevelFinishedLoading();
            installed = true;
        }
        catch
        {
            if (Runtime.Borrower == this) Runtime.Park();
            if (route == OpenRoute.Stock && GameObject.Find("Floors") is GameObject failed && failed != root)
            {
                failed.SetActive(false);
                Object.Destroy(failed);
            }
            game.levelData = prior.Data; game.levelMaker = prior.Maker; game.levelPath = prior.Path;
            prior.RestoreMaker(maker);
            maker.lm2.listFloorClone = prior.Clone;
            Editor.undoStates = undo; Editor.redoStates = redo;
            imageErrors(Editor) = errors; unauthorized(Editor) = access;
            Editor.selectedFloors = selected; Editor.selectedDecorations = decorations;
            Editor.multiSelectPoint = multi;
            lastCount(Editor) = previousCount;
            last(Editor) = previousLast; Editor.selectedFloorCached = cached; dirty(Editor) = changed;
            Current = old;
            resume?.Invoke();
            if (root) root.SetActive(true);
            old?.pool.Show(true);
            if (maker.holdContainer && maker.holdContainer != holds) Object.Destroy(maker.holdContainer);
            maker.holdContainer = holds;
            if (holdsVisible) holds.SetActive(true);
            holdObjects(maker) = held;
            maker.listFreeroam = areas;
            maker.listFreeroamStartTiles = starts;
            if (!ReferenceEquals(controller.dummyPlanets, planets))
                RetirePlanets(controller.dummyPlanets, controller.multiPlanetLines);
            controller.dummyPlanets = planets;
            controller.multiPlanetLines = planetLines;
            if (!ReferenceEquals(connectors(Editor), lines)) clearOffsets(Editor);
            connectors(Editor) = lines;
            GCS.checkpointNum = checkpoint;
            GCS.customLevelId = levelId;
            GCS.filteredEvent = Editor.filteredEventType = filtered;
            camera.transform.SetPositionAndRotation(position, rotation);
            camera.orthographicSize = zoom;
            try
            {
                ADOBase.conductor.SetupConductorWithLevelData(prior.Data);
                ADOBase.conductor.countdownTicks = prior.Data.countdownTicks;
                song.pitch = pitch;
                song.volume = volume;
                Editor.UpdateSongAndLevelSettings();
                if (assets) game.ReloadAssets(true, false);
                // RestoreRendering released the old chart's virtual decorations.
                if (assets || virtualRows) Editor.UpdateDecorationObjects();
                old?.View.Publish(default, selection);
            }
            catch (Exception restoreError)
            {
                if (old != null) old.Stage = EditorStage.Recovery;
                Main.Error("Could not restore editor presentation: " + restoreError);
            }
            throw;
        }
        finally
        {
            Editor.isLoading = !installed && editorLoading;
            game.isLoading = !installed && wasLoading;
        }

        Stage = EditorStage.Editing;
        LevelData.shouldTryMigrate = false;
        dirty(Editor) = false;
        if (standalone)
        {
            var restore = Runtime.Park();
            var newAreas = maker.listFreeroam;
            var newStarts = maker.listFreeroamStartTiles;
            maker.listFreeroam = areas;
            maker.listFreeroamStartTiles = starts;
            resume();
            try { Runtime.Close(); }
            catch (Exception ex) { Main.Warn(ex.Message); }
            finally
            {
                maker.listFreeroam = newAreas;
                maker.listFreeroamStartTiles = newStarts;
                restore?.Invoke();
            }
        }
        try { old?.Dispose(); }
        catch (Exception ex) { Main.Warn("Could not retire previous editor: " + ex.Message); }
        try
        {
            if (root) Object.Destroy(root);
            if (holds) Object.Destroy(holds);
            foreach (var line in lines) if (line) Object.Destroy(line);
            RetirePlanets(planets, planetLines);
            scrController.deaths = 0;
            GCS.customLevelId = null;
            GCS.checkpointNum = 0;
            if (standalone)
            {
                GCS.speedTrialMode = GCS.practiceMode = GCS.editorQuickPitchedPlaying = false;
                GCS.currentSpeedTrial = Editor.playbackSpeed = 1;
                ADOBase.conductor.KillAllSounds();
                ADOBase.conductor.gameObject.SetActive(false);
                scrFlash.FlashKill();
                scrCamera.instance.SetupRTCam(false);
                scrVfxPlus.instance.camAngle = 0f;
                game.decManager.ShowEmptyDecorations(true);
                game.decManager.ToggleClickableBoxColliderForLevelEditor(true);
                Cursor.visible = true;
            }
            Editor.inStrictlyEditingMode = true;
            ADOBase.controller.paused = true;
            if (route == OpenRoute.Virtual)
            {
                // Virtual open skips ResetScene. Hide the actual player sprites after commit.
                game.ResetPlanetsPosition();
                camera.transform.position = pool.Slots[0].transform.position.WithZ(-10f);
            }
            if (path == null) return;
            Persist(path);
            Editor.ShowNotification(RDString.Get("editor.notification.levelLoaded"));
            imageResult(Editor);
        }
        catch (Exception ex) { Main.Warn("Chart opened: " + ex.Message); }
    }

    internal static void RetirePlanets(List<PlanetRenderer> planets, List<LineRenderer> lines)
    {
        if (planets != null)
        {
            foreach (var planet in planets) if (planet)
            {
                planet.gameObject.SetActive(false);
                Object.Destroy(planet.gameObject);
            }
            planets.Clear();
        }
        if (lines != null)
        {
            foreach (var line in lines) if (line)
            {
                line.gameObject.SetActive(false);
                Object.Destroy(line.gameObject);
            }
            lines.Clear();
        }
    }
}
