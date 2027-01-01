using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;
using Runtime = Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class EditorDocument
{
    // The editor has already projected these floors. No native event may borrow an editable
    // LevelEvent, and an editor-only position requires a different path.
    internal bool TryPlayProjection(EditorClock clock)
    {
        if (!projected || playing || busy || current == null || Count < 10000 || current.Decorations.Count != 0 ||
            lastClock.GameWorld || lastClock.TileSize != clock.TileSize || lastClock.Bpm != clock.Bpm ||
            lastClock.Crotchet != clock.Crotchet || lastClock.AdjustedTicks != clock.AdjustedTicks ||
            !(clock.SongPitch > 0 && clock.EffectPitch > 0) || !float.IsFinite(clock.SongPitch) ||
            !float.IsFinite(clock.EffectPitch)) return false;
        int copies = 0;
        foreach (var page in current.Pages)
            foreach (var row in page.Rows)
            {
                if (row.Type == LevelEventType.Twirl) continue;
                if (row.Type == LevelEventType.PositionTrack)
                {
                    if (row.Value.GetBool("editorOnly")) return false;
                }
                // From this many events on, a full projection can reuse the saved program.
                else if (!VirtualFloorStore.Lent(row.Value) && ++copies >= 4096) return false;
            }
        Store.UseProjectedPath(clock);
        playing = true;
        lastClock = clock;
        return true;
    }
}

internal sealed partial class VirtualFloorStore
{
    // Only the floor compiler reads these.
    internal static bool Lent(LevelEvent e) => e.eventType is LevelEventType.SetSpeed or LevelEventType.ScaleRadius or
        LevelEventType.MultiPlanet or LevelEventType.Bookmark or LevelEventType.EditorComment or LevelEventType.ColorTrack &&
        !e.ContainsKey("bgImage");

    internal void UseProjectedPath(EditorClock clock)
    {
        for (int i = 0; i < sources.Count; i++)
            if (!Lent(sources[i])) sources[i] = EditorDocument.Clone(sources[i]);
        // Leave editing set: the precomputed editor bounds remain valid for this path.
        songPitch = clock.SongPitch;
        if (effectPitch != clock.EffectPitch)
        {
            effectPitch = clock.EffectPitch;
            HighestEffectBPM = 0;
            foreach (var run in runs)
                HighestEffectBPM = Math.Max(HighestEffectBPM, speed[run.First] * bpm * effectPitch);
        }
        SetGameWorld(true);
        ClearEvents();
        CompilePlay();
        Revision++;
    }
}

internal sealed partial class EditorSession
{
    // ResetScene reloads assets with reloadDecorations=false. Pin the editor's sprite
    // generation through that unload, including sprites used only by swap events.
    internal struct AssetGenerations
    {
        private int song, sounds;

        internal AssetGenerations(int[] loads) { song = loads[0]; sounds = loads[1]; }
        internal bool Matches(int[] loads) => song == loads[0] && sounds == loads[1];

        // Stock ReloadAssets starts both coroutines, except ReloadSong skips an empty filename.
        internal void ExpectReload(string filename)
        {
            if (!string.IsNullOrEmpty(filename)) song++;
            sounds++;
        }
    }

    // Windows answers for one file in about 40 us, and a chart can have thousands.
    internal static bool Unchanged(List<(string Path, DateTime Time)> times)
    {
        const int part = 64;
        int changed = 0;
        System.Threading.Tasks.Parallel.For(0, (times.Count + part - 1) / part, (first, state) =>
        {
            for (int i = first * part, end = Math.Min(times.Count, i + part); i < end && !state.IsStopped; i++)
            {
                bool same;
                try { same = File.GetLastWriteTimeUtc(times[i].Path) == times[i].Time; }
                catch (Exception) { same = false; }
                if (same) continue;
                System.Threading.Volatile.Write(ref changed, 1);
                state.Stop();
            }
        });
        return changed == 0;
    }

    private const int ManyFiles = 128;
    // The files of all loaded images were checked in this frame.
    private (int Frame, TextureManager Holder, string Directory) seen;

