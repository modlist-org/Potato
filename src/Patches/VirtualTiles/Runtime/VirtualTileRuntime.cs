using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace Potato;

internal static class VirtualTileRuntime
{
    internal static VirtualFloorStore Store { get; private set; }
    internal static VirtualFloorProxyPool Pool { get; private set; }
    internal static VirtualEventHost Events { get; private set; }
    internal static scnGame Game { get; private set; }
    internal static scrLevelMaker Maker { get; private set; }
    internal static bool Active => Store != null;
    internal static bool Owns(List<scrFloor> list) => Active && ReferenceEquals(list, Pool.Slots);
    internal static bool Live => Active && LevelLifecycle.MainThread && ReferenceEquals(Game, ADOBase.customLevel)
        && ReferenceEquals(Maker, ADOBase.lm) && Owns(Maker.listFloors) && ReferenceEquals(data, Game.levelData);
    internal static int PortalId { get; private set; }
    private static int startId;
    internal static int StartId
    {
        get => startId;
        set { if (startId != value) HitRevision++; startId = value; }
    }
    internal static int HitRevision { get; private set; }
    internal static bool Ready { get; private set; }
    internal static EditorSession Borrower { get; private set; }
    internal static bool HasAttempt => history != null || renderer != null || Events != null;
    internal static bool Running => Ready && (Borrower == null || Borrower.Stage is EditorStage.Playing or EditorStage.StartingPlay);
    internal static string Reason;
    internal static string Status => Active
        ? $"{mode}: {Store.Count:N0} floors · {Pool.Residents.Count} proxies · LOD {(renderer?.LodEngaged == true ? "on" : "off")}"
        : Reason;
    private static VirtualFloorRenderer renderer;
    private static int generation, pass, frame = -1;
    private static float appliedPitch, appliedEffect, appliedTicks;
    private static VirtualTileMode mode;
    private static LevelData data;
    private static LevelData previousData;
    private static scrLevelMaker previousMaker;
    private static List<scrFloor> previous, clone;
    private static IReadOnlyList<scrFloor> hits;
    private static float[] angles;
    private static byte[] history;
    private static readonly Dictionary<int, (int taps, float fill, float eased, Color touch)> partial = new();
    private static readonly int[] priority = new int[VirtualFloorProxyPool.WindowLimit];
    private static int priorityCount;
    private static int[] visibleHolds = new int[VirtualFloorProxyPool.HoldLimit], pendingHolds = new int[VirtualFloorProxyPool.HoldLimit];
    private static int visibleCount, pendingCount;
    private static bool collecting;
    internal static double TimeNow => Store.VisualTime(ADOBase.conductor.songposition_minusi, ADOBase.conductor.hasSongStarted);

    // Park a binding during the synchronous swap. Its document, pool and attempt stay intact until commit.
    internal static Action Park()
    {
        if (!Active) return null;
        var binding = (Game, Maker, Store, Pool, data, Borrower, Ready, PortalId, StartId, renderer, Events, history);
        Camera.onPreCull -= Draw;
        Ready = false;
        Borrower = null;
        Store = null;
        Pool = null;
        Game = null;
        Maker = null;
        data = null;
        Events = null;
        renderer = null;
        history = null;
        return () =>
        {
            (Game, Maker, Store, Pool, data, Borrower, Ready, PortalId, StartId, renderer, Events, history) = binding;
            Camera.onPreCull += Draw;
        };
    }

    internal static void Borrow(EditorSession session, VirtualFloorProxyPool pool)
    {
        Borrower = session;
        Game = session.Editor.customLevel;
        Maker = Game.levelMaker = ADOBase.lm;
        Pool = pool;
        mode = Main.Settings.VirtualTileMode;
        Rebind();
        Camera.onPreCull += Draw;
    }

    internal static void RestoreStandaloneFields()
    {
        if (Borrower != null || !Active) return;
        if (ReferenceEquals(Game.levelData, data))
        {
            Game.levelData = previousData;
            Game.levelMaker = previousMaker;
        }
        if (!Owns(Maker.listFloors)) return;
        Maker.listFloors = previous;
        Maker.PlayerHitFloors = hits;
        Maker.floorAngles = angles;
        if (Maker.lm2 && Owns(Maker.lm2.listFloorClone)) Maker.lm2.listFloorClone = clone;
    }

