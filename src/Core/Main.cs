using System;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;
using ModEntry = UnityModManagerNet.UnityModManager.ModEntry;

namespace Potato;

public static class Main
{
    public static PotatoContext Context { get; private set; }
    public static PotatoSettings Settings => Context.Settings;
    public static event Action RenderRestoreHook;
    private static ModEntry mod;
    private static bool active;
    private static bool pendingChanges;
    private static bool showExperimental;
    private static bool checkOwners;
    private static float nextRefresh;
    private static string timing;
    private static string rendering;
    private static string hitches;
    private static readonly AccessTools.FieldRef<scrController> controller =
        AccessTools.StaticFieldRefAccess<scrController>(AccessTools.Field(typeof(scrController), "_instance"));
    private static bool Playing => controller() && controller().currentState == States.PlayerControl &&
        ADOBase.conductor && ADOBase.conductor.hasSongStarted;

    public static bool Load(ModEntry entry)
    {
        mod = entry;
        try
        {
            Context = new PotatoContext(entry, UnityModManager.ModSettings.Load<PotatoSettings>(entry));
            PotatoHitsoundPremixer.PremixerEnabled = Settings.UseHitsoundPremixer;
            Settings.FilterResolutionScale = FilterGpuPassModule.NormalizeScale(Settings.FilterResolutionScale);
            ShaderPropertyIds.Initialize();
            Context.Registry.RegisterAllModules();
            entry.OnToggle = OnToggle;
            entry.OnGUI = OnGUI;
            entry.OnSaveGUI = e => Settings.Save(e);
            entry.OnUpdate = OnUpdate;
            return true;
        }
        catch (Exception ex)
        {
            Error($"Load failed: {ex}");
            return false;
        }
    }

    private static bool OnToggle(ModEntry entry, bool enabled)
    {
        PotatoHitsoundPremixer.PremixerEnabled = Settings.UseHitsoundPremixer;
        if (enabled == active && !pendingChanges) return true;
        if (VirtualTileRuntime.Active || VirtualEditor.Busy) return false;
        if (enabled && entry != null && Playing) { pendingChanges = true; return true; }
        pendingChanges = false;
        try
        {
            if (active) Unpatch();
            active = false;
            if (enabled)
            {
                Context.Registry.ApplyEnabled(Context);
                if (entry != null)
                {
                    UnityModManager.toggleModsListen += ModToggled;
                    Application.focusChanged += FocusChanged;
                }
                checkOwners = true;
                ResetSampling();
                active = true;
                Log($"{Context.Registry.Applied.Count} modules, {Context.Registry.PatchCount} patches active.");
            }
            return true;
        }
        catch (Exception ex)
        {
            Error($"Toggle failed: {ex}");
            if (!active)
            {
                try { Unpatch(); }
                catch (Exception cleanup) { Error($"Cleanup failed: {cleanup}"); }
            }
            return false;
        }
    }

    internal static void RestoreRendering() => RenderRestoreHook?.Invoke();

    private static void Unpatch()
    {
        TelemetryOverlay.Clear();
        if (mod != null)
        {
            UnityModManager.toggleModsListen -= ModToggled;
            Application.focusChanged -= FocusChanged;
        }
        try { RenderRestoreHook?.Invoke(); }
        catch (Exception ex) { Error($"Render restore failed: {ex}"); }
        finally { Context.Registry.UnpatchAll(); }
    }

    private static void ModToggled(ModEntry entry, bool result) => checkOwners = true;
    private static void FocusChanged(bool focused) => PotatoStats.BreakInterval();

    private static void OnUpdate(ModEntry entry, float dt)
    {
        if (pendingChanges && !Playing && !(VirtualTileRuntime.Active || VirtualEditor.Busy)) OnToggle(entry, true);
        if (!active) return;
        if (checkOwners)
        {
            checkOwners = false;
            Context.Registry.AttachRenderer();
            LevelLifecycle.RefreshOwners();
        }
        if (!Settings.EnableTelemetry) { TelemetryOverlay.Clear(); return; }
        PotatoStats.Sample(Time.unscaledDeltaTime);
        if (Settings.EnableTelemetryOverlay)
        {
            RefreshTelemetry();
            TelemetryOverlay.Show(timing);
        }
        else TelemetryOverlay.Clear();
        var c = controller();
        // Editor Play leaves the controller disabled, so currentState stays stale. The state machine is live.
        if (!Settings.RecordHitchTiles || !Application.isFocused || !c || c.stateMachine?.GetState() is not States.PlayerControl ||
            c.paused || AudioListener.pause || !ADOBase.conductor || !ADOBase.conductor.hasSongStarted ||
            !ADOBase.conductor.song || !ADOBase.conductor.song.isPlaying)
        {
            PotatoStats.BreakInterval();
            return;
        }
        var players = ADOBase.playerManager;
        var floor = players && players.players is { Length: > 0 } && c.playerOne != null &&
            c.planetarySystem != null && c.chosenPlanet ? c.currFloor : null;
        if (PotatoStats.SampleTile(System.Diagnostics.Stopwatch.GetTimestamp(), floor ? floor.seqID : -1, LevelLifecycle.LevelGeneration))
            hitches = null;
    }

