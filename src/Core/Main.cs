using System;
using System.Collections.Generic;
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
    private static bool showLossy, showExperimental, showWarnings = true;
    private static readonly List<string> warnings = new();
    private static string[] visibleWarnings = Array.Empty<string>();
    private static bool checkOwners;
    private static float nextRefresh;
    private static string timing;
    private static string rendering;
    private static string hitches;
    private static readonly AccessTools.FieldRef<scrController> controller =
        AccessTools.StaticFieldRefAccess<scrController>(AccessTools.Field(typeof(scrController), "_instance"));
    // Editor Play leaves the controller disabled, so currentState stays stale there.
    private static bool Playing => controller() && (scnEditor.instance
        ? scnEditor.instance.playMode
        : controller().currentState == States.PlayerControl && ADOBase.conductor && ADOBase.conductor.hasSongStarted);

    public static bool Load(ModEntry entry)
    {
        mod = entry;
        try
        {
            NativeCodec.Folder = entry.Path;
            Context = new PotatoContext(entry, UnityModManager.ModSettings.Load<PotatoSettings>(entry));
            Settings.Upgrade();
            PotatoHitsoundPremixer.PremixerEnabled = Settings.UseHitsoundPremixer;
            PotatoHitsoundPremixer.PlayEveryEnabled = Settings.PlayEveryHitsound;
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
        PotatoHitsoundPremixer.PlayEveryEnabled = Settings.PlayEveryHitsound;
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
        finally { GcPace.End(); Context.Registry.UnpatchAll(); }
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
        JitPrewarm.Tick(controller());
        GcPace.Tick(controller());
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

    private static Texture2D logo;
    private static GUIStyle brandTitle;

    private static Texture2D LoadLogo()
    {
        using var stream = typeof(Main).Assembly.GetManifestResourceStream("Potato.logo.png");
        if (stream == null) return null;
        using var reader = new System.IO.BinaryReader(stream);
        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        if (texture.LoadImage(reader.ReadBytes((int)stream.Length), true)) return texture;
        UnityEngine.Object.Destroy(texture);
        return null;
    }

    private static void OnGUI(ModEntry entry)
    {
        var registry = Context.Registry;
        GUILayout.Space(10);
        GUILayout.BeginHorizontal();
        logo ??= LoadLogo();
        if (logo)
        {
            GUI.DrawTexture(GUILayoutUtility.GetRect(80, 80, GUILayout.ExpandWidth(false)), logo, ScaleMode.ScaleToFit);
            GUILayout.Space(14);
        }
        GUILayout.BeginVertical(GUILayout.MinHeight(80), GUILayout.ExpandHeight(false));
        GUILayout.FlexibleSpace();
        brandTitle ??= new GUIStyle(GUI.skin.label) { fontSize = 34, fontStyle = FontStyle.Bold, fixedHeight = 0 };
        GUILayout.Label("Potato", brandTitle);
        GUILayout.Label($"v{entry.Info.Version}   |   {(active ? "Active" : "Inactive")}: " +
                        $"{registry.Applied.Count} modules / {registry.PatchCount} patches");
        if (registry.Failures.Count > 0) GUILayout.Label($"Warning: {registry.Failures.Count} failed");
        GUILayout.FlexibleSpace();
        GUILayout.EndVertical();
        GUILayout.FlexibleSpace();
        GUILayout.BeginVertical(GUILayout.Height(80));
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Reset Defaults", GUILayout.ExpandWidth(false)))
        {
            Context.Settings = new PotatoSettings();
            PotatoHitsoundPremixer.PremixerEnabled = Settings.UseHitsoundPremixer;
            PotatoHitsoundPremixer.PlayEveryEnabled = Settings.PlayEveryHitsound;
            pendingChanges = true;
            ResetSampling();
        }
        GUILayout.FlexibleSpace();
        GUILayout.EndVertical();
        GUILayout.EndHorizontal();
        GUILayout.Space(12);

        foreach (var failure in registry.Failures)
            GUILayout.Label($"Disabled {failure.Key.Id}: {failure.Value}");
        // Keep the same controls between Unity's layout and repaint, even if a worker reports a fallback.
        if (Event.current.type == EventType.Layout) visibleWarnings = WarningSnapshot();
        if (visibleWarnings.Length > 0)
        {
            if (GUILayout.Button($"Fallbacks & warnings this session ({visibleWarnings.Length}) {(showWarnings ? "▾" : "▸")}"))
                showWarnings = !showWarnings;
            if (showWarnings)
                for (int i = visibleWarnings.Length - 1; i >= 0; i--) GUILayout.Label("• " + visibleWarnings[i]);
        }

        var s = Settings;
        if (Toggle("Loading & Editor Optimization", out bool on, stackalloc[] { s.VfxScrubCompaction, s.MultiPlanetSeekIndex,
            s.DecorationBuildQuadFix, s.PrepVfxAndEventsFast, s.FastJsonAndDecode, s.EditorSnapshotAndBatch,
            s.CachePropertyEnums, s.PoolChartKeys, s.GuardBrokenSprites, s.ReleaseClosedEditor }))
            s.VfxScrubCompaction = s.MultiPlanetSeekIndex = s.DecorationBuildQuadFix = s.PrepVfxAndEventsFast =
                s.FastJsonAndDecode = s.EditorSnapshotAndBatch = s.CachePropertyEnums = s.PoolChartKeys =
                s.GuardBrokenSprites = s.ReleaseClosedEditor = on;
        bool enabled = GUI.enabled;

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

        GUI.enabled = enabled && s.DOTweenBatchAndHudHandles;
        s.SmoothPlanets = GUILayout.Toggle(s.SmoothPlanets, "    Smooth planet movement — Evens out the small jumps of the song clock on screen. Judgement does not change. Not on holds.");
        GUI.enabled = enabled && s.AudioAndHitsoundOpt && s.UseHitsoundPremixer;
        s.PlayEveryHitsound = GUILayout.Toggle(s.PlayEveryHitsound, "    Play Every Hitsound — Convolve every scheduled hit without polyphony drops.");
        PotatoHitsoundPremixer.PlayEveryEnabled = s.PlayEveryHitsound;
        GUI.enabled = enabled;

        if (Toggle("Rendering & GPU Optimization", out on, stackalloc[] { s.DecorationRuntimeFastPath, s.FilterReflectionAndBlitFix,
            s.FilterPropertyIds, s.ExtraFilterLifetimeFix, s.RenderCulling, s.ReuseTextMeasurements, s.CacheFilterResets, s.FastMoveTagLookup }))
            s.DecorationRuntimeFastPath = s.FilterReflectionAndBlitFix = s.FilterPropertyIds = s.ExtraFilterLifetimeFix =
                s.RenderCulling = s.ReuseTextMeasurements = s.CacheFilterResets = s.FastMoveTagLookup = on;
        GUI.enabled = enabled && s.FilterPropertyIds;
        s.RestIdleFilters = GUILayout.Toggle(s.RestIdleFilters, "    Skip filters that change nothing — Less work for the graphics card while a chart keeps a filter on at zero.");
        s.PrewarmFilters = GUILayout.Toggle(s.PrewarmFilters, "    Prepare filters before the level starts — No stall when a filter first appears. The first start of a level may take longer.");
        s.FastMotionBlur = GUILayout.Toggle(s.FastMotionBlur, "    Faster motion blur — Enabled after a pixel-exact GPU check.");
        GUI.enabled = enabled;

        if (Toggle("Stutter & GC Control", out on, stackalloc[] { s.GcAndResourceSweepOpt, s.EnableGcLoadingSlice }))
            s.GcAndResourceSweepOpt = s.EnableGcLoadingSlice = on;
        s.PrewarmCode = GUILayout.Toggle(s.PrewarmCode, "Prepare code outside of play — Fewer stalls in the first play after the game starts.");

        GUI.enabled = enabled && !(VirtualTileRuntime.Active || VirtualEditor.Busy);
        if (Toggle("Virtual Tiles", out on, s.VirtualTileMode == VirtualTileMode.On))
            s.VirtualTileMode = on ? VirtualTileMode.On : VirtualTileMode.Off;
        GUI.enabled = enabled && s.VirtualTileMode == VirtualTileMode.On;
        s.InterleaveNativeImages = GUILayout.Toggle(s.InterleaveNativeImages, "    Batch images beside native images, masks and text — More images in one draw. Applies when a level is opened.");
        GUI.enabled = enabled;
        if (VirtualTileRuntime.Status is string status) GUILayout.Label(status);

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

        if (GUILayout.Button(showLossy ? "May change how the picture looks ▾" : "May change how the picture looks ▸"))
            showLossy = !showLossy;
        if (showLossy)
        {
            GUI.enabled = enabled && s.FastJsonAndDecode;
            s.CompressTextures = GUILayout.Toggle(s.CompressTextures, "Compress chart images (BC7) — A quarter of the video memory, much higher FPS in charts with many images. Colours may differ slightly. Applies when a level is opened.");
            GUI.enabled = enabled && s.FilterPropertyIds;
            s.FastMovieBlur = GUILayout.Toggle(s.FastMovieBlur, "Faster Movie blur — Fewer texture reads. Colours may differ slightly.");
            GUI.enabled = enabled && s.VirtualTileMode == VirtualTileMode.On;
            s.DrawFilledParts = GUILayout.Toggle(s.DrawFilledParts, "Draw only the filled parts of large images — Higher FPS where a chart lays many outlines on top of each other. Colours may differ slightly. Applies when a level is opened.");
            GUI.enabled = enabled && s.FilterReflectionAndBlitFix;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Filter Resolution — Below 100%, glow and tilt filters get blurrier.");
            ScaleButton(1f, "100% (Native)", "[100% (Native)]");
            ScaleButton(0.75f, "75%", "[75%]");
            ScaleButton(0.5f, "50%", "[50%]");
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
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
    internal static string[] WarningSnapshot()
    {
        lock (warnings) return warnings.ToArray();
    }

    internal static void Record(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        int end = message.IndexOfAny(new[] { '\r', '\n' });
        if (end >= 0) message = message.Substring(0, end);
        lock (warnings)
        {
            if (warnings.Contains(message)) return;
            if (warnings.Count == 32) warnings.RemoveAt(0);
            warnings.Add(message);
        }
    }

    public static void Warn(string message)
    {
        Record(message);
        mod?.Logger?.Warning(message);
    }

    public static void Error(string message)
    {
        Record(message);
        mod?.Logger?.Error(message);
    }
}
