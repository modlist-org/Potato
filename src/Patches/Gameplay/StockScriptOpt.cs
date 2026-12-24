using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using static Potato.GameplayIL;

namespace Potato;

// Stock per-frame lookups with a cheaper equivalent. Installed by DOTweenBatchAndHudHandlesModule.
// Unchanged scale and emission writes stay: Unity handles them as fast as the read a guard would need.
internal static class StockScriptOpt
{
    internal static void Apply(Harmony harmony)
    {
        static HarmonyMethod Patch(string name) => new(typeof(StockScriptOpt), name);
        var frame = Method<PlanetSprite>("LateUpdate");
        if (RenderGuard.Exclusive(frame)) harmony.Patch(frame, transpiler: Patch(nameof(FrameId)));
        if (RenderGuard.Exclusive(Text)) harmony.Patch(Text, prefix: Patch(nameof(Label)), postfix: Patch(nameof(KeepLabel)));
        harmony.Patch(Method<scrFailBar>("DidFail", typeof(bool)), transpiler: Patch(nameof(DeathStates)));
    }

    private static readonly System.Reflection.MethodInfo Text =
        AccessTools.DeclaredMethod(typeof(RDString), "Get", new[] { typeof(string), typeof(Dictionary<string, object>) });
    private static readonly Dictionary<string, string> labels = new();
    private static SystemLanguage language;

    // Each lookup builds three strings, and two status labels are looked up every frame. At thousands of frames per
    // second that garbage starts a collection mid-chart. The original still runs once for each key.
    private static bool Label(string __0, Dictionary<string, object> __1, ref string __result, out bool __state)
    {
        __state = false;
        if (!EngineLoop.Active || __0 == null || __1 != null) return true;
        if (language != RDString.language) ForgetLabels();
        if (labels.TryGetValue(__0, out __result)) return false;
        return __state = true;
    }

    private static void KeepLabel(string __0, string __result, bool __state)
    {
        if (__state) labels[__0] = __result;
    }

    internal static void ForgetLabels()
    {
        labels.Clear();
        language = RDString.language;
    }

    private static IEnumerable<CodeInstruction> FrameId(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        PropertyIds(code, 1);
        return code;
    }

    private static IEnumerable<CodeInstruction> DeathStates(IEnumerable<CodeInstruction> instructions)
    {
        Func<IEnumerable<States>, States, bool> contains = System.Linq.Enumerable.Contains;
        foreach (var op in instructions)
        {
            if (op.Calls(contains.Method)) op.operand = AccessTools.Method(typeof(StockScriptOpt), nameof(HasState));
            yield return op;
        }
    }

    private static bool HasState(States[] states, States target)
    {
        foreach (var state in states) if (state == target) return true;
        return false;
    }
}