    internal static void Rebind()
    {
        Store = Borrower.Document.Store;
        Game.levelData = data = Borrower.Document.Facade;
        if (Store.Count != Borrower.Document.Count || Store.Angles.Length != Store.Count - 1)
            throw new InvalidOperationException("Inconsistent floor projection");
        Pool.Resize(Store.Count);
        Maker.listFloors = Maker.lm2.listFloorClone = Pool.Slots;
        Maker.floorAngles = Store.Angles;
        Maker.PlayerHitFloors = new VirtualAttachmentsBridge.HitList();
        PortalId = Store.Count - 1;
        StartId = visibleCount = pendingCount = 0;
        frame = -1;
    }

    internal static void PrepareAttempt(int start)
    {
        HitRevision++;
        Rebind();
        history = new byte[Store.Count];
        renderer = new VirtualFloorRenderer(Store, ++generation);
        StartId = start;
        VirtualEventHost.Validate(Store, data, ADOBase.conductor.song.pitch);
        Window(start);
        Pool.RefreshAll();
    }

    internal static void StopAttempt()
    {
        Ready = false;
        try
        {
            // Planet updates continue in edit mode, after the pool reuses the old checkpoint proxies.
            if (ADOBase.playerManager?.players != null)
                foreach (var player in ADOBase.playerManager.players)
                    if (player?.planetarySystem?.allPlanets != null)
                        foreach (var planet in player.planetarySystem.allPlanets)
                            if (planet && Pool.Owns(planet.currfloor)) planet.currfloor = null;
            VirtualAudioBridge.Reset();
            if (Game && Game.decManager) Game.decManager.ResetDecorationHitboxEvents();
            if (ADOBase.controller)
            {
                EditorSession.RetirePlanets(ADOBase.controller.dummyPlanets, ADOBase.controller.multiPlanetLines);
                ADOBase.controller.conditionalFloor = null;
                ADOBase.controller.ResetInputEventFfx();
            }
        }
        finally
        {
            try { Events?.Dispose(); }
            finally
            {
                Events = null;
                try { VirtualAttachmentsBridge.Clear(); }
                finally
                {
                    VirtualAttachmentsBridge.ReleaseIndex();
                    var attempt = renderer;
                    renderer = null;
                    history = null;
                    partial.Clear();
                    try { attempt?.Dispose(); }
                    finally { Pool.ResetGeneration(Borrower?.Stage == EditorStage.Returning); }
                }
            }
        }
    }

    internal static void Open(scnGame game, LevelData level, VirtualFloorStore store)
    {
        Game = game;
        Maker = ADOBase.lm;
        data = level;
        previousData = game.levelData;
        previousMaker = game.levelMaker;
        previous = Maker.listFloors;
        clone = Maker.lm2.listFloorClone;
        angles = Maker.floorAngles;
        hits = Maker.PlayerHitFloors;
        mode = Main.Settings.VirtualTileMode;
        visibleCount = pendingCount = 0;
        frame = -1;
        history = new byte[store.Count];
        Pool = new VirtualFloorProxyPool(store.Count, Maker);
        Store = store;
        Game.levelData = level;
        Game.levelMaker = Maker;
        Maker.listFloors = Maker.lm2.listFloorClone = Pool.Slots;
        Maker.floorAngles = store.Angles;
        Maker.PlayerHitFloors = new VirtualAttachmentsBridge.HitList();
        renderer = new VirtualFloorRenderer(Store, ++generation);
        Camera.onPreCull += Draw;
    }

    internal static void Path()
    {
        if (Borrower != null) return;
        Ready = false;
        visibleCount = 0;
        Events?.Dispose();
        Events = null;
        VirtualAttachmentsBridge.Clear();
        Store.BuildPath(ADOBase.controller.tileSize);
        Store.SetGameWorld(ADOBase.controller.gameworld);
        Maker.floorAngles = Store.Angles;
        PortalId = Store.Count - 1;
        StartId = 0;
        Pool.RefreshAll();
        Window(0);
    }

