using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// Mono compiles a method at its first call, so the first play of a session stalls where new events start.
// This compiles the likely methods a little per frame outside of play. It runs once per session.
// As after any play, a patch that comes later does not reach small methods already inlined into their callers.
internal static class JitPrewarm
{
    private const double FrameMs = 2;
    private const MethodImplAttributes NoBody = MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime |
        MethodImplAttributes.Native | MethodImplAttributes.Unmanaged;
    private static readonly string[] prefixes = { "ffx", "scr", "scn", "Planet" };
    private static IEnumerator<MethodBase> work;
    private static bool done;
    private static int count, failed;
    private static double spent;

    internal static void Tick(scrController controller)
    {
        if (done || !Main.Settings.PrewarmCode || Busy(controller)) return;
        long start = Stopwatch.GetTimestamp();
        double ms = 0;
        try
        {
            work ??= Methods().GetEnumerator();
            while (ms < FrameMs)
            {
                if (!work.MoveNext()) { done = true; break; }
                // RuntimeHelpers.PrepareMethod is empty in this Mono.
                try { work.Current.MethodHandle.GetFunctionPointer(); count++; }
                catch (Exception ex)
                {
                    if (++failed == 1) Main.Warn($"Code prewarm: compiling on demand from {work.Current.DeclaringType}.{work.Current.Name}: {ex.Message}");
                }
                ms = (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
            }
        }
        catch (Exception ex)
        {
            done = true;
            Main.Warn($"Code prewarm stopped: {ex.Message}");
        }
        spent += (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
        if (!done) return;
        work = null;
        Main.Log($"Code prewarm: {count} methods, {failed} failed, {spent:F0} ms");
    }

    // The menus also use the PlayerControl state, but outside a game world. The editor pauses the controller while editing.
    private static bool Busy(scrController c) =>
        Time.captureDeltaTime != 0 || EditorSession.Current is { Stage: not EditorStage.Editing } || ADOBase.customLevel && ADOBase.customLevel.isLoading ||
        c && c.gameworld && !c.paused && c.stateMachine?.GetState() is States.Start or States.Countdown or States.Checkpoint or States.PlayerControl;

    private static IEnumerable<MethodBase> Methods()
    {
        foreach (var assembly in new[] { typeof(JitPrewarm).Assembly, typeof(scrController).Assembly, typeof(DG.Tweening.DOTween).Assembly })
        {
            bool game = assembly == typeof(scrController).Assembly;
            foreach (var type in AccessTools.GetTypesFromAssembly(assembly))
            {
                if (type.ContainsGenericParameters || game && !Wanted(type)) continue;
                // Compiling a method also runs the static constructor of its type. In release 152 those only build values.
                foreach (var method in type.GetMethods(AccessTools.allDeclared))
                    if (!method.IsAbstract && !method.ContainsGenericParameters &&
                        (method.Attributes & MethodAttributes.PinvokeImpl) == 0 &&
                        (method.GetMethodImplementationFlags() & NoBody) == 0) yield return method;
            }
        }
    }

    private static bool Wanted(Type type)
    {
        while (type.DeclaringType != null) type = type.DeclaringType;
        return Array.Exists(prefixes, p => type.Name.StartsWith(p, StringComparison.Ordinal));
    }
}