    internal static bool Fresh(TextureManager holder, string key, string path) =>
        Current is { } session && ReferenceEquals(session.seen.Holder, holder) && session.seen.Frame == Time.frameCount &&
        path == Path.Combine(session.seen.Directory, key);

    // For a step that asks for each image in turn.
    internal static void CheckImages(TextureManager holder, string directory)
    {
        if (Current is not { } session || holder.customSprites.Count < ManyFiles) return;
        var times = new List<(string Path, DateTime Time)>(holder.customSprites.Count);
        foreach (var pair in holder.customSprites)
            if (pair.Value != null) times.Add((Path.Combine(directory, pair.Key), pair.Value.fileLastModified));
        if (Unchanged(times)) session.seen = (Time.frameCount, holder, directory);
    }

    private sealed class PlayAssets
    {
        internal AssetGenerations Generations;
        internal readonly long Revision;
        private readonly string path = ADOBase.levelPath;
        private readonly TextureManager holder;
        private readonly Dictionary<string, TextureManager.CustomSprite> sprites;
        private readonly Dictionary<string, TextureManager.CustomTexture> textures;
        private readonly Dictionary<string, DateTime> files = new(StringComparer.Ordinal);
        private readonly scrDecoration[] objects;
        private readonly LevelEvent[] sources;
        private readonly scrDecorationManager manager;
        private readonly DecoStore store = DecoStore.Current;
        private readonly IEditorDocument document;
        private readonly List<VirtualFloorStore.SourceStamp> rows;
        private readonly HashSet<scrDecoration> dirty = new();
        private bool partial;
        // Several steps of one start ask in the same frame. The files need one look then.
        private int checkedFrame = -1;

        internal PlayAssets(EditorSession session)
        {
            Generations = new(session.assetLoads);
            document = session.Document;
            Revision = document.Revision;
            manager = session.game.decManager;
            holder = session.game.imgHolder;
            sprites = new(holder.customSprites);
            textures = new(holder.customTextures);
            string directory = Path.GetDirectoryName(path);
            void Track(string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                string full = Path.Combine(directory, name);
                if (!files.ContainsKey(full)) files.Add(full, File.GetLastWriteTimeUtc(full));
            }
            Track(document.Facade.songFilename);
            foreach (var e in document.Facade.levelEvents)
                if (e.eventType == LevelEventType.PlaySound) Track(e.GetString("hitsound"));
            objects = manager.allDecorations.ToArray();
            sources = document.Facade.decorations.ToArray();
            rows = new(sources.Length + document.Facade.levelEvents.Count + document.Facade.settings.Length);
            foreach (var e in sources)
            {
                var text = e.GetString("components");
                if (!string.IsNullOrWhiteSpace(text) &&
                    (GDMiniJSON.Json.Deserialize("{" + text.Trim() + "}") is not Dictionary<string, object> { Count: 1 } root ||
                    !root.TryGetValue("scrLockToCamera", out var component) ||
                    component is not Dictionary<string, object> { Count: 3 } fields ||
                    !fields.TryGetValue("lockRot", out var r) || r is not bool ||
                    !fields.TryGetValue("lockScale", out var s) || s is not bool ||
                    !fields.TryGetValue("lockPos", out var p) || p is not bool))
                    throw new NotSupportedException("Custom decoration component");
                rows.Add(new VirtualFloorStore.SourceStamp(e));
            }
            foreach (var e in document.Facade.levelEvents) rows.Add(new VirtualFloorStore.SourceStamp(e));
            foreach (var e in document.Facade.settings) rows.Add(new VirtualFloorStore.SourceStamp(e));
        }

