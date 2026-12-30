using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace Potato;

public sealed class GcStutterManagerModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.GcAndResourceSweepOpt);
    public bool IsEnabled(PotatoSettings settings) => settings.GcAndResourceSweepOpt;

    private static AsyncOperation pending;
    private static scnGame scene;
    private static bool manual, loading, sliceUnsupported;
    private static int attemptedGeneration = -1;
    private static long baseline;
    private static double started;
    private static bool conflict = true;
    private static bool floorCacheHooked;
    private static readonly AccessTools.FieldRef<scrController, Material> controllerLineMat =
        AccessTools.FieldRefAccess<scrController, Material>("lineMaterial");
    private static readonly AccessTools.FieldRef<PauseMenu, RenderTexture> pausePlanetsRt =
        AccessTools.FieldRefAccess<PauseMenu, RenderTexture>("pausePlanetsRenderTexture");
    private static readonly AccessTools.FieldRef<PauseMenu, TakeScreenshot> pauseScreenshot =
        AccessTools.FieldRefAccess<PauseMenu, TakeScreenshot>("takeScreenshot");
    private static readonly AccessTools.FieldRef<PauseMenu, PracticeTimeline> pauseTimeline =
        AccessTools.FieldRefAccess<PauseMenu, PracticeTimeline>("practiceTimeline");
    private static readonly AccessTools.FieldRef<TakeScreenshot, RenderTexture> screenshotRt =
        AccessTools.FieldRefAccess<TakeScreenshot, RenderTexture>("blurredTexture");
    private static readonly AccessTools.FieldRef<TakeScreenshot, Material> screenshotMat =
        AccessTools.FieldRefAccess<TakeScreenshot, Material>("mat");
    private static readonly AccessTools.FieldRef<TakeScreenshot, bool> screenshotSetup =
        AccessTools.FieldRefAccess<TakeScreenshot, bool>("setup");
    private static readonly AccessTools.FieldRef<PracticeTimeline, bool> timelineInit =
        AccessTools.FieldRefAccess<PracticeTimeline, bool>("initialized");
    private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> cameraRt =
        AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
    private static readonly AccessTools.FieldRef<scrCamera, MeshRenderer> cameraQuad =
        AccessTools.FieldRefAccess<scrCamera, MeshRenderer>("camQuadMesh");
    private static readonly AccessTools.FieldRef<scrLevelMaker, Material> levelHoldMat =
        AccessTools.FieldRefAccess<scrLevelMaker, Material>("holdMaterial");
    private static readonly AccessTools.FieldRef<scrLevelMaker, List<GameObject>> levelHoldGos =
        AccessTools.FieldRefAccess<scrLevelMaker, List<GameObject>>("holdGOs");
    // Another mod sets the collector itself. A hook in scnGame stops only the work of this module.
    internal static bool HasConflict { get; private set; } = true;

    internal static void CheckOwners()
    {
        conflict = HasConflict = true;
        try { conflict = HasForeignGc(); }
        catch (Exception e) { Main.Warn($"Cannot verify GC ownership: {e.Message}"); }
        if (HasConflict) GcPace.End();
        if (conflict) Restore();
    }

    private static bool HasForeignGc()
    {
        bool collector = false, scene = false;
        foreach (var method in Harmony.GetAllPatchedMethods())
        {
            bool direct = method.DeclaringType == typeof(GarbageCollector) || method.DeclaringType == typeof(GC);
            if (!direct && !(method.DeclaringType == typeof(scnGame) && method.Name is "LoadLevel" or "Update") ||
                RenderGuard.Exclusive(method)) continue;
            if (direct) collector = true;
            else scene = true;
        }
        HasConflict = collector;
        return collector || scene;
    }

    public void OnResetCaches()
    {
        Restore();
        pending = null;
        scene = null;
        if (floorCacheHooked && Main.Context?.Registry.Applied.Count == 0)
        {
            floorCacheHooked = false;
            SceneManager.sceneUnloaded -= PruneFloorMeshCache;
        }
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Patch(string name) => new(typeof(GcStutterManagerModule), name);
        void Prefix(Type type, string target, string name) =>
            harmony.Patch(AccessTools.DeclaredMethod(type, target), prefix: Patch(name));
        var game = typeof(scnGame);
        harmony.Patch(AccessTools.DeclaredMethod(game, "Awake"), transpiler: Patch(nameof(Sweep)));
        harmony.Patch(AccessTools.DeclaredMethod(game, "LoadLevel"), prefix: Patch(nameof(BeginLoad)), transpiler: Patch(nameof(Sweep)));
        Prefix(typeof(AudioManager), "FlushData", nameof(Flushing));
        Prefix(typeof(AudioManager), "UnloadAllAddressableAudio", nameof(UnloadingAudio));
        Prefix(typeof(TextureManager), "UnloadTexture", nameof(Invalidate));
        Prefix(typeof(TextureManager), "UnloadSprite", nameof(Invalidate));
        Prefix(game, "ResetScene", nameof(BeginLoad));
        harmony.Patch(AccessTools.DeclaredMethod(game, "OnDestroy"), prefix: Patch(nameof(Stop)), postfix: Patch(nameof(CleanScene)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCamera), "SetCustomFrameRate", new[] { typeof(bool), typeof(float) }),
            prefix: Patch(nameof(CaptureCustomFpsRt)), postfix: Patch(nameof(DestroyCustomFpsRt)));
        if (!floorCacheHooked)
        {
            floorCacheHooked = true;
            SceneManager.sceneUnloaded += PruneFloorMeshCache;
        }
        Prefix(typeof(scrConductor), "StartMusic", nameof(Stop));
        harmony.Patch(AccessTools.DeclaredMethod(game, "Update"), postfix: Patch(nameof(Tick)), finalizer: Patch(nameof(Failed)));
        if (!ctx.Settings.ExperimentalDeferGcInPlay) return;
        Prefix(typeof(scrController), "set_paused", nameof(Pause));
        Prefix(typeof(scrController), "OnPlayerDied", nameof(Restore));
        Prefix(typeof(scrController), "FailAction", nameof(Restore));
        Prefix(typeof(scrController), "Fail2Action", nameof(Restore));
        Prefix(typeof(scrController), "Won_Enter", nameof(Restore));
        Prefix(typeof(scrController), "OnLandOnPortal", nameof(Restore));
        Prefix(typeof(scrPlanet), "Die", nameof(Restore));
    }

    private static void BeginLoad()
    {
        Restore();
        CheckOwners();
        loading = true;
    }

    private static void Stop()
    {
        loading = false;
        Restore();
    }

    private static void CaptureCustomFpsRt(scrCamera __instance, bool enable, out RenderTexture __state)
    {
        __state = null;
        if (enable || !__instance) return;
        var quad = cameraQuad(__instance);
        var mat = quad ? quad.sharedMaterial : null;
        if (mat && mat.mainTexture is RenderTexture rt && rt && rt != cameraRt(__instance)) __state = rt;
    }

    private static void DestroyCustomFpsRt(scrCamera __instance, RenderTexture __state)
    {
        if (__state && (!__instance || __state != cameraRt(__instance))) UnityEngine.Object.Destroy(__state);
    }

    // PauseMenu, TakeScreenshot, PracticeTimeline, scrCamera, scrLevelMaker and scrController have no OnDestroy, leaking scene RTs, textures and materials.
    private static void CleanScene(scnGame __instance)
    {
        if (!__instance) return;
        var targetScene = __instance.gameObject.scene;
        var cam = scrCamera.instance;
        if (cam && cam.gameObject.scene == targetScene)
        {
            ref var rt = ref cameraRt(cam);
            var quad = cameraQuad(cam);
            var quadMat = quad ? quad.sharedMaterial : null;
            if (quadMat && quadMat.mainTexture is RenderTexture snap && snap && snap != rt)
            {
                quadMat.mainTexture = null;
                snap.Release();
                UnityEngine.Object.Destroy(snap);
            }
            if (rt)
            {
                if (cam.Bgcamstatic && cam.Bgcamstatic.targetTexture == rt) cam.Bgcamstatic.targetTexture = null;
                if (cam.BGcam && cam.BGcam.targetTexture == rt) cam.BGcam.targetTexture = null;
                if (cam.camobj && cam.camobj.targetTexture == rt) cam.camobj.targetTexture = null;
                if (quadMat && quadMat.mainTexture == rt) quadMat.mainTexture = null;
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                rt = null;
            }
        }
        var lm = ADOBase.lm;
        if (lm && lm.gameObject.scene == targetScene)
        {
            HoldRendererDirtyCacheModule.ReleaseHolds(levelHoldGos(lm), levelHoldMat(lm));
            ref var hMat = ref levelHoldMat(lm);
            if (hMat) UnityEngine.Object.Destroy(hMat);
            hMat = null;
        }
        var controller = ADOBase.controller;
        if (!controller || controller.gameObject.scene != targetScene) return;
        ref var lineMat = ref controllerLineMat(controller);
        if (lineMat) UnityEngine.Object.Destroy(lineMat);
        lineMat = null;
        var menu = controller.pauseMenu;
        if (!menu) return;
        ref var planetsRt = ref pausePlanetsRt(menu);
        if (planetsRt)
        {
            if (scrCamera.instance && scrCamera.instance.PausePlanetsCam && scrCamera.instance.PausePlanetsCam.targetTexture == planetsRt)
                scrCamera.instance.PausePlanetsCam.targetTexture = null;
            planetsRt.Release();
            UnityEngine.Object.Destroy(planetsRt);
            planetsRt = null;
        }
        ref var shot = ref pauseScreenshot(menu);
        if (shot != null)
        {
            ref var blur = ref screenshotRt(shot);
            if (blur) { blur.Release(); UnityEngine.Object.Destroy(blur); blur = null; }
            ref var mat = ref screenshotMat(shot);
            if (mat) { UnityEngine.Object.Destroy(mat); mat = null; }
            screenshotSetup(shot) = false;
            shot = null;
        }
        var timeline = pauseTimeline(menu);
        if (timeline)
        {
            if (timeline.waveRaw && timeline.waveRaw.texture is Texture2D wave && wave && wave.name == "Waveform")
            {
                timeline.waveRaw.texture = null;
                UnityEngine.Object.Destroy(wave);
            }
            if (timelineInit(timeline) && timeline.waveMaterial)
            {
                UnityEngine.Object.Destroy(timeline.waveMaterial);
                timeline.waveMaterial = null;
            }
        }
    }

    // FloorMesh.cache grows across every chart played and never destroys unused Meshes.
    private static void PruneFloorMeshCache(Scene _)
    {
        var cache = FloorMesh.cache;
        if (cache == null || cache.Count <= 4096) return;
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fm in UnityEngine.Object.FindObjectsByType<FloorMesh>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (fm && fm.cacheKey != null) live.Add(fm.cacheKey);
        List<string> stale = null;
        foreach (var pair in cache)
            if (!live.Contains(pair.Key)) (stale ??= new()).Add(pair.Key);
        if (stale == null) return;
        foreach (string key in stale)
        {
            if (cache.Remove(key, out var entry) && entry?.mesh) UnityEngine.Object.Destroy(entry.mesh);
        }
    }

    private static void Invalidate() => pending = null;

    private static void Flushing(AudioManager __instance)
    {
        if (__instance.audioLib.Count != 0 || __instance.musicTracks.Count != 0 || __instance.liveSources.Count != 0 ||
            __instance.reusableSources.Count != 0 || __instance.rdMP3Streams.Count != 0) Invalidate();
    }

    private static void UnloadingAudio(AudioManager __instance)
    {
        if (__instance.audioLibHandles.Count != 0) Invalidate();
    }

    private static IEnumerable<CodeInstruction> Sweep(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase __originalMethod)
    {
        var unload = AccessTools.Method(typeof(Resources), nameof(Resources.UnloadUnusedAssets));
        foreach (var code in instructions)
        {
            if (code.Calls(unload))
                code.operand = AccessTools.Method(typeof(GcStutterManagerModule),
                    __originalMethod.Name == "Awake" ? nameof(FirstSweep) : nameof(LoadSweep));
            yield return code;
        }
    }

    private static AsyncOperation FirstSweep()
    {
        BeginLoad();
        scene = ADOBase.isScnGame && !ADOBase.isLevelEditor ? scnGame.instance : null;
        var operation = Resources.UnloadUnusedAssets();
        pending = scene != null ? operation : null;
        return operation;
    }

    private static AsyncOperation LoadSweep()
    {
        GcPace.Loaded();
        var operation = pending;
        pending = null;
        if (operation != null && scene == scnGame.instance && ADOBase.isScnGame && !ADOBase.isLevelEditor &&
            scene.isLoading && !operation.isDone) return operation;
        return Resources.UnloadUnusedAssets();
    }

    private static void Tick(scnGame __instance)
    {
        try
        {
            var settings = Main.Settings;
            if (!manual && !settings.ExperimentalDeferGcInPlay && !(loading && settings.EnableGcLoadingSlice)) return;
            if (!ADOBase.isScnGame || ADOBase.isLevelEditor || __instance != scnGame.instance || !Application.isFocused)
            {
                Restore();
                return;
            }
            if (!settings.GcAndResourceSweepOpt) { Restore(); return; }
            if (conflict) { Restore(); return; }
            var controller = ADOBase.controller;
            var conductor = ADOBase.conductor;
            if (!controller || !conductor || controller.paused || AudioListener.pause)
            {
                Restore();
                return;
            }
            if (__instance.isLoading)
            {
                Restore();
                if (loading && settings.EnableGcLoadingSlice && !sliceUnsupported && !conductor.hasSongStarted &&
                    controller.stateMachine.GetState() is States.None or States.Start && (!conductor.song || !conductor.song.isPlaying))
                    Slice();
                return;
            }
            loading = false;
            if (!settings.ExperimentalDeferGcInPlay || controller.state != States.PlayerControl ||
                !conductor.hasSongStarted || !conductor.song || !conductor.song.isPlaying || !controller.isActiveAndEnabled)
            {
                Restore();
                return;
            }
            if (manual)
            {
                if (Time.realtimeSinceStartupAsDouble - started >= 15d || GC.GetTotalMemory(false) - baseline >= 32L * 1024 * 1024 ||
                    GarbageCollector.GCMode != GarbageCollector.Mode.Manual) Restore();
                return;
            }
            // A watchdog trip must not re-arm manual mode on the next frame.
            if (attemptedGeneration == LevelLifecycle.LevelGeneration) return;
            attemptedGeneration = LevelLifecycle.LevelGeneration;
            CheckOwners();
            if (conflict) return;
            if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled) return;
            baseline = GC.GetTotalMemory(false);
            started = Time.realtimeSinceStartupAsDouble;
            manual = true;
            Application.focusChanged += Focus;
            Application.quitting += Restore;
            Application.logMessageReceived += Log;
            Application.onBeforeRender += CheckScene;
            SceneManager.sceneUnloaded += Unloaded;
            GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
        }
        catch (Exception ex)
        {
            Restore();
            attemptedGeneration = LevelLifecycle.LevelGeneration;
            loading = false;
            Main.Warn($"GC watchdog stopped: {ex.Message}");
        }
    }

    private static void Slice()
    {
        try
        {
            if (GarbageCollector.isIncremental && GarbageCollector.GCMode == GarbageCollector.Mode.Enabled)
                GarbageCollector.CollectIncremental(250_000UL);
        }
        catch (Exception)
        {
            sliceUnsupported = true;
            throw;
        }
    }

    private static void Pause(bool value) { if (value) Restore(); }
    private static void Focus(bool focused) { if (!focused) Restore(); }
    private static void Unloaded(Scene _) => Restore();
    private static void Failed(Exception __exception) { if (__exception != null) Restore(); }
    private static void CheckScene()
    {
        // A disabled scene component no longer receives Update.
        if (!scnGame.instance || !scnGame.instance.isActiveAndEnabled) Restore();
    }
    private static void Log(string message, string stack, LogType type)
    {
        if (type == LogType.Exception || type == LogType.Error) Restore();
    }

    private static void Restore()
    {
        if (!manual) return;
        if (GarbageCollector.GCMode == GarbageCollector.Mode.Manual)
            GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
        manual = false;
        Application.focusChanged -= Focus;
        Application.quitting -= Restore;
        Application.logMessageReceived -= Log;
        Application.onBeforeRender -= CheckScene;
        SceneManager.sceneUnloaded -= Unloaded;
    }
}
