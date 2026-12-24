using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace Potato;

public sealed class GcStutterManagerModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.GcAndResourceSweepOpt);
    public string DisplayName => "Loading sweeps and GC watchdog";
    public string Category => "Audio & GC";
    public bool IsEnabled(PotatoSettings settings) => settings.GcAndResourceSweepOpt;

    private static AsyncOperation pending;
    private static scnGame scene;
    private static bool manual, loading, sliceUnsupported;
    private static int attemptedGeneration = -1;
    private static long baseline;
    private static double started;
    private static bool conflict = true;

    internal static void CheckOwners()
    {
        conflict = true;
        try { conflict = HasForeignGc(); }
        catch (Exception e) { Main.Warn($"Cannot verify GC ownership: {e.Message}"); }
        if (conflict) Restore();
    }

    private static bool HasForeignGc()
    {
        foreach (var method in Harmony.GetAllPatchedMethods())
        {
            if ((method.DeclaringType == typeof(GarbageCollector) || method.DeclaringType == typeof(GC) ||
                method.DeclaringType == typeof(scnGame) && method.Name is "LoadLevel" or "Update") &&
                !RenderGuard.Exclusive(method)) return true;
        }
        return false;
    }

    public void OnResetCaches()
    {
        Restore();
        pending = null;
        scene = null;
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
        Prefix(game, "OnDestroy", nameof(Stop));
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
            if (!ADOBase.isScnGame || ADOBase.isLevelEditor || __instance != scnGame.instance || !Application.isFocused)
            {
                Restore();
                return;
            }
            var settings = Main.Settings;
            if (!settings.GcAndResourceSweepOpt) { Restore(); return; }
            if (!manual && !settings.ExperimentalDeferGcInPlay && !(loading && settings.EnableGcLoadingSlice)) return;
            if (conflict) { Restore(); PotatoStats.GcVetoes++; return; }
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
            if (conflict) { PotatoStats.GcVetoes++; return; }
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
