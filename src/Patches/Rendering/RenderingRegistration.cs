using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed partial class PatchRegistry
{
    partial void RegisterRenderingAndDecos()
    {
        Register(new AlphaMaskObbZeroAllocModule());
        Register(new DecorationRuntimeFastPathModule());
        Register(new FilterReflectionAndBlitFixModule());
        Register(new RenderTelemetryModule());
        Register(new DecorationGpuPassModule());
        Register(new FilterGpuPassModule());
        Register(new CustomFpsRenderModule());
        Register(new FilterRenderOptModule());
        RegisterRenderingBatchAndCull();
    }

    partial void RegisterRenderingBatchAndCull();
}

internal static class RenderGuard
{
    private static readonly AccessTools.FieldRef<scrController, bool> transitioning =
        AccessTools.FieldRefAccess<scrController, bool>("transitioningLevel");
    private static readonly List<MethodBase> watched = new();
    private static int mainThread, busy;
    private static bool compatible;
    private static LevelData checkedLevel;
    private static bool stockDrivers;
    internal static bool CameraFeedback { get; private set; }

    internal static bool Active<T>() where T : IPotatoModule
    {
        if (Main.Context == null) return false;
        var modules = Main.Context.Registry.Applied;
        int last = Match<T>.Last;
        if ((uint)last < (uint)modules.Count && modules[last] is T) return true;
        for (int i = 0; i < modules.Count; i++)
        {
            if (modules[i] is not T) continue;
            Match<T>.Last = i;
            return true;
        }
        return false;
    }

    // Only a hint. Active checks the entry because modules can be reordered or removed.
    private static class Match<T> { internal static int Last; }

    internal static bool Exclusive(MethodBase target)
    {
        if (target == null) return false;
        var info = Harmony.GetPatchInfo(target);
        if (info != null)
            foreach (string owner in info.Owners)
                if (owner != PatchRegistry.HarmonyId) return false;
        return true;
    }

    internal static void Watch(MethodBase target)
    {
        if (!watched.Contains(target)) watched.Add(target);
        compatible &= Exclusive(target);
    }

    internal static void CheckOwners()
    {
        compatible = true;
        foreach (var target in watched) compatible &= Exclusive(target);
    }

    internal static void Install(Harmony harmony)
    {
        var start = AccessTools.DeclaredMethod(typeof(scrCamera), "Start", Type.EmptyTypes);
        var hooks = Harmony.GetPatchInfo(start);
        if (hooks != null)
            foreach (var hook in hooks.Postfixes)
                if (hook.PatchMethod.DeclaringType == typeof(RenderGuard)) return;
        mainThread = Environment.CurrentManagedThreadId;
        checkedLevel = null;
        busy = 0;
        watched.Clear();
        compatible = true;
        HarmonyMethod Hook(string name) => new(typeof(RenderGuard), name);
        harmony.Patch(start, postfix: Hook(nameof(CheckOwners)));
        foreach (var method in new[] {
            AccessTools.DeclaredMethod(typeof(scrController), "Scrub", new[] { typeof(int), typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "ResetScene", new[] { typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "ReloadAssets", new[] { typeof(bool), typeof(bool) }),
            AccessTools.DeclaredMethod(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) })
        })
            harmony.Patch(method, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
    }

    private static void Begin(out bool __state)
    {
        PotatoStats.BreakInterval();
        __state = true;
        busy++;
        checkedLevel = null;
        DecorationGpuPassModule.Invalidate();
    }

    private static void End(bool __state)
    {
        if (__state) busy--;
    }

    private static void CheckLevel(LevelData data)
    {
        checkedLevel = data;
        stockDrivers = false;
        CameraFeedback = false;
        if (data.levelEvents == null || data.decorations == null) return;
        foreach (var ev in data.levelEvents)
        {
            if (ev == null || ev.eventType == LevelEventType.AddComponent || ev.eventType == LevelEventType.CallMethod) return;
            if (ev.eventType == LevelEventType.HallOfMirrors) CameraFeedback = true;
        }
        foreach (var ev in data.decorations)
            if (ev == null || (ev.TryGet<string>("components", out var extra) && !string.IsNullOrEmpty(extra))) return;
        stockDrivers = true;
    }

    // A chart that is running, in the game or in the editor's Play mode. False while the editor is paused, when rows can be edited.
    internal static bool Playing => ADOBase.isScnGame || ADOBase.isLevelEditor && ADOBase.customLevel &&
        ADOBase.editor.playMode && !ADOBase.controller.paused;

    // Gameplay(editor: true) stays false in the editor's Play mode, because the editor keeps scrController disabled.
    internal static bool StockPlay() => compatible && busy == 0 && Playing && !ADOBase.isInternalLevel &&
        !ADOBase.customLevel.isLoading && ADOBase.customLevel.levelData is { miscSettings: not null } data && StockLevel(data);

    private static bool StockLevel(LevelData data)
    {
        if (checkedLevel != data) CheckLevel(data);
        return stockDrivers && (!data.miscSettings.TryGet<string>("customClass", out var custom) || string.IsNullOrEmpty(custom));
    }

    internal static bool Gameplay(bool editor = false)
    {
        if (!compatible || busy != 0 || Environment.CurrentManagedThreadId != mainThread ||
            !Application.isPlaying || !(editor ? Playing : ADOBase.isScnGame) || ADOBase.isInternalLevel ||
            ADOBase.isCLS || ADOBase.isLevelSelect || ADOBase.isBundleLevel || Time.captureDeltaTime != 0) return false;
        var scene = ADOBase.customLevel;
        var c = ADOBase.controller;
        if (scene.isLoading || scene.levelData?.miscSettings == null || c == null || !c.gameworld || !c.isActiveAndEnabled ||
            c.paused || transitioning(c) || c.decorationManager == null || c.decorationManager != scrDecorationManager.instance ||
            c.camy == null || c.camy != scrCamera.instance || c.camy.camobj == null || c.camy.BGcam == null ||
            c.camy.Bgcamstatic == null || c.gameObject.scene != scene.gameObject.scene ||
            c.decorationManager.gameObject.scene != scene.gameObject.scene ||
            c.camy.gameObject.scene != scene.gameObject.scene) return false;
        return StockLevel(scene.levelData);
    }

    internal static void ResetLevel() => checkedLevel = null;
}