    private static bool Toggle(string label, out bool next, ReadOnlySpan<bool> flags)
    {
        bool all = true, any = false;
        foreach (bool flag in flags)
        {
            all &= flag;
            any |= flag;
        }
        return Toggle(any != all ? label + " (mixed)" : label, out next, all);
    }

    private static bool Toggle(string label, out bool next, bool current)
    {
        next = GUILayout.Toggle(current, label);
        if (next == current) return false;
        pendingChanges = true;
        return true;
    }

    private static void OnGUI(ModEntry entry)
    {
        var registry = Context.Registry;
        GUILayout.BeginHorizontal();
        GUILayout.Label($"Potato v{entry.Info.Version}   |   {(active ? "Active" : "Inactive")}: " +
                        $"{registry.Applied.Count} modules / {registry.PatchCount} patches");
        if (registry.Failures.Count > 0) GUILayout.Label($"Warning: {registry.Failures.Count} failed");
        if (GUILayout.Button("Reset Defaults", GUILayout.ExpandWidth(false)))
        {
            Context.Settings = new PotatoSettings();
            PotatoHitsoundPremixer.PremixerEnabled = Settings.UseHitsoundPremixer;
            pendingChanges = true;
            ResetSampling();
        }
        GUILayout.EndHorizontal();

        var s = Settings;
        if (Toggle("Loading & Editor Optimization", out bool on, stackalloc[] { s.VfxScrubCompaction, s.MultiPlanetSeekIndex,
            s.DecorationBuildQuadFix, s.PrepVfxAndEventsFast, s.FastJsonAndDecode, s.EditorSnapshotAndBatch,
            s.CachePropertyEnums, s.PoolChartKeys, s.GuardBrokenSprites, s.ReleaseClosedEditor }))
            s.VfxScrubCompaction = s.MultiPlanetSeekIndex = s.DecorationBuildQuadFix = s.PrepVfxAndEventsFast =
                s.FastJsonAndDecode = s.EditorSnapshotAndBatch = s.CachePropertyEnums = s.PoolChartKeys =
                s.GuardBrokenSprites = s.ReleaseClosedEditor = on;
        bool enabled = GUI.enabled;
        GUI.enabled = enabled && s.FastJsonAndDecode;
        s.CompressTextures = GUILayout.Toggle(s.CompressTextures, "    Compress chart images (BC3) — Uses less video memory, slightly lossy. Applies when a level is opened.");
        GUI.enabled = enabled;

        GUILayout.BeginHorizontal();
        if (Toggle("Gameplay & Audio Optimization", out on, stackalloc[] { s.VolumeTrackZeroAlloc, s.HoldRendererDirtyCache,
            s.DOTweenBatchAndHudHandles, s.BeatAndFloorFastPath, s.InputAndPlayerZeroAlloc, s.AudioAndHitsoundOpt,
            s.PreloadBuiltInSounds, s.SkipIdleBeatListeners }))
            s.VolumeTrackZeroAlloc = s.HoldRendererDirtyCache = s.DOTweenBatchAndHudHandles = s.BeatAndFloorFastPath =
                s.InputAndPlayerZeroAlloc = s.AudioAndHitsoundOpt = s.PreloadBuiltInSounds = s.SkipIdleBeatListeners = on;
        GUI.enabled = enabled && s.AudioAndHitsoundOpt;
        s.UseHitsoundPremixer = GUILayout.Toggle(s.UseHitsoundPremixer, "Hitsound Premixer");
        PotatoHitsoundPremixer.PremixerEnabled = s.UseHitsoundPremixer;
        GUI.enabled = enabled && s.InputAndPlayerZeroAlloc;
        s.DisableRewired = GUILayout.Toggle(s.DisableRewired, "Always disable Rewired (disables gamepads)");
        GUI.enabled = enabled;
        GUILayout.EndHorizontal();

        if (Toggle("Rendering & GPU Optimization", out on, stackalloc[] { s.AlphaMaskObbZeroAlloc, s.DecorationRuntimeFastPath,
            s.FilterReflectionAndBlitFix, s.MaskCompositeCache, s.DecorationFilterPingPong, s.EliminateNoneBlendGrabPass,
            s.FilterPropertyIds, s.ExtraFilterLifetimeFix, s.DecorationMeshChunks, s.SharedRenderMaterials,
            s.RenderCulling, s.FloorMeshChunks, s.ReuseTextMeasurements, s.CacheFilterResets, s.FastMoveTagLookup }))
            s.AlphaMaskObbZeroAlloc = s.DecorationRuntimeFastPath = s.FilterReflectionAndBlitFix = s.MaskCompositeCache =
                s.DecorationFilterPingPong = s.EliminateNoneBlendGrabPass = s.FilterPropertyIds = s.ExtraFilterLifetimeFix =
                s.DecorationMeshChunks = s.SharedRenderMaterials = s.RenderCulling = s.FloorMeshChunks =
                s.ReuseTextMeasurements = s.CacheFilterResets = s.FastMoveTagLookup = on;

        if (Toggle("Stutter & GC Control", out on, stackalloc[] { s.GcAndResourceSweepOpt, s.EnableGcLoadingSlice }))
            s.GcAndResourceSweepOpt = s.EnableGcLoadingSlice = on;

        GUI.enabled = enabled && !(VirtualTileRuntime.Active || VirtualEditor.Busy);
        if (Toggle("Virtual Tiles", out on, s.VirtualTileMode == VirtualTileMode.On))
            s.VirtualTileMode = on ? VirtualTileMode.On : VirtualTileMode.Off;
        GUI.enabled = enabled;
        if (VirtualTileRuntime.Status is string status) GUILayout.Label(status);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Filter Resolution");
        ScaleButton(1f, "100% (Native)", "[100% (Native)]");
        ScaleButton(0.75f, "75%", "[75%]");
        ScaleButton(0.5f, "50%", "[50%]");
        GUILayout.EndHorizontal();

        if (Toggle("Performance Stats", out on, stackalloc[] { s.EnableTelemetry, s.RenderTelemetry, s.RecordHitchTiles }))
        {
            s.EnableTelemetry = s.RenderTelemetry = s.RecordHitchTiles = on;
            ResetSampling();
        }
        if (s.EnableTelemetry)
        {
            s.EnableTelemetryOverlay = GUILayout.Toggle(s.EnableTelemetryOverlay, "    On-Screen Overlay");
            RefreshTelemetry();
            GUILayout.Label(timing);
            if (rendering != null) GUILayout.Label(rendering);
            if (s.RecordHitchTiles) GUILayout.Label(hitches ??= PotatoStats.WorstTiles());
        }

        if (GUILayout.Button(showExperimental ? "Experimental (Advanced) ▾" : "Experimental (Advanced) ▸"))
            showExperimental = !showExperimental;
        if (showExperimental)
        {
            if (Toggle("Experimental Defer GC in Gameplay — May increase memory use.", out on, s.ExperimentalDeferGcInPlay))
                s.ExperimentalDeferGcInPlay = on;
            if (Toggle("Parallel Editor Picking — May affect selection on large maps.", out on, s.BulkEditorPicking))
                s.BulkEditorPicking = on;
            if (Toggle("Prewarm Recolor Meshes — Adds load time; skipped with custom geometry hooks.", out on, s.PrewarmRecolorMeshes))
                s.PrewarmRecolorMeshes = on;
            if (Toggle("Custom FPS Camera Trace / Dedupe — Checks only; may slow rendering.", out on,
                stackalloc[] { s.TraceCameraPasses, s.SuppressDuplicateCameraPasses }))
                s.TraceCameraPasses = s.SuppressDuplicateCameraPasses = on;
        }
        if (pendingChanges && (VirtualTileRuntime.Active || VirtualEditor.Busy)) GUILayout.Label("Patch changes will apply after leaving the level.");
        else if (pendingChanges && Playing) GUILayout.Label("Patch changes will apply when playback stops.");
    }