    internal static void Apply()
    {
        if (Borrower != null && (Borrower.Stage != EditorStage.StartingPlay || Events != null)) return;
        if (Events != null)
        {
            Game.decManager.ResetDecorationHitboxEvents();
            Events.Dispose();
            Events = null;
            VirtualAttachmentsBridge.Clear();
        }
        var c = ADOBase.conductor;
        float pitch = appliedPitch = c.song.pitch;
        float effect = appliedEffect = EffectPitch(pitch);
        appliedTicks = c.adjustedCountdownTicks;
        if (Borrower == null)
        {
            Store.SetHitboxTags(Game.decManager?.hitboxEventTagDecorations.Keys);
            Store.Apply(data.bpm, pitch, effect, c.adjustedCountdownTicks, c.crotchetAtStart);
        }
        Maker.highestBPM = Store.HighestBPM;
        Game.highestBPM = Store.HighestEffectBPM;
        foreach (scrPlayer player in ADOBase.playerManager) player.planetarySystem.maxPlanetColors = Store.MaxPlanets;
        ffxFlashPlus.legacyFlash = data.legacyFlash;
        ffxCameraPlus.legacyRelativeTo = data.legacyCamRelativeTo;
        var scheme = scrVfx.instance.currentColourScheme;
        scheme.colourText = data.defaultTextColor;
        scheme.colourTextShadow = data.defaultTextShadowColor;
        VirtualAttachmentsBridge.Bind(pitch);
        Practice();
        Pool.RefreshAll();
        Events = new VirtualEventHost();
        Events.Build(data, effect);
        VirtualAttachmentsBridge.Grids();
        renderer.Rebuild(++generation);
        Ready = true;
        VirtualAttachmentsBridge.SyncHolds();
    }

    private static float EffectPitch(float pitch) =>
        pitch * (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying ? GCS.currentSpeedTrial : 1);

    internal static void ImportTiming()
    {
        var c = ADOBase.conductor;
        if (!Store.ImportTiming(Pool.Residents, c.adjustedCountdownTicks, c.crotchetAtStart)) return;
        Store.ResetBursts();
        Maker.highestBPM = Store.HighestBPM;
        Pool.RefreshAll();
        Events.RefreshTimes();
        renderer.RefreshBounds();
    }

    internal static void RetimeIfNeeded()
    {
        var c = ADOBase.conductor;
        if (c.song.pitch == appliedPitch && EffectPitch(c.song.pitch) == appliedEffect &&
            c.adjustedCountdownTicks == appliedTicks) return;
        Ready = false;
        Apply();
        Maker.DrawMultiPlanet(true);
    }

    internal static void Practice()
    {
        int old = PortalId;
        PortalId = GCS.practiceMode ? (int)Math.Clamp((long)GCS.checkpointNum + GCS.practiceLength, 0, Store.Count - 1)
            : Store.Count - 1;
        if (old != PortalId && Pool.Slots[old] is scrFloor f)
        {
            Pool.Refresh(old);
            if (!f.isCustomPortal)
                foreach (var p in f.GetComponentsInChildren<scrPortalParticles>()) UnityEngine.Object.Destroy(p.gameObject);
        }
        Window(Math.Clamp(GCS.checkpointNum, 0, Store.Count - 1));
        Pool.Refresh(PortalId);
        foreach (var floor in Pool.Residents)
            if (floor.checkIsPortal && !floor.GetComponentInChildren<scrPortalParticles>(true))
                floor.SpawnPortalParticles();
    }

    internal static void ResetAttempt()
    {
        if (!Active || Borrower != null) return;
        HitRevision++;
        Array.Clear(history, 0, history.Length);
        partial.Clear();
        visibleCount = 0;
        StartId = 0;
        VirtualAudioBridge.Reset();
        Events?.Reset();
        VirtualAttachmentsBridge.ReleaseGrid();
        renderer?.ResetAttempt();
        Pool.ResetAttempt();
    }

    internal static void Close()
    {
        if (Borrower != null) { Borrower.Dispose(); return; }
        if (!Active) return;
        Camera.onPreCull -= Draw;
        Ready = false;
        var store = Store;
        try
        {
            VirtualAudioBridge.Reset();
            if (Game && Game.decManager) Game.decManager.ResetDecorationHitboxEvents();
            if (ADOBase.controller)
            {
                if (Pool.Owns(ADOBase.controller.conditionalFloor)) ADOBase.controller.conditionalFloor = null;
                ADOBase.controller.ResetInputEventFfx();
            }
            try { Events?.Dispose(); }
            finally { VirtualAttachmentsBridge.Clear(); }
        }
        finally
        {
            if (Game && Maker) RestoreStandaloneFields();
            try { renderer?.Dispose(); }
            finally
            {
                try { Pool.Clear(); }
                finally
                {
                    VirtualAttachmentsBridge.ReleaseIndex();
                    Store = null;
                    store.Dispose();
                    renderer = null;
                    Events = null;
                    Pool = null;
                    previousData = data = null;
                    Game = null;
                    previousMaker = Maker = null;
                    previous = clone = null;
                    hits = null;
                    angles = null;
                    history = null;
                    partial.Clear();
                }
            }
        }
    }

