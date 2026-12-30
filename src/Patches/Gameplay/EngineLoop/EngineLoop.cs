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
    private static bool changing, failed;
    private const int Steps = 3;
    private static int step;
    // Waking a worker costs more than the small culling jobs of a virtual chart save.
    private const int Workers = 2;
    private static int stockWorkers;

    internal static bool Active { get; private set; }

    internal static void Install(Harmony harmony)
    {
        failed = false;
        step = 0;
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
        step = 0;
        IdleScripts.Forget();
        if (!Active) IdleUi.Forget();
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
            // Scan during the countdown, before the first beat, and one part a frame.
            if (step < Steps && state is States.Start or States.Countdown or States.Checkpoint or States.PlayerControl)
                do Prepare(step++);
                while (step < Steps && state == States.PlayerControl);
            if (state == States.PlayerControl) Strip();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static void Prepare(int step)
    {
        switch (step)
        {
            case 0:
                // Unity goes through every script of the scene for each such search, so do it once.
                var scripts = UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None);
                IdleUi.Prepare(scripts);
                IdleScripts.Prepare(scripts);
                break;
            case 1:
                CameraChain.Prepare();
                break;
            case 2:
                FilterChain.Prepare();
                SmoothPlanets.Prepare();
                Chain.Prepare();
                break;
        }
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
            IdleUi.Check();
            IdleScripts.Pause();
            CoreGroup.Enter();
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
        Chain chain = null;
        var loop = source;
        loop.subSystemList = (PlayerLoopSystem[])source.subSystemList.Clone();
        for (int i = 0; i < loop.subSystemList.Length; i++)
        {
            ref var phase = ref loop.subSystemList[i];
            bool plain = phase.updateDelegate == null && phase.updateFunction == IntPtr.Zero && phase.loopConditionFunction == IntPtr.Zero;
            if (!plain) chain = null;
            if (phase.subSystemList == null) continue;
            var steps = new List<PlayerLoopSystem>(phase.subSystemList.Length + 2);
            foreach (var step in phase.subSystemList)
            {
                bool engine = step.updateDelegate == null && step.type?.Namespace == "UnityEngine.PlayerLoop";
                string name = step.type?.Name;
                if (engine && (unused.Contains(name) || noBodies && physics3D.Contains(name))) continue;
                if (step.updateDelegate != null && step.updateFunction == IntPtr.Zero && step.loopConditionFunction == IntPtr.Zero &&
                    step.subSystemList == null)
                {
                    if (chain == null) steps.Add(new PlayerLoopSystem { type = step.type, updateDelegate = (chain = new Chain()).Run });
                    chain.Add(step.updateDelegate);
                    continue;
                }
                chain = null;
                bool render = engine && name == "FinishFrameRendering";
                if (render) steps.Add(new PlayerLoopSystem { type = typeof(EngineLoop), updateDelegate = before });
                steps.Add(step);
                if (render) steps.Add(new PlayerLoopSystem { type = typeof(EngineLoop), updateDelegate = after });
                hooked |= render;
            }
            phase.subSystemList = steps.ToArray();
            if (!plain) chain = null;
        }
        return hooked ? loop : default;
    }

    // Neighbouring managed steps, also across phases, in one call from the engine. As there, an error ends only its own step.
    private sealed class Chain
    {
        // UniTask adds 32 steps that almost never have work. An empty queue leaves its step without any effect.
        private static readonly AccessTools.FieldRef<object, int>
            queued = Counter("ContinuationQueue", "actionListCount", 0x115AFEB5),
            running = Counter("PlayerLoopRunner", "tail", 0x9351C8F7);
        private readonly List<(PlayerLoopSystem.UpdateFunction Run, object Queue, AccessTools.FieldRef<object, int> Count)> steps = new();

        internal static void Prepare() => _ = queued;

        private static AccessTools.FieldRef<object, int> Counter(string type, string field, uint body)
        {
            var queue = Type.GetType($"Cysharp.Threading.Tasks.Internal.{type}, UniTask");
            var run = queue == null ? null : AccessTools.DeclaredMethod(queue, "RunCore");
            return run != null && LoadingIL.BodyHash(run) == body && RenderGuard.Exclusive(run) &&
                RenderGuard.Exclusive(AccessTools.DeclaredMethod(queue, "Run"))
                ? AccessTools.FieldRefAccess<object, int>(AccessTools.DeclaredField(queue, field)) : null;
        }

        internal void Add(PlayerLoopSystem.UpdateFunction run)
        {
            var queue = run.GetInvocationList().Length == 1 && run.Method.Name == "Run" ? run.Target : null;
            steps.Add((run, queue, queue?.GetType().FullName switch
            {
                "Cysharp.Threading.Tasks.Internal.ContinuationQueue" => queued,
                "Cysharp.Threading.Tasks.Internal.PlayerLoopRunner" => running,
                _ => null
            }));
        }

        internal void Run()
        {
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step.Count != null && step.Count(step.Queue) == 0) continue;
                try { step.Run(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }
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
            SmoothPlanets.Begin();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static void End()
    {
        SmoothPlanets.End();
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
        CoreGroup.Leave();
        if (stockWorkers != 0 && JobsUtility.JobWorkerCount == Workers) JobsUtility.JobWorkerCount = stockWorkers;
        stockWorkers = 0;
        End();
        CameraChain.Release();
        IdleUi.Release();
        // A pause keeps what the countdown found, so play goes on without another scan.
        if (step == 0) IdleUi.Forget();
        IdleScripts.Resume();
        StockScriptOpt.ForgetLabels();
    }

    private static void Fail(Exception ex)
    {
        failed = true;
        IdleScripts.Forget();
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