    private static void ScaleButton(float scale, string label, string selectedLabel)
    {
        bool selected = Settings.FilterResolutionScale == scale;
        if (!GUILayout.Button(selected ? selectedLabel : label) || selected) return;
        Settings.FilterResolutionScale = scale;
        pendingChanges = true;
    }

    private static void ResetSampling()
    {
        PotatoStats.ResetSampling();
        hitches = null;
        nextRefresh = 0;
    }

    private static void RefreshTelemetry()
    {
        float now = Time.realtimeSinceStartup;
        if (now < nextRefresh) return;
        nextRefresh = now + 0.25f;
        hitches = null;
        rendering = active && Settings.RenderTelemetry ? RenderTelemetryModule.Snapshot() : null;
        PotatoStats.GetFrameTimes(out float avg, out float p95, out float p99, out float max);
        timing = $"{(avg > 0 ? 1000f / avg : 0):F0} FPS   |   Frame (ms): avg {avg:F2}   p95 {p95:F2}   p99 {p99:F2}   max {max:F2}   |   GC 0/1/2: " +
                 $"{PotatoStats.Collections(0)}/{PotatoStats.Collections(1)}/{PotatoStats.Collections(2)}";
    }

    public static void Log(string message) => mod?.Logger?.Log(message);
    public static void Warn(string message) => mod?.Logger?.Warning(message);
    public static void Error(string message) => mod?.Logger?.Error(message);
}