        internal bool Matches(EditorSession session)
        {
            if (!Generations.Matches(session.assetLoads) ||
                !Runtime.Live || Runtime.Borrower != session || !session.Owns(session.Editor) ||
                session.Document != document || Revision != document.Revision || path != ADOBase.levelPath ||
                manager != session.game.decManager || holder != session.game.imgHolder ||
                sprites.Count != holder.customSprites.Count || textures.Count != holder.customTextures.Count ||
                store != DecoStore.Current || objects.Length != manager.allDecorations.Count ||
                sources.Length != document.Facade.decorations.Count) return false;
            try
            {
                int i = 0, j = 0;
                foreach (var e in document.Facade.decorations)
                {
                    if (!ReferenceEquals(sources[i], e) || !rows[i++].Matches(e)) return false;
                    if (!e.active || store != null) continue;
                    if (j == objects.Length || !objects[j] || !ReferenceEquals(objects[j], manager.allDecorations[j]) ||
                        !ReferenceEquals(objects[j++].sourceLevelEvent, e)) return false;
                }
                // A store checks its own order. Only its few native rows are listed here.
                for (; store != null && j < objects.Length; j++)
                    if (!objects[j] || !ReferenceEquals(objects[j], manager.allDecorations[j])) return false;
                if (j != objects.Length || rows.Count != i + document.Facade.levelEvents.Count + document.Facade.settings.Length)
                    return false;
                foreach (var e in document.Facade.levelEvents) if (!rows[i++].Matches(e)) return false;
                foreach (var e in document.Facade.settings) if (!rows[i++].Matches(e)) return false;
                bool look = checkedFrame != Time.frameCount;
                string directory = Path.GetDirectoryName(path);
                var times = new List<(string Path, DateTime Time)>(look ? sprites.Count + textures.Count + files.Count : 0);
                foreach (var pair in sprites)
                {
                    if (!holder.customSprites.TryGetValue(pair.Key, out var sprite) || sprite != pair.Value ||
                        sprite == null || !sprite.sprite || !sprite.texture) return false;
                    if (look) times.Add((Path.Combine(directory, pair.Key), sprite.fileLastModified));
                }
                foreach (var pair in textures)
                {
                    if (!holder.customTextures.TryGetValue(pair.Key, out var texture) || texture != pair.Value ||
                        texture == null || !texture.texture) return false;
                    if (look) times.Add((Path.Combine(directory, pair.Key), texture.fileLastModified));
                }
                if (!look) return true;
                foreach (var pair in files) times.Add((pair.Key, pair.Value));
                if (!Unchanged(times)) return false;
                checkedFrame = Time.frameCount;
                session.seen = (checkedFrame, holder, directory);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal void BeginReset(bool returning)
        {
            partial = false;
            dirty.Clear();
            if (Runtime.Events == null) return;
            bool moves = false;
            foreach (var cmd in document.Store.Commands)
            {
                if (cmd.Type == LevelEventType.MoveDecorations) moves = true;
                if (cmd.Manual || cmd.ConditionalMask != 0 || cmd.Type is not (LevelEventType.MoveDecorations or
                    LevelEventType.SetText or LevelEventType.MoveCamera or LevelEventType.MoveTrack or
                    LevelEventType.RecolorTrack or LevelEventType.SetFilter or LevelEventType.Flash or
                    LevelEventType.ShakeScreen or LevelEventType.Bloom or LevelEventType.CustomBackground)) return;
            }
            if (returning && moves)
            {
                // The scheduler records writes before applying them. Never infer a clean
                // row from its final position or opacity (a sprite or mask may have changed).
                var scheduler = AccessTools.Field(typeof(VirtualEventHost), "decorations")?.GetValue(Runtime.Events);
                var type = typeof(VirtualDecorationScheduler);
                if (scheduler == null || AccessTools.Field(type, "fullReset")?.GetValue(scheduler) is not false ||
                    AccessTools.Field(type, "targets")?.GetValue(scheduler) is not scrDecoration[] targets ||
                    AccessTools.Field(type, "touched")?.GetValue(scheduler) is not int[] touched ||
                    AccessTools.Field(type, "touchedCount")?.GetValue(scheduler) is not int count) return;
                for (int i = 0; i < count; i++)
                    if (targets[touched[i]] is { } target) dirty.Add(target);
            }
            partial = true;
        }

        internal bool Reuse(scrDecoration d, LevelEvent e)
        {
            if (!partial || d.manager != manager || d.GetType() != typeof(scrVisualDecoration) ||
                !ReferenceEquals(d.sourceLevelEvent, e) || dirty.Contains(d) || d.hasConditionalChange ||
                d.forceHide || d.eventTweens.Count != 0 || d.hitEffects.Count != 0 || d.useHitbox ||
                d.placementType != DecPlacementType.Global || !DecoStore.Plain(e) ||
                e.Get<DecPlacementType>("relativeTo") != DecPlacementType.Global ||
                !holder.customSprites.ContainsKey(e.GetString("decorationImage"))) return false;
            foreach (var tag in d.tags)
            {
                if (!manager.taggedDecorations.TryGetValue(tag, out var members))
                    manager.taggedDecorations.Add(tag, members = new List<scrDecoration>());
                members.Add(d);
            }
            return true;
        }

        internal void Toggle(bool enabled)
        {
            foreach (var d in objects) if (d) d.SetCollider(enabled);
        }

        internal void Retain(TextureManager target)
        {
            if (target != holder) return;
            foreach (var sprite in sprites.Values) sprite.inUse = true;
        }
    }

    private PlayAssets playAssets;
    private bool retaining;

    internal static void RetainSprites(TextureManager __instance)
    {
        if (Current?.retaining == true) Current.playAssets?.Retain(__instance);
        DecoStore.Retain(__instance);
    }

    internal static void BeforeReset(scrDecorationManager __instance)
    {
        var session = Current;
        if (session?.playAssets == null || session.game.decManager != __instance) return;
        if (!(session.reset || session.entering) || !session.SameAssets())
        {
            session.playAssets = null;
            return;
        }
        session.playAssets.BeginReset(session.reset);
    }

    internal static void ResetRow(scrDecoration d, LevelEvent e, out bool loaded, bool refresh)
    {
        if (Current?.playAssets?.Reuse(d, e) == true) { loaded = false; return; }
        d.Setup(e, out loaded, refresh);
    }

    internal static Component DecorationComponent(GameObject target, Type type)
    {
        if (type == typeof(scrLockToCamera) && Current?.playAssets != null &&
            (Current.reset || Current.entering) && target.TryGetComponent<scrLockToCamera>(out var existing))
            return existing;
        return target.AddComponent(type);
    }

    private bool SameAssets()
    {
        if (playAssets?.Matches(this) == true) return true;
        playAssets = null;
        return false;
    }

    private EditorSelection saved;
    private Vector3 position;
    private Quaternion rotation;
    private float zoom, multiplier, volume;
    private bool cursor, reset, projecting, entering, playPending;
    private LevelEventType filter;
    private int start;
    private static readonly AccessTools.FieldRef<scrController, bool> transitioning =
        AccessTools.FieldRefAccess<scrController, bool>("transitioningLevel");
    private static readonly Action<scnEditor, bool, bool> unlock =
        AccessTools.MethodDelegate<Action<scnEditor, bool, bool>>(AccessTools.DeclaredMethod(typeof(scnEditor), "SetUnlockKeyLimiter"));

    private static EditorSelection Single(int id) => new() { Anchor = id, Focus = id, Count = 1 };

    private static bool PlayEditor(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return opening == null;
        var session = Current;
        session.Flush(session.Play, waitForRebuild: true);
        return false;
    }

    private void Play()
    {
        if (Document.Count <= 1 || Stage != EditorStage.Editing) return;
        CheckSupport();
        saved = View.Capture();
        start = saved.Count == 1 ? saved.Focus : saved.DecorationKeys?.Length > 0 && pool.Owns(last(Editor))
            ? last(Editor).seqID : 0;
        if ((uint)start >= Document.Count) start = 0;
        var camera = Editor.camera;
        position = camera.transform.position;
        rotation = camera.transform.rotation;
        zoom = camera.orthographicSize;
        multiplier = Editor.camUserSizeMultiplier;
        volume = ADOBase.conductor.song.volume;
        cursor = Cursor.visible;
        filter = GCS.filteredEvent;
        playAssets = null;
        Stage = EditorStage.StartingPlay;
        Editor.StartCoroutine(Run(Attempt(false), ReturnToEdit, true));
    }

    private void CaptureAssets()
    {
        if (Document.Facade.levelEvents.Count + Document.Facade.decorations.Count <= 250000 &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrDecorationManager), "ResetDecorations")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrDecoration), "Setup")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrDecoration), "SetCollider")))
        {
            try { playAssets = new PlayAssets(this); }
            catch (Exception) { playAssets = null; }
        }
    }

    private IEnumerator Attempt(bool retry)
    {
        if (retry)
        {
            // Checkpoint and countdown updates must wait for Play to publish the rebuilt floors.
            Editor.inStrictlyEditingMode = true;
            ResetGame();
            try { Configure(); }
            finally { Runtime.StopAttempt(); }
        }
        else
        {
            View.Suspend();
            Editor.DeselectAnyUIGameObject();
            Editor.ClearPopupBlocker();
            Editor.selectedFloors.Clear();
            Editor.selectedDecorations.Clear();
            DecoStore.EndEditing();
            Editor.multiSelectPoint = last(Editor) = null;
            pool.ResetGeneration();
            Editor.selectedFloorCached = start;
            GCS.editorQuickPitchedPlaying = RDInput.holdingControl;
            Editor.playbackSpeed = GCS.editorQuickPitchedPlaying ? Persistence.shortcutPlaySpeed / 100f : 1;
        }
        GCS.checkpointNum = start;
        ADOBase.controller.currentSeqID = 0;
        ADOBase.playerManager.UnlockAllPlayerInput();
        Editor.controlsTip.enabled = true;
        ADOBase.conductor.gameObject.SetActive(true);
        if (!retry) Configure();
        Document.Store.SetHitboxTags(game.decManager.hitboxEventTagDecorations.Keys);
        Exception error = null;
        var clock = Clock(true);
        lifetime.Token.ThrowIfCancellationRequested();
        if (Document is EditorDocument owned) owned.PlayFilter = filter;
        if (Document is not EditorDocument document || !document.TryPlayProjection(clock))
        {
            projecting = true;
            try { yield return Document.Project(true, clock, lifetime.Token, _ => { }, ex => error = ex); }
            finally { projecting = false; }
        }
        // The reload below would cancel a song that is still loading and keep the clip of the last chart, which can have
        // the same file name. The limit is for a load that never ends.
        float limit = Time.realtimeSinceStartup + 10f;
        while (!retry && LoadingAssets && Stage == EditorStage.StartingPlay && Time.realtimeSinceStartup < limit) yield return null;
        if (Stage != EditorStage.StartingPlay) yield break;
        if (error != null) throw error;
        CheckSupport();
        Enter(retry, clock);
        if (Stage != EditorStage.StartingPlay) yield break;
        Editor.editorDifficultySelector.SetChangeable(false);
        Editor.buttonNoFail.interactable = Editor.buttonUnlockKeyLimiter.interactable = false;
        if (!Persistence.showUnlockKeyLimiterButton && ADOBase.controller.unlockKeyLimiter)
            unlock(Editor, false, false);
        if (RDC.auto || !ADOBase.controller.unlockKeyLimiter) Editor.buttonUnlockKeyLimiter.gameObject.SetActive(false);
        game.decManager.ShowEmptyDecorations(false);
        if (SameAssets()) playAssets.Toggle(false);
        else game.decManager.ToggleClickableBoxColliderForLevelEditor(false);
        if (Persistence.GetHideCursorWhilePlaying()) Cursor.visible = false;
        game.isLoading = false;
        Stage = EditorStage.Playing;
    }

    // A collection of a large chart takes a quarter of a second here and frees little. GcPace collects in small steps once play begins.
    // Run holds it for one step at a time, because a coroutine that the scene stops never cleans up.
    private static bool HoldCollections()
    {
        GcPace.End();
        if (!Main.Settings.GcAndResourceSweepOpt || GcStutterManagerModule.HasConflict || !GarbageCollector.isIncremental || GarbageCollector.GCMode != GarbageCollector.Mode.Enabled ||
            GC.GetTotalMemory(false) > (long)SystemInfo.systemMemorySize << 18) return false;
        GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
        return true;
    }

    // Between two steps of a start, and until play begins, no cycle may start either.
    private static void ReleaseCollections()
    {
        if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled) return;
        if (Current is { Stage: EditorStage.StartingPlay or EditorStage.Playing }) GcPace.Hold();
        else GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
    }

    private void Enter(bool retry, EditorClock clock)
    {
        Runtime.PrepareAttempt(start);
        DecoStore.PreparePlay(game, Document.StateId, clock, filter);
        // Capture the final native rows. A retry keeps the first snapshot.
        if (!retry) CaptureAssets();
        int conditional = VirtualAttachmentsBridge.Conditional(start);
        var pin = pool.Pin(start);
        scrFloor condition = null;
        try
        {
            condition = pool.Pin(conditional);
            // Keep the final stock setup after ApplyEventsToFloors. Existing tags and
            // the pinned sprite generation suffice for the earlier reload.
            retaining = SameAssets();
            if (retaining) playAssets.Generations.ExpectReload(game.levelData.songFilename);
            try { game.ReloadAssets(false, !retaining); }
            finally { retaining = false; }
            entering = playPending = true;
            bool played;
            try { played = game.Play(start, true); }
            finally { entering = playPending = false; }
            if (!played || !Runtime.Ready) throw new InvalidOperationException("Could not start playtest");
            maker.DrawMultiPlanet(true);
        }
        finally { pool.Release(condition); pool.Release(pin); }
    }

    internal bool BeginPlay(int id, bool remake)
    {
        if (!playPending || !remake || Stage != EditorStage.StartingPlay || id != start || !pool.Slots[id]) return false;
        playPending = false;
        return true;
    }

    private static void Paused(scnEditor __instance, bool __0)
    {
        if (!VirtualEditor.Owns(__instance)) return;
        if (Current.Stage is EditorStage.Playing or EditorStage.PausedPlay)
            Current.Stage = __0 ? EditorStage.PausedPlay : EditorStage.Playing;
    }

    private static bool Stop(scnEditor __instance)
    {
        // Start calls TogglePause before SwitchToEditMode(true). Never remake the paused game's sparse path here.
        if (!__instance.initialized && Runtime.Active && ReferenceEquals(__instance.customLevel, Runtime.Game)) return false;
        if (!VirtualEditor.Owns(__instance)) return true;
        Current.ReturnToEdit(null);
        return false;
    }

    private static bool Reset(scnGame __instance)
    {
        if (Current == null || !ReferenceEquals(__instance, Current.game) || Current.reset) return true;
        Current.ReturnToEdit(null);
        return false;
    }

    private void ResetGame()
    {
        retaining = SameAssets();
        if (retaining) playAssets.Generations.ExpectReload(game.levelData.songFilename);
        reset = true;
        try { game.ResetScene(true); }
        finally { retaining = reset = game.isLoading = false; }
    }

    private static bool Retry(scrController __instance, ref IEnumerator __result)
    {
        if (Current == null || !Runtime.Live || __instance != ADOBase.controller) return true;
        __result = Current.Restart(__instance);
        return false;
    }

    private IEnumerator Restart(scrController controller)
    {
        try
        {
            if (Stage is not (EditorStage.Playing or EditorStage.PausedPlay)) yield break;
            Stage = EditorStage.StartingPlay;
            start = Math.Clamp(GCS.checkpointNum, 0, Document.Count - 1);
            yield return Run(Attempt(true), ReturnToEdit, true);
        }
        finally { transitioning(controller) = false; }
    }

    public void ReturnToEdit(Exception error)
    {
        if (Stage is EditorStage.Closing or EditorStage.Returning or EditorStage.Recovery) return;
        if (Stage is not (EditorStage.Playing or EditorStage.PausedPlay or EditorStage.StartingPlay))
        {
            if (error != null) { Stage = EditorStage.Recovery; Report(Editor, error); }
            return;
        }
        bool played = Stage != EditorStage.StartingPlay && error == null;
        if (!played) playAssets = null;
        Stage = EditorStage.Returning;
        Editor.StartCoroutine(Run(Return(error, played), ex =>
        {
            if (Stage != EditorStage.Closing) Stage = EditorStage.Recovery;
            Report(Editor, ex);
        }, true));
    }

    private IEnumerator Return(Exception cause, bool played)
    {
        int current = Math.Clamp(ADOBase.controller.currentSeqID, 0, Document.Count - 1);
        bool follow = RDInput.holdingShift;
        while (projecting || entering) yield return null;
        if (Stage == EditorStage.Closing) yield break;
        scrFlash.FlashKill();
        ADOBase.conductor.KillAllSounds();
        GCS.speedTrialMode = GCS.practiceMode = GCS.editorQuickPitchedPlaying = false;
        GCS.currentSpeedTrial = Editor.playbackSpeed = 1;
        GCS.checkpointNum = 0;
        Editor.pausedInPlayMode = false;
        Editor.inStrictlyEditingMode = true;
        Editor.autoFailed = false;
        try
        {
            if (Runtime.HasAttempt && pool.Slots[0] && pool.Slots[1]) ResetGame();
            else playAssets = null;
        }
        catch (Exception ex) { cause ??= ex; }
        finally
        {
            ADOBase.controller.paused = true;
            Time.timeScale = 0f;
            ADOBase.conductor.gameObject.SetActive(false);
            // Setup callbacks can restore temporary floor changes while the old proxies are still pinned.
            try { Configure(); }
            finally { Runtime.StopAttempt(); }
        }
        GCS.filteredEvent = Editor.filteredEventType = filter;
        Exception failure = null;
        EditImpact impact = default;
        yield return Document.Project(false, Clock(false), lifetime.Token, result => impact = result, ex => failure = ex);
        if (Stage == EditorStage.Closing) yield break;
        if (failure != null) throw failure;
        Editor.controlsTip.enabled = false;
        Editor.buttonAuto.interactable = Editor.buttonNoFail.interactable = Editor.buttonUnlockKeyLimiter.interactable = true;
        Editor.buttonUnlockKeyLimiter.gameObject.SetActive(Persistence.showUnlockKeyLimiterButton);
        Editor.buttonNoFail.gameObject.SetActive(!RDC.noHud);
        Editor.editorDifficultySelector.gameObject.SetActive(!RDC.noHud);
        Editor.autoImage.gameObject.SetActive(!RDC.noHud);
        Editor.editorDifficultySelector.SetChangeable(true);
        Cursor.visible = cursor;
        scrCamera.instance.SetupRTCam(false);
        Editor.camUserSizeMultiplier = scrCamera.instance.userSizeMultiplier = multiplier;
        Editor.camera.transform.DOKill();
        // The stock switch slides to the tile where play stopped, from the place where the reset put the camera.
        played &= cause == null;
        var from = Editor.camera.transform.position;
        Editor.camera.transform.SetPositionAndRotation(played ? new Vector3(from.x, from.y, -10) : position, rotation);
        Editor.camera.orthographicSize = zoom;
        game.decManager.ShowEmptyDecorations(true);
        if (cause == null && SameAssets()) playAssets.Toggle(true);
        else game.decManager.ToggleClickableBoxColliderForLevelEditor(true);
        scrUIController.instance.SetToTransparent();
        scrUIController.instance.HideEndscreenLanterns();
        ADOBase.uiController.difficultyContainer.gameObject.SetActive(false);
        ADOBase.uiController.modifiersContainer.gameObject.SetActive(false);
        ADOBase.controller.gameworld = true;
        ADOBase.controller.currentSeqID = 0;
        scrController.checkpointsUsed = 0;
        ADOBase.controller.mistakesManager.Reset();
        ADOBase.controller.maximumUsedKeys = 0;
        ADOBase.controller.endLevelInfo.endLevelType = EndLevelType.None;
        ADOBase.controller.endLevelInfo.newBestType = NewBestType.None;
        ADOBase.playerManager.deadPlayersQueue.Clear();
        if (cause == null && !lifetime.IsCancellationRequested && SameAssets())
            EditorDocument.Returned(ref impact, playAssets.Revision);
        playAssets = null;
        Publish(impact, follow ? Single(current) : saved);
        ADOBase.conductor.song.volume = volume;
        if (follow) View.Select(current, false, !played);
        if (played) View.Jump(current, .6f, Ease.OutExpo);
        Stage = EditorStage.Editing;
        if (cause != null) Report(Editor, cause);
    }
}
