using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using TMPro;
using UnityEngine;
using static Potato.GameplayIL;

namespace Potato;

public static class HudTweenHandleTracker
{
    public static void Prune<T>(List<T> handles, Func<T, bool> active)
    {
        int write = 0;
        for (int i = 0; i < handles.Count; ++i)
            if (active(handles[i])) handles[write++] = handles[i];
        handles.RemoveRange(write, handles.Count - write);
    }

    public static int KillReverse<T>(List<T> handles, bool complete, Action<T, bool> kill)
    {
        int count = handles.Count;
        for (int i = count - 1; i >= 0; --i) kill(handles[i], complete);
        handles.Clear();
        return count;
    }
}

public sealed partial class DOTweenBatchAndHudHandlesModule : IPotatoModule
{
    public string Id => nameof(DOTweenBatchAndHudHandlesModule);
    public string DisplayName => "DOTween batching and HUD handles";
    public string Category => "Gameplay & VFX";
    public bool IsEnabled(PotatoSettings settings) => settings.DOTweenBatchAndHudHandles;

    private static readonly Type Manager = typeof(DOTween).Assembly.GetType("DG.Tweening.Core.TweenManager", true);
    private static readonly AccessTools.FieldRef<Tween[]> Active = AccessTools.StaticFieldRefAccess<Tween[]>(AccessTools.Field(Manager, "_activeTweens"));
    private static readonly AccessTools.FieldRef<int> Last = AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(Manager, "_maxActiveLookupId"));
    private static readonly AccessTools.FieldRef<bool> Updating = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(Manager, "isUpdateLoop"));
    private static readonly AccessTools.FieldRef<Tween, bool> Recyclable = AccessTools.FieldRefAccess<Tween, bool>("isRecyclable");
    private static readonly AccessTools.FieldRef<Tween, bool> Sequenced = AccessTools.FieldRefAccess<Tween, bool>("isSequenced");
    private static readonly AccessTools.FieldRef<Tween, bool> AutoKill = AccessTools.FieldRefAccess<Tween, bool>("autoKill");
    private static readonly AccessTools.FieldRef<Tween, TweenCallback> StartCallback = AccessTools.FieldRefAccess<Tween, TweenCallback>("onStart");
    private static readonly AccessTools.FieldRef<Tween, EaseFunction> CustomEase = AccessTools.FieldRefAccess<Tween, EaseFunction>("customEase");

    private readonly struct Handle
    {
        internal readonly Tween tween;
        internal readonly TweenCallback complete, killed;
        internal Handle(Tween t) { tween = t; complete = t.onComplete; killed = t.onKill; }
    }

    private sealed class Group
    {
        internal readonly List<Handle> handles = new(2);
        internal bool uncertain, killing;
        internal int nextPrune = 8;
    }

    private static readonly Dictionary<object, Group> groups = new();
    private static readonly Dictionary<(SystemLanguage, HitMarginPerfectTextPreset, int, HitMargin, bool), string> labels = new();
    private static int cursor;
    private static int level;
    private static bool sized;
    private static int textFrame = -1, tickFrame = -1;
    private static scrHitTextMesh frameText;
    private static scrHitErrorMeter frameMeter;

    public void OnResetCaches()
    {
        groups.Clear();
        // Texture and decoration resets also invalidate caches during a live attempt.
        if (level != LevelLifecycle.LevelGeneration) ClearAnimations();
        level = LevelLifecycle.LevelGeneration;
        labels.Clear();
        stockUpdate = !RenderGuard.Exclusive(Method<scrHitTextMesh>("Update"));
        cursor = 0;
        EngineLoop.Reset();
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        level = LevelLifecycle.LevelGeneration;
        static HarmonyMethod Patch(string name) => new(typeof(DOTweenBatchAndHudHandlesModule), name);
        harmony.Patch(Method<scrHitTextManager>("ShowHitText", typeof(HitMargin), typeof(scrPlanet), typeof(float), typeof(int?)),
            transpiler: Patch(nameof(TextCalls)));
        harmony.Patch(Method<scnEditor>("OttoBlink"), prefix: Patch(nameof(Blink)));
        harmony.Patch(Method<scrHitTextMesh>("Init", typeof(HitMargin)), postfix: Patch(nameof(InitText)));
        harmony.Patch(Method<scrHitTextMesh>("Show", typeof(Vector3), typeof(Vector3), typeof(float), typeof(float),
            typeof(float), typeof(float), typeof(string)), transpiler: Patch(nameof(Hud)));
        stockUpdate = !RenderGuard.Exclusive(Method<scrHitTextMesh>("Update"));
        harmony.Patch(Method<scrHitTextMesh>("Update"), transpiler: Patch(nameof(Hud)));
        harmony.Patch(Method<scrHitErrorMeter>("AddHit", typeof(float), typeof(HitMargin), typeof(float),
            typeof(scrPlanet), typeof(scrFloor)), prefix: Patch(nameof(Tick)), transpiler: Patch(nameof(Hand)));
        harmony.Patch(Method<scrHitErrorMeter>("Reset"), prefix: Patch(nameof(ResetMeter)));
        harmony.Patch(Method<ErrorMeterTick>("Show", typeof(HitMargin), typeof(Color?), typeof(string), typeof(float)),
            prefix: Patch(nameof(ShowTick)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(DOTween).Assembly.GetType("DG.Tweening.Core.DOTweenComponent", true),
            "Update"), postfix: Patch(nameof(Animate)));
        harmony.Patch(Method<ffxFlashPlus>("DoFlash"), transpiler: Patch(nameof(Hud)));
        harmony.Patch(Method<scrCamera>("FlashPlus", typeof(float), typeof(Color?), typeof(Color?), typeof(bool), typeof(Ease)),
            transpiler: Patch(nameof(Hud)));

        // Observe only new slots, before DOTween can shift them below the cursor.
        harmony.Patch(AccessTools.DeclaredMethod(Manager, "ReorganizeActiveTweens", Type.EmptyTypes),
            prefix: Patch(nameof(Observe)), postfix: Patch(nameof(Compacted)));
        harmony.Patch(AccessTools.DeclaredMethod(Manager, "DespawnAll", Type.EmptyTypes), postfix: Patch(nameof(ResetCursor)));
        harmony.Patch(AccessTools.DeclaredMethod(Manager, "PurgeAll", new[] { typeof(bool) }), postfix: Patch(nameof(ResetCursor)));
        var move = Method<ffxMoveFloorPlus>("StartEffect", typeof(scrPlanet));
        ResolveAxes(harmony, move);
        harmony.Patch(move, prefix: Patch(nameof(EnterMove)), transpiler: Patch(nameof(Move)), finalizer: Patch(nameof(ExitMove)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ADOStartup), "Startup", Type.EmptyTypes), postfix: Patch(nameof(Capacity)));
        Capacity();
        FixedFrameOverhead.Apply(harmony);
        StockScriptOpt.Apply(harmony);
        EngineLoop.Install(harmony);
    }

    // Multiple hits before DOTween advances share the same deadline. Keep the native blink parity.
    private static bool Blink(scnEditor __instance, ref int ___ottoBlinkCounter, bool ___isOttoBlinking)
    {
        var timer = __instance.blinkTimer;
        if (!___isOttoBlinking || !timer.IsActive() || !timer.IsPlaying() || timer.Elapsed() != 0 ||
            timer.Duration() != ADOBase.controller.GetAutoBlinkDuration()) return true;
        int index = (RDC.auto ? 3 : 5) - (___ottoBlinkCounter++ & 1);
        __instance.autoImage.sprite = __instance.autoSprites[index];
        return false;
    }

    private static bool Combine(HitMargin margin) => margin == HitMargin.XPerfect &&
        RDC.auto && !RDC.useOldAuto && !scrController.coopMode && LevelLifecycle.MainThread;

    private static IEnumerable<CodeInstruction> TextCalls(IEnumerable<CodeInstruction> instructions)
    {
        Func<IEnumerable<scrHitTextMesh>, Func<scrHitTextMesh, bool>, scrHitTextMesh> first = System.Linq.Enumerable.FirstOrDefault;
        Func<IEnumerable<HitMargin>, HitMargin, bool> contains = System.Linq.Enumerable.Contains;
        Func<HitMargin, int, int, HitMarginPerfectTextPreset?, HitMarginTextPreset?, HitMarginColorPreset?,
            HitMarginHidePreset?, bool?, bool, string> format = RDUtils.FormatWithTextMode;
        bool stock = RenderGuard.Exclusive(format.Method);
        foreach (var op in instructions)
        {
            if (op.Calls(first.Method))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return new CodeInstruction(OpCodes.Ldarg_S, (byte)4);
                op.operand = AccessTools.Method(typeof(DOTweenBatchAndHudHandlesModule), nameof(FirstText));
            }
            else if (op.Calls(contains.Method)) op.operand = AccessTools.Method(typeof(InputAndPlayerZeroAllocModule), nameof(InputAndPlayerZeroAllocModule.HasMargin));
            else if (stock && op.Calls(format.Method)) op.operand = AccessTools.Method(typeof(DOTweenBatchAndHudHandlesModule), nameof(FormatText));
            yield return op;
        }
    }

    private static scrHitTextMesh FirstText(IEnumerable<scrHitTextMesh> pool, Func<scrHitTextMesh, bool> available,
        HitMargin margin, scrPlanet planet, int? ms)
    {
        if (pool is not scrHitTextMesh[] meshes) return System.Linq.Enumerable.FirstOrDefault(pool, available);
        bool merge = ms == 0 && Combine(margin);
        if (merge && textFrame == Time.frameCount && ReferenceEquals(framePool, meshes) &&
            frameText && !frameText.dead)
        {
            // Stock visibility checks have run. Move this frame's judgment to the latest landing.
            frameText.transform.localPosition = TextPosition(frameText) =
                planet.transform.position + ADOBase.controller.camy.transform.up;
            return null;
        }
        foreach (var mesh in meshes)
        {
            if (!available(mesh)) continue;
            if (merge)
            {
                framePool = meshes;
                frameText = mesh;
                textFrame = Time.frameCount;
            }
            return mesh;
        }
        return null;
    }

    private static string FormatText(HitMargin margin, int ms, int score, HitMarginPerfectTextPreset? perfect,
        HitMarginTextPreset? text, HitMarginColorPreset? color, HitMarginHidePreset? hide, bool? swap, bool preview)
    {
        // ShowHitText already checked visibility. Default text needs formatting only for directional color.
        if (!preview && hide == null && (text ?? Persistence.hitMarginText) == HitMarginTextPreset.Default &&
            (ms == 0 || (color ?? Persistence.hitMarginColor) == HitMarginColorPreset.Default))
            return Localized(margin, perfect ?? Persistence.hitMarginPerfectText);
        return margin.FormatWithTextMode(ms, score, perfect, text, color, hide, swap, preview);
    }

    private static bool Tick(scrHitErrorMeter __instance, float __0, HitMargin __1, float ___averageAngle)
    {
        if (__0 != 0 || ___averageAngle != 0 || !Combine(__1)) return true;
        int frame = Time.frameCount;
        if (tickFrame == frame && ReferenceEquals(frameMeter, __instance)) return false;
        frameMeter = __instance;
        tickFrame = frame;
        return true;
    }

    private static void Capacity()
    {
        if (sized || Updating() || DOTween.TotalActiveTweens() != 0 ||
            (int)AccessTools.Field(Manager, "maxTweeners").GetValue(null) != 500 ||
            (int)AccessTools.Field(Manager, "maxSequences").GetValue(null) != 50) return;
        DOTween.SetTweensCapacity(4096, 256);
        sized = true;
    }

    private static void InitText(scrHitTextMesh __instance)
    {
        Register(__instance.transform);
        Register(__instance.text);
        Register(__instance.xPerfectBorder);
    }

    private static void Register(object key)
    {
        if (key != null && !groups.ContainsKey(key)) groups.Add(key, new Group { uncertain = cursor != 0 });
    }

    private static string Localized(HitMargin margin, HitMarginPerfectTextPreset? preset)
    {
        var key = (RDString.language, Persistence.hitMarginPerfectText, (int?)preset ?? -1, margin, ADOBase.isGamepad);
        if (!labels.TryGetValue(key, out var value)) labels.Add(key, value = margin.ToLocalized(preset));
        return value;
    }

    private static void ResetCursor() { cursor = 0; ClearAnimations(); }
    private static void Compacted() => cursor = Last() + 1;

    private static void Observe()
    {
        int end = Last() + 1;
        if (groups.Count == 0) { cursor = end; return; }
        if (cursor > end) cursor = 0;
        var slots = Active();
        for (; cursor < end; ++cursor)
        {
            var t = slots[cursor];
            if (t == null || !t.active) continue;
            if (t.target is Material or Transform or TMP_Text) CheckOwner(t.target, t);
            if (t.id is Material or Transform or TMP_Text) CheckOwner(t.id, t);
            if (t.stringId != null) CheckOwner(t.stringId, t);
        }
    }

    private static void CheckOwner(object key, Tween tween)
    {
        if (!groups.TryGetValue(key, out var g) || g.uncertain) return;
        for (int i = g.handles.Count - 1; i >= 0; --i)
            if (ReferenceEquals(g.handles[i].tween, tween)) return;
        g.uncertain = true;
    }

    private static void Track(Tween t)
    {
        if (t == null || !t.active) return;
        object key = t.stringId ?? t.target;
        if (key == null) return;
        if (!groups.TryGetValue(key, out var g))
            groups.Add(key, g = new Group { uncertain = true });
        if (g.killing || Recyclable(t) || Sequenced(t)) { g.uncertain = true; return; }
        if (g.handles.Count >= g.nextPrune)
        {
            HudTweenHandleTracker.Prune(g.handles, static h => h.tween.active);
            g.nextPrune = Math.Max(8, g.handles.Count * 2);
        }
        g.handles.Add(new Handle(t));
    }

    private static bool Plain(Tween t) =>
        !Recyclable(t) && !Sequenced(t) && !t.hasLoops && AutoKill(t) && StartCallback(t) == null &&
        CustomEase(t) == null && t.onUpdate == null && t.onStepComplete == null && t.onPlay == null &&
        t.onPause == null && t.onRewind == null && t.onWaypointChange == null;

    private static bool Matches(object key, Group g)
    {
        if (g.uncertain || g.killing || DOTween.defaultRecyclable) return false;
        int count = 0;
        foreach (var h in g.handles)
        {
            var t = h.tween;
            if (!t.active) continue;
            if (!Plain(t) || !ReferenceEquals(t.onKill, h.killed) || !ReferenceEquals(t.onComplete, h.complete)) return false;
            if (key is string id ? t.stringId != id : !ReferenceEquals(t.target, key)) return false;
            if (key is Material && (++count > 1 || t.id != null || t.stringId != null || t.onKill != null || t.IsComplete() ||
                (t.onComplete != null && t.onComplete.Target is not ffxFlashPlus))) return false;
        }
        return true;
    }

    private static int Kill(object key, bool complete)
    {
        if (key == null || key is UnityEngine.Object obj && !obj) return DOTween.Kill(key, complete);
        Observe();
        if (!groups.TryGetValue(key, out var g)) groups.Add(key, g = new Group { uncertain = true });
        if (g.killing) { g.uncertain = true; return DOTween.Kill(key, complete); }
        bool direct = Matches(key, g);
        g.killing = true;
        try
        {
            if (!direct)
            {
                g.handles.Clear();
                g.uncertain = false;
                return DOTween.Kill(key, complete);
            }
            PotatoStats.TweenScansAvoided += complete ? 2 : 1;
            HudTweenHandleTracker.Prune(g.handles, static h => h.tween.active);
            return HudTweenHandleTracker.KillReverse(g.handles, complete, static (h, finish) => h.tween.Kill(finish));
        }
        finally { g.killing = false; }
    }

    private static readonly AccessTools.FieldRef<scrHitTextMesh, Color> LastColor =
        AccessTools.FieldRefAccess<scrHitTextMesh, Color>("lastColor");

    private static IEnumerable<CodeInstruction> Hud(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var c = new List<CodeInstruction>(instructions);
        bool text = original.DeclaringType == typeof(scrHitTextMesh);
        if (text && original.Name == "Show")
        {
            int start = c.FindIndex(i => i.opcode == OpCodes.Newarr && Equals(i.operand, typeof(TextMeshPro))) - 1;
            int end = c.FindIndex(start, i => i.opcode == OpCodes.Blt_S) + 1;
            var localization = AccessTools.DeclaredMethod(typeof(RDUtils), "ToLocalized", new[] { typeof(HitMargin), typeof(HitMarginPerfectTextPreset?) });
            int localized = c.FindIndex(i => i.Calls(localization));
            Require(start > 0 && c[start].LoadsConstant(2) && end > start && c[end].IsLdarg(0) &&
                localized > 0 && localized < start && c.GetRange(start, end-start).Exists(i => i.operand is MethodInfo { Name: "DOFade" }),
                "text fade loop");
            Replace(c, localized, localized+1, Call<DOTweenBatchAndHudHandlesModule>(nameof(Localized)));
            Replace(c, start, end, new(OpCodes.Ldarg_0), Call<DOTweenBatchAndHudHandlesModule>(nameof(FadePair)));
            int color = c.FindIndex(i => i.operand is MethodInfo { Name: "set_color" });
            Replace(c, color, color+1, Call<DOTweenBatchAndHudHandlesModule>(nameof(LabelColor)));
            int punch = c.FindIndex(i => i.operand is MethodInfo { Name: "DOPunchScale" });
            Require(punch > 0 && c[punch+1].opcode == OpCodes.Pop, "label punch");
            Replace(c, punch, punch+2, new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_S, (byte)6),
                Call<DOTweenBatchAndHudHandlesModule>(nameof(Punch)));
            int rotation = c.FindIndex(i => i.operand is MethodInfo { Name: "DOLocalRotate" });
            Require(rotation > punch && c[rotation+1].opcode == OpCodes.Pop, "label rotation");
            Replace(c, rotation, rotation+2, Call<DOTweenBatchAndHudHandlesModule>(nameof(Rotate)));
        }
        else if (text)
        {
            int sleep = c.FindIndex(i => i.Calls(Method<GameObject>("SetActive", typeof(bool))));
            Require(sleep > 0 && c[sleep-1].LoadsConstant(0), "retire label");
            Replace(c, sleep-1, sleep+1, new(OpCodes.Ldarg_0), Call<DOTweenBatchAndHudHandlesModule>(nameof(Sleep)));
        }
        int kills = 0, tracks = 0;
        for (int i = 0; i < c.Count; ++i)
        {
            if (c[i].operand is not MethodInfo m) continue;
            if (m == Method<DOTween>("Kill", typeof(object), typeof(bool)) ||
                m.DeclaringType == typeof(ShortcutExtensions) && m.Name == "DOKill")
            {
                Replace(c, i, i+1, Call<DOTweenBatchAndHudHandlesModule>(nameof(Kill)));
                ++kills;
            }
            else if (!text && (original.DeclaringType == typeof(ffxFlashPlus) ? m.Name == "OnComplete" : m.Name == "SetEase"))
            {
                Require(c[i+1].opcode == OpCodes.Pop && typeof(Tween).IsAssignableFrom(m.ReturnType), original.Name);
                Replace(c, i+1, i+2, Call<DOTweenBatchAndHudHandlesModule>(nameof(Track)));
                ++tracks;
            }
        }
        Require(kills == (original.Name == "Update" ? 2 : 1) && tracks == (text ? 0 : 1), original.Name);
        return c;
    }

    private static readonly MethodInfo[] getters = new MethodInfo[2], setters = new MethodInfo[2];
    private static AccessTools.FieldRef<object, Transform> targetTransform;
    private static bool batchSafe;
    [ThreadStatic] private static int moveDepth;

    private static void EnterMove() => ++moveDepth;
    private static void ExitMove() => --moveDepth;

    private static void ResolveAxes(Harmony harmony, MethodInfo move)
    {
        var body = PatchProcessor.GetOriginalInstructions(move);
        var local = (MethodInfo)body.Find(i => i.operand is MethodInfo m && m.DeclaringType == typeof(ffxMoveFloorPlus) &&
            m.Name.Contains("g__TweenFloor")).operand;
        var lambdas = PatchProcessor.GetOriginalInstructions(local).FindAll(i => i.opcode == OpCodes.Ldftn);
        Require(lambdas.Count >= 4, "MoveTrack callbacks");
        batchSafe = Unobserved(move) && Unobserved(local) &&
            Unobserved(AccessTools.DeclaredMethod(typeof(TweenExtensions), "Kill", new[] { typeof(Tween), typeof(bool) })) &&
            Unobserved(Method<DOTween>("To", typeof(DOGetter<float>), typeof(DOSetter<float>), typeof(float), typeof(float))) &&
            Unobserved(AccessTools.DeclaredMethod(typeof(Tween), "DoGoto")) &&
            Unobserved(AccessTools.DeclaredMethod(Manager, "Complete")) &&
            Unobserved(AccessTools.DeclaredMethod(Manager, "AddActiveTween", new[] { typeof(Tween) })) &&
            Unobserved(AccessTools.DeclaredMethod(Manager, "Despawn", new[] { typeof(Tween), typeof(bool) }));
        for (int axis = 0; axis < 2; ++axis)
        {
            var get = getters[axis] = (MethodInfo)lambdas[2*axis].operand;
            var set = setters[axis] = (MethodInfo)lambdas[2*axis+1].operand;
            var read = PatchProcessor.GetOriginalInstructions(get);
            var write = PatchProcessor.GetOriginalInstructions(set);
            var field = AccessTools.Field(set.DeclaringType, "targetTransform");
            var extension = AccessTools.DeclaredMethod(typeof(RDExtensions), axis == 0 ? "MoveX" : "MoveY",
                new[] { typeof(Transform), typeof(float) });
            Require(read.Count == 5 && read[1].LoadsField(field) && read[2].Calls(AccessTools.PropertyGetter(typeof(Transform), "position")) &&
                read[3].LoadsField(AccessTools.Field(typeof(Vector3), axis == 0 ? "x" : "y")) &&
                write.Count == 5 && write[1].LoadsField(field) && write[3].Calls(extension), "MoveTrack axis");
            targetTransform = AccessTools.FieldRefAccess<object, Transform>(field);
            batchSafe &= Unobserved(get) && Unobserved(set) && Unobserved(extension);
            if (Unobserved(extension))
                harmony.Patch(set, transpiler: new HarmonyMethod(typeof(DOTweenBatchAndHudHandlesModule), nameof(Axis)));
        }
    }

    private static bool Unobserved(MethodBase method)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info != null)
            foreach (var owner in info.Owners)
                if (owner != PatchRegistry.HarmonyId) return false;
        return true;
    }

    private static IEnumerable<CodeInstruction> Axis(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.operand is MethodInfo m && m.DeclaringType == typeof(RDExtensions) && m.Name is "MoveX" or "MoveY")
                op.operand = Method<DOTweenBatchAndHudHandlesModule>(m.Name, typeof(Transform), typeof(float));
            yield return op;
        }
    }

    private static void MoveX(Transform t, float x)
    {
        var position = t.position;
        position.x = x;
        t.position = position;
    }

    private static void MoveY(Transform t, float y)
    {
        var position = t.position;
        position.y = y;
        t.position = position;
    }

    private static IEnumerable<CodeInstruction> Move(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int list = c.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(scrLevelMaker), "listFloors")));
        Require(list > 0 && c[list+1].IsStloc() && c[list+2].IsLdarg(0) &&
                c[list+3].LoadsField(AccessTools.Field(typeof(ffxMoveFloorPlus), "start")), "MoveTrack range");
        c.InsertRange(list+1, new CodeInstruction[] { new(OpCodes.Dup), new(OpCodes.Ldarg_0),
            Call<DOTweenBatchAndHudHandlesModule>(nameof(CompleteRange)) });
        return c;
    }

    private static bool Eligible(scrFloor floor, Transform transform, int axis, float destination, List<Tween> prior, HashSet<Tween> seen)
    {
        if (float.IsNaN(destination)) return true;
        if (float.IsInfinity(destination)) return false;
        var channel = axis == 0 ? global::TweenType.PositionX : global::TweenType.PositionY;
        if (!floor.moveTweens.TryGetValue(channel, out var t) || t == null || !t.active) return true;
        if (t is not TweenerCore<float, float, FloatOptions> f || !Plain(t) || t.IsComplete() || t.isRelative ||
            t.onKill != null || t.onComplete != null ||
            t.target != null || t.id != null || t.stringId != null || t.intId != -999 || !seen.Add(t) ||
            f.getter?.Method != getters[axis] || f.setter?.Method != setters[axis] ||
            !ReferenceEquals(f.getter.Target, f.setter.Target) || !ReferenceEquals(targetTransform(f.setter.Target), transform)) return false;
        prior.Add(t);
        return true;
    }

    private static void CompleteRange(List<scrFloor> floors, ffxMoveFloorPlus move)
    {
        int stride = 1 + move.gapLength;
        if (!batchSafe || moveDepth != 1 || Updating() || DOTween.defaultRecyclable || !DOTween.defaultAutoKill ||
            !move.positionUsed || move.rotationUsed || move.scaleUsed || move.opacityUsed ||
            !(move.duration > 0f) || float.IsInfinity(move.duration) || stride <= 0 || move.start < 0 ||
            move.end >= floors.Count || move.end - move.start < stride || move.end > int.MaxValue - stride) return;
        using var prior = ScratchList<Tween>.Rent();
        using var seen = ScratchHashSet<Tween>.Rent();
        using var transforms = ScratchHashSet<Transform>.Rent();
        using var dictionaries = ScratchHashSet<Dictionary<global::TweenType, Tween>>.Rent();
        Transform parent = null;
        for (int i = move.start; i <= move.end; i += stride)
        {
            var f = floors[i];
            if (!f || f.freeroamArea != null || !f.floorRenderer || f.moveTweens == null ||
                !dictionaries.Value.Add(f.moveTweens)) return;
            var tr = f.transform;
            if (!transforms.Value.Add(tr)) return;
            if (i == move.start)
            {
                parent = tr.parent;
                if (parent && !parent.localToWorldMatrix.Equals(Matrix4x4.identity)) return;
            }
            else if (tr.parent != parent) return;
            if (!Eligible(f, tr, 0, f.startPos.x + move.targetPos.x, prior.Value, seen.Value) ||
                !Eligible(f, tr, 1, f.startPos.y + move.targetPos.y, prior.Value, seen.Value)) return;
        }
        // Inactive handles stay in the dictionaries. The stock second pass retains every test and insertion.
        if (prior.Value.Count < 2) return;
        foreach (var tween in prior.Value) tween.Kill(true);
    }
}
