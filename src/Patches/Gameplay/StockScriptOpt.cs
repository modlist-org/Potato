using System;
using System.Collections.Generic;
using System.Reflection.Emit;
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
        harmony.Patch(Method<scrController>("Update"), transpiler: Patch(nameof(Combos)));
        harmony.Patch(Method<scrPortalParticles>("Refresh"), prefix: Patch(nameof(Portal)));
        harmony.Patch(Method<scrCamera>("Update"), transpiler: Patch(nameof(Turning)));
        harmony.Patch(Method<scrRing>("UpdateScale"), prefix: Patch(nameof(Ring)));
        if (RenderGuard.Exclusive(AccessTools.PropertyGetter(typeof(RDInput), nameof(RDInput.mouseScrollDelta))))
            harmony.Patch(Method<scnEditor>("Update"), transpiler: Patch(nameof(Scrolling)));
    }

    // The stock method asks for four modifier keys first.
    private static bool Combo(bool control, bool shift, KeyCode key) => Input.GetKeyDown(key) && RDEditorUtils.CheckForKeyCombo(control, shift, key);

    private static IEnumerable<CodeInstruction> Combos(IEnumerable<CodeInstruction> instructions)
    {
        var stock = AccessTools.DeclaredMethod(typeof(RDEditorUtils), nameof(RDEditorUtils.CheckForKeyCombo));
        foreach (var op in instructions)
        {
            if (op.Calls(stock)) op.operand = AccessTools.Method(typeof(StockScriptOpt), nameof(Combo));
            yield return op;
        }
    }

    // The stock method reads the planet's scale twice.
    private static bool Ring(scrRing __instance, float ___scalePercent, float ___targetScale)
    {
        float scale = __instance.planet.transform.localScale.x;
        if (scale != 0f) __instance.transform.localScale = Vector3.one * (___scalePercent * ___targetScale / scale);
        return false;
    }

    private static IEnumerable<CodeInstruction> Turning(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var angles = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.localEulerAngles));
        int i = code.FindIndex(op => op.Calls(angles)) - 2;
        if (i < 0 || !code[i + 6].Calls(angles) || !code[i + 9].LoadsField(AccessTools.Field(typeof(scrCamera), "rot")) ||
            !code[i + 11].Calls(AccessTools.PropertySetter(typeof(Transform), nameof(Transform.localEulerAngles))))
        {
            Main.Warn("scrCamera.Update: unexpected rotation, using stock");
            return code;
        }
        Replace(code, i, i + 12, code[i + 8].Clone(), code[i + 9].Clone(), CodeInstruction.Call(typeof(StockScriptOpt), nameof(Turn)));
        return code;
    }

    // The stock method converts the rotation to angles twice.
    private static void Turn(Transform camera, float angle)
    {
        var angles = camera.localEulerAngles;
        angles.z = angle;
        camera.localEulerAngles = angles;
    }

    private static scrPortalParticles portal;
    private static bool portalTrial;
    private static float portalAlpha;
    private static Color portalColor;

    // The stock method writes every renderer again each frame, and switches the icon on and off again unless it is shown.
    private static bool Portal(scrPortalParticles __instance, FloorRenderer ___floor)
    {
        var p = __instance;
        if (!EngineLoop.Active || p.disabled || !___floor)
        {
            portal = null;
            return true;
        }
        var material = ___floor.material;
        float alpha = material.HasProperty(scrFloor.ShaderProperty_Alpha) ? material.GetFloat(scrFloor.ShaderProperty_Alpha) : ___floor.color.a;
        var color = p.speedTrial ? ADOBase.gc.speedPortalColor : p.color;
        if (!ReferenceEquals(portal, p) || portalTrial != p.speedTrial || !portalAlpha.Equals(alpha) || !portalColor.Equals(color))
        {
            (portal, portalTrial, portalAlpha, portalColor) = (p, p.speedTrial, alpha, color);
            return true;
        }
        float scale = ___floor.transform.localScale.x;
        if (alpha < 1f || scale < 1f)
        {
            if (p.ps.isEmitting) p.ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        }
        else if (alpha == 1f && scale == 1f && p.ps.isStopped) p.ps.Play();
        return false;
    }

    // Only a turn of the wheel uses what the pointer is over.
    private static IEnumerable<CodeInstruction> Scrolling(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        int i = code.FindIndex(op => op.opcode == OpCodes.Isinst && Equals(op.operand, typeof(CustomStandaloneInputModule)));
        if (i < 3 || code[i - 3].opcode != OpCodes.Ldarg_0 || code[i + 3].opcode != OpCodes.Brfalse && code[i + 3].opcode != OpCodes.Brfalse_S)
        {
            Main.Warn("scnEditor.Update: unexpected scroll check, using stock");
            return code;
        }
        code.InsertRange(i - 3, new[] { CodeInstruction.Call(typeof(StockScriptOpt), nameof(Scrolled)).MoveLabelsFrom(code[i - 3]), new(OpCodes.Brfalse, code[i + 3].operand) });
        return code;
    }

    private static bool Scrolled() => Mathf.Abs(Input.mouseScrollDelta.y) > .05f;

    private static readonly System.Reflection.MethodInfo Text =
        AccessTools.DeclaredMethod(typeof(RDString), "Get", new[] { typeof(string), typeof(Dictionary<string, object>) });
    private static readonly Dictionary<string, string> labels = new();
    private static SystemLanguage language;
    private static bool gamepad;

    // Each lookup builds three strings, and two status labels are looked up every frame. At thousands of frames per
    // second that garbage starts a collection mid-chart. The original still runs once for each key.
    private static bool Label(string __0, Dictionary<string, object> __1, ref string __result, out bool __state)
    {
        __state = false;
        if (!EngineLoop.Active || __0 == null || __1 != null) return true;
        if (language != RDString.language || gamepad != ADOBase.isGamepad) ForgetLabels();
        if (labels.TryGetValue(__0, out __result)) return false;
        return __state = true;
    }

    private static void KeepLabel(string __0, string __result, bool __state)
    {
        if (__state) labels[__0] = __result;
    }

    internal static void ForgetLabels()
    {
        portal = null;
        labels.Clear();
        language = RDString.language;
        gamepad = ADOBase.isGamepad;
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
