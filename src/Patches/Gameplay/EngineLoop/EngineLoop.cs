using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.LowLevel;

namespace Potato;

// Runs a shorter player loop while a chart plays. Installed by DOTweenBatchAndHudHandlesModule.
internal static class EngineLoop
{
    // Physics2D, Video, UnityWebRequest, UI Toolkit, Director and Analytics stay: the game or another mod can use them mid-chart.
    private static readonly HashSet<string> unused = new()
    {
        "XREarlyUpdate", "XRUpdate", "XRFixedUpdate", "XRPostLateUpdate", "XRPreEndFrame", "ARCoreUpdate", "UpdateKinect",
        "DeliverIosPlatformEvents", "ExecuteGameCenterCallbacks", "PollPlayerConnection", "AIUpdate", "AIUpdatePostScript",
        "WindUpdate", "EnlightenRuntimeUpdate", "UpdateLightProbeProxyVolumes", "SendMouseEvents"
    };
    private static readonly HashSet<string> physics3D = new()
    {
        "PhysicsResetInterpolatedTransformPosition", "PhysicsFixedUpdate", "PhysicsClothFixedUpdate", "PhysicsUpdate",
        "PhysicsClothUpdate", "PhysicsLateUpdate", "PhysicsSkinnedClothBeginUpdate", "PhysicsSkinnedClothFinishUpdate"
    };

    private static readonly AccessTools.FieldRef<scrController> controller =
        AccessTools.StaticFieldRefAccess<scrController>(AccessTools.Field(typeof(scrController), "_instance"));
    private static PlayerLoopSystem original;
    private static bool prepared, changing, failed;
    // Waking a worker costs more than the small culling jobs of a virtual chart save.
    private const int Workers = 2;
    private static int stockWorkers;

    internal static bool Active { get; private set; }

    internal static void Install(Harmony harmony)
    {
        failed = prepared = false;
        static HarmonyMethod Hook(string name) => new(typeof(EngineLoop), name) { priority = Priority.First };
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCamera), "Update", Type.EmptyTypes), prefix: Hook(nameof(Enter)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(PlayerLoop), nameof(PlayerLoop.GetCurrentPlayerLoop)), prefix: Hook(nameof(ForeignRead)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(PlayerLoop), nameof(PlayerLoop.SetPlayerLoop)), prefix: Hook(nameof(ForeignWrite)));
        IdleUi.Install(harmony);
        IdleScripts.Install(harmony);
        Main.RenderRestoreHook -= Restore;
        Main.RenderRestoreHook += Restore;
    }

    internal static void Reset()
    {
        prepared = false;
        if (RenderGuard.Active<DOTweenBatchAndHudHandlesModule>()) return;
        Restore();
        Main.RenderRestoreHook -= Restore;
    }

    private static bool Attempt(out States state)
    {
        state = States.None;
        var c = controller();
        var game = scnGame.instance;
        if (!c || !game || !c.gameworld || c.paused || game.isLoading || Time.captureDeltaTime != 0) return false;
        state = c.state;
        var editor = scnEditor.instance;
        return editor ? editor.playMode : GCS.internalLevelName == null && !GCS.loadCustomFromBundle;
    }

    private static void Enter()
    {
        if (Active || failed || !Attempt(out var state)) return;
        try
        {
            // Scan during the countdown, before the first beat.
            if (!prepared && state is States.Start or States.Countdown or States.Checkpoint or States.PlayerControl)
            {
                prepared = true;
                IdleUi.Prepare();
                CameraChain.Prepare();
                FilterChain.Prepare();
            }
            if (state == States.PlayerControl) Strip();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static void Strip()
    {
        changing = true;
        try
        {
            original = PlayerLoop.GetCurrentPlayerLoop();
            var loop = Build(original, !UnityEngine.Object.FindAnyObjectByType<Rigidbody>(), Begin, End);
            if (loop.subSystemList == null) { failed = true; return; }
            PlayerLoop.SetPlayerLoop(loop);
            Active = true;
            IdleScripts.Pause();
            int workers = JobsUtility.JobWorkerCount;
            // Physical floors are real renderers, and culling them does fill every worker.
            if (workers > Workers && VirtualTileRuntime.Ready)
            {
                stockWorkers = workers;
                JobsUtility.JobWorkerCount = Workers;
            }
        }
        finally { changing = false; }
    }

    // Copies every level it changes, so the original stays valid. Returns default without a render step to hook.
    internal static PlayerLoopSystem Build(in PlayerLoopSystem source, bool noBodies,
        PlayerLoopSystem.UpdateFunction before, PlayerLoopSystem.UpdateFunction after)
    {
        bool hooked = false;
        var loop = source;
        loop.subSystemList = (PlayerLoopSystem[])source.subSystemList.Clone();
        for (int i = 0; i < loop.subSystemList.Length; i++)
        {
            ref var phase = ref loop.subSystemList[i];
            if (phase.subSystemList == null) continue;
            var steps = new List<PlayerLoopSystem>(phase.subSystemList.Length + 2);
            foreach (var step in phase.subSystemList)
            {
                bool engine = step.updateDelegate == null && step.type?.Namespace == "UnityEngine.PlayerLoop";
                string name = step.type?.Name;
                if (engine && (unused.Contains(name) || noBodies && physics3D.Contains(name))) continue;
                bool render = engine && name == "FinishFrameRendering";
                if (render) steps.Add(new PlayerLoopSystem { type = typeof(EngineLoop), updateDelegate = before });
                steps.Add(step);
                if (render) steps.Add(new PlayerLoopSystem { type = typeof(EngineLoop), updateDelegate = after });
                hooked |= render;
            }
            phase.subSystemList = steps.ToArray();
        }
        return hooked ? loop : default;
    }

    // After every script and canvas, so a pause or level exit is undone before the next frame starts.
    private static void Begin()
    {
        if (!Active) return;
        try
        {
            if (!Attempt(out var state) || state != States.PlayerControl) { Restore(); return; }
            IdleUi.BeforeGui();
            CameraChain.Begin();
            FilterChain.Begin();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static void End()
    {
        CameraChain.End();
        FilterChain.End();
    }

    internal static void Restore()
    {
        if (!Active) return;
        Release();
        changing = true;
        try { PlayerLoop.SetPlayerLoop(original); }
        finally { changing = false; }
    }

    private static void Release()
    {
        Active = false;
        if (stockWorkers != 0 && JobsUtility.JobWorkerCount == Workers) JobsUtility.JobWorkerCount = stockWorkers;
        stockWorkers = 0;
        End();
        CameraChain.Release();
        IdleUi.Release();
        IdleScripts.Resume();
        StockScriptOpt.ForgetLabels();
    }

    private static void Fail(Exception ex)
    {
        failed = true;
        Restore();
        Main.Warn($"Engine loop left stock: {ex}");
    }

    // Another mod edits the full loop, never the short one. The next frame shortens its result.
    private static void ForeignRead()
    {
        if (!changing) Restore();
    }

    private static void ForeignWrite()
    {
        if (!changing && Active) Release();
    }
}