    internal static void Abort(Exception error)
    {
        Main.Error(Reason = "Virtual Tiles: " + error);
        if (Borrower != null) { Borrower.ReturnToEdit(error); return; }
        if (ADOBase.controller) ADOBase.controller.paused = true;
        try { Close(); }
        finally { UnityEngine.SceneManagement.SceneManager.LoadScene("scnCLS"); }
    }

    internal static void Frame()
    {
        var c = ADOBase.conductor;
        var ctrl = ADOBase.controller;
        var tracker = scrVfxPlus.instance.vTrackerFloat;
        float now = Time.time;
        // Time.time loses precision in a long session.
        Store.SetFrame(TimeNow, now, Time.timeAsDouble, c.song.pitch, scrConductor.calibration_i,
            tracker ? tracker.output : 0, ctrl.currentSeqID, ctrl.paused);
    }

    private static void Draw(Camera camera)
    {
        if (Borrower != null && !Ready)
        {
            if (Live && camera == Borrower.Editor.camera && Borrower.CanDraw)
            {
                int current = Time.frameCount;
                if (frame != current) { frame = current; pass = 0; }
                try { Borrower.View.Draw(camera, current, pass++); }
                catch (Exception ex) { Abort(ex); }
            }
            return;
        }
        if (!Ready || !Live || camera != scrCamera.instance.camobj) return;
        int now = Time.frameCount;
        if (frame != now) { frame = now; pass = 0; }
        collecting = pass == 0 && Store.Holds.Count > 0;
        pendingCount = 0;
        try
        {
            renderer.Draw(camera, TimeNow, now, pass++);
        }
        catch (Exception ex) { Abort(ex); return; }
        finally { collecting = false; }
        if (pass != 1 || visibleCount == 0 && pendingCount == 0) return;
        if (visibleCount == pendingCount && SameHolds()) return;
        (visibleHolds, pendingHolds) = (pendingHolds, visibleHolds);
        visibleCount = pendingCount;
        Window(ADOBase.controller.currentSeqID);

        static bool SameHolds()
        {
            for (int i = 0; i < visibleCount; i++) if (visibleHolds[i] != pendingHolds[i]) return false;
            return true;
        }
    }

    internal static Texture Texture(int id) => (uint)id < Store.Textures.Count &&
        Game.imgHolder.customTextures.TryGetValue(Store.Textures[id], out var t) ? t.texture : null;

    internal static Sprite Sprite(int id) => (uint)id < Store.Textures.Count &&
        Game.imgHolder.customSprites.TryGetValue(Store.Textures[id], out var t) ? t.sprite : null;

    internal static void Land(int start, int end, HitMargin grade)
    {
        VirtualGameplayStep.FillRun(history.AsSpan(start + 1, end - start), (byte)(128 | (int)grade));
        HitRevision++;
        // Evicting a crossed resident must not overwrite the new history with its pre-hit state.
        if (end - start < Pool.Residents.Count)
        {
            for (int i = start + 1; i <= end; i++)
                if (Pool.Slots[i] is scrFloor resident) Restore(resident);
            return;
        }
        foreach (var f in Pool.Residents)
            if (f.seqID > start && f.seqID <= end) Restore(f);
    }

    internal static void Capture(scrFloor floor)
    {
        if (Borrower != null && !Ready) return;
        int id = floor.seqID;
        byte hit = (byte)((floor.hasLit ? 128 : 0) | (int)floor.grade);
        if (history[id] != hit) HitRevision++;
        history[id] = hit;
        if (floor.tapsNeeded > 1 || floor.holdLength >= 0)
            partial[id] = (floor.tapsSoFar, floor.holdCompletion, floor.holdCompletionEased, floor.holdRenderer ? floor.holdRenderer.touchColor : Touch(id));
    }

    // The colour of the planet that filled a hold. A hold that comes back on screen keeps it.
    internal static Color Touch(int id) => partial.TryGetValue(id, out var state) ? state.touch : default;

    internal static void Restore(scrFloor floor)
    {
        if (Borrower != null && history == null)
        {
            floor.hasLit = false;
            floor.grade = default;
            floor.tapsSoFar = 0;
            floor.holdCompletion = floor.holdCompletionEased = 0;
            return;
        }
        int id = floor.seqID;
        floor.grade = (HitMargin)(history[id] & 127);
        floor.hasLit = id <= StartId || history[id] >= 128;
        (int taps, float fill, float eased, Color touch) state = default;
        if (partial.Count != 0) partial.TryGetValue(id, out state);
        floor.tapsSoFar = state.taps > 0 ? state.taps : history[id] >= 128 ? 1 : 0;
        floor.holdCompletion = state.fill;
        floor.holdCompletionEased = state.eased;
    }

    // Placement and sticky decorations need only the transform, never hit or hold bookkeeping.
    internal static ref readonly TilePose DecorationPose(int id)
    {
        id = Math.Clamp(id, 0, Store.Count - 1);
        bool editing = Borrower != null && history == null;
        return ref Pool.Decoration(id, editing ? double.NegativeInfinity : Ready ? TimeNow : 0, editing);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void SampleEditor(int id, out FloorSample f, out TilePose p)
    {
        Borrower.Document.ReadEditor(id, GCS.filteredEvent, out var visual);
        f = visual.Floor;
        p = visual.Pose;
    }

    private static int floorTop;
    internal static void Sample(int id, double songTime, out FloorSample f, out TilePose p)
    {
        if (Borrower != null && history == null) { SampleEditor(id, out f, out p); return; }
        Store.ReadSample(id, songTime, out f, out p);
        if (collecting && f.HoldLength >= 0)
            pendingCount = Collect(pendingHolds, pendingCount, id, Shown(id, f, p));
        if (f.IsPortal || id == PortalId && Store.Count > 1)
        {
            f.IsPortal = id == PortalId;
            f.Destination = f.IsPortal ? Portal.EndOfLevel : default;
            if (!p.CustomIcon) p.Icon = f.IsPortal ? FloorIcon.Portal : FloorIcon.None;
        }
        var floor = Pool.Slots[id];
        bool lit = id <= StartId || history[id] >= 128 || floor != null && floor.hasLit;
        var style = scrVfx.instance.tileFlashStyle;
        bool glow = !p.DisableGlow && (style == TileFlashStyle.AlwaysOn || lit && style != TileFlashStyle.AlwaysBlack);
        p.Top &= glow;
        p.Bottom &= glow;
        if (lit && style == TileFlashStyle.MoveToTopLayer) p.SortingLayerId = floorTop != 0 ? floorTop : floorTop = SortingLayer.NameToID("FloorTop");
        if (f.TapsNeeded > 1 || f.HoldLength >= 0)
        {
            partial.TryGetValue(id, out var state);
            if (floor != null) state = (floor.tapsSoFar, floor.holdCompletion, floor.holdCompletionEased, default);
            f.TapsNeeded = Math.Max(1, f.TapsNeeded - state.taps);
            if (floor && state.taps > 0) p.FlashColor = floor.floorRenderer.material.GetFloat("_FlashColor");
        }
        if (f.FreeRoam) p.Body = false;
    }

    // Every hold on screen needs a proxy to be drawn. Those nearby are only prepared, so a few are enough.
    internal static int Collect(int[] holds, int count, int id, bool shown)
    {
        if (count < (shown ? holds.Length : 16) && (count == 0 || holds[count - 1] != id)) holds[count++] = id;
        return count;
    }

    // A hold reaches from its tile to the next one, so it can show while both are off screen.
    private static bool Shown(int id, in FloorSample f, in TilePose p)
    {
        var frustum = renderer.EditorTree.Frustum;
        var reach = new Vector3(3, 3, 3);
        if (!frustum.Outside(p.Position - reach, p.Position + reach)) return true;
        if (id + 1 >= Store.Count) return false;
        Store.Read(id + 1, out var next);
        var end = p.Position + next.StartPos - f.StartPos;
        return !frustum.Outside(Vector3.Min(p.Position, end) - reach, Vector3.Max(p.Position, end) + reach);
    }

    private static void Add(int id)
    {
        if ((uint)id >= Store.Count) return;
        for (int i = 0; i < priorityCount; i++) if (priority[i] == id) return;
        if (priorityCount == priority.Length) throw new InvalidOperationException("Virtual floor priority budget");
        priority[priorityCount++] = id;
    }

    private static void Around(int id)
    {
        if ((uint)id >= Store.Count) return;
        Add(id); Add(id - 1); Add(id + 1); Add(id - 2);
        for (int i = 2; i <= 9; i++) Add(id + i);
        Add(VirtualAttachmentsBridge.NextTransition(id));
    }

    private static void Priorities(int focus, bool replaced)
    {
        priorityCount = 0;
        Around(focus);
        Add(focus - 3);
        if (!replaced && ADOBase.playerManager?.players != null)
            foreach (var player in ADOBase.playerManager.players)
            {
                var system = player?.planetarySystem;
                if (system?.planetList == null) continue;
                foreach (var planet in system.planetList)
                {
                    if (!planet || !Pool.Owns(planet.currfloor)) continue;
                    // The chosen and previous planet's full lookahead is already covered.
                    int id = planet.currfloor.seqID;
                    if (id != focus && id != focus - 1) Around(id);
                }
            }
        Add(0); Add(1); Add(Store.Count - 1); Add(Store.Count - 2);
        Add(PortalId); Add(PortalId - 1); Add(PortalId + 1);
        if (GCS.checkpointNum != focus) Around(GCS.checkpointNum);
        for (int i = 3; i <= 5; i++) Add(GCS.checkpointNum - i);
        Add(StartId);
        var c = ADOBase.controller;
        if (Pool.Owns(c.firstFloor)) Add(c.firstFloor.seqID);
        if (Pool.Owns(c.conditionalFloor)) Add(c.conditionalFloor.seqID);
    }

    internal static int CopyPriorityIds(int[] destination)
    {
        Priorities(ADOBase.controller.currentSeqID, false);
        int count = Math.Min(priorityCount, destination.Length);
        Array.Copy(priority, destination, count);
        return count;
    }

    private static bool Sliding(int focus, bool replaced)
    {
        // The checkpoint window ends at 9 and the portal pair starts at Count - 2.
        if (!Running || focus < 13 || focus + 9 >= Store.Count - 2 || visibleCount != 0 ||
            GCS.checkpointNum != 0 || StartId != 0 || PortalId != Store.Count - 1 ||
            VirtualAttachmentsBridge.NextTransition(focus) is >= 0 and var change && change <= focus + 9) return false;
        var ctrl = ADOBase.controller;
        if (Pool.Owns(ctrl.conditionalFloor) || Pool.Owns(ctrl.firstFloor) && ctrl.firstFloor.seqID > 1) return false;
        var players = ADOBase.playerManager?.players;
        if (players?.Length != 1 || players[0]?.planetarySystem?.planetList is not { Count: 2 } planets) return false;
        if (replaced) return true;
        foreach (var planet in planets)
        {
            if (!planet || !Pool.Owns(planet.currfloor)) return false;
            int id = planet.currfloor.seqID;
            if (id != focus && id != focus - 1) return false;
        }
        return true;
    }

    // One simulation call can land several tiles, but only the last position is visible.
    // Stock reads at most a few tiles past a landing, and the window holds nine.
    private static int windowFocus = -1, deferred = -1;
    private static bool simulating;
    internal static void BeginSimulation() => simulating = true;
    internal static void EndSimulation()
    {
        simulating = false;
        if (deferred >= 0 && Live && Running) Window(deferred);
        deferred = -1;
    }

    internal static void LandWindow(int focus)
    {
        if (simulating && windowFocus >= 0 && focus >= windowFocus && focus - windowFocus <= 4) deferred = focus;
        else Window(focus);
    }

    // replaced: the caller moves every planet to the new window before anything reads its floor.
    internal static void Window(int focus, bool replaced = false)
    {
        windowFocus = focus;
        deferred = -1;
        bool sliding = Sliding(focus, replaced);
        if (sliding && Pool.Slide(focus))
        {
            if (Pool.HoldsChanged) VirtualAttachmentsBridge.SyncHolds();
            return;
        }
        Priorities(focus, replaced);
        // Reserve interaction slots before adding discretionary hold geometry discovered during culling.
        for (int i = 0; i < visibleCount && priorityCount <= priority.Length - 3; i++)
        {
            int id = visibleHolds[i];
            if ((uint)id >= Store.Count) continue;
            // The pool skips repeated ids.
            if (id > 0) priority[priorityCount++] = id - 1;
            priority[priorityCount++] = id;
            if (id + 1 < Store.Count) priority[priorityCount++] = id + 1;
        }
        Pool.GameplayWindow(priority, priorityCount, sliding ? focus : -1);
        if (Ready && Pool.HoldsChanged) VirtualAttachmentsBridge.SyncHolds();
    }
}
