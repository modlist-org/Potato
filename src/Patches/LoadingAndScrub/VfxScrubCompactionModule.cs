using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;

namespace Potato;

public static class VfxScrubCompactor
{
    // Return the number removed. Unordered or repeated victims use List.Remove semantics.
    public static int CompactSurvivors<T>(List<T> list, List<T> toRemove)
    {
        int before = list.Count;
        if (!TryCompact(list, toRemove, null, out _))
            foreach (var item in toRemove) list.Remove(item);
        return before - list.Count;
    }

    internal static bool TryCompact<T>(List<T> list, List<T> victims, Predicate<T> valid, out long shifts)
    {
        shifts = 0;
        if (victims.Count == 0) return true;
        if (ReferenceEquals(list, victims) || victims.Count > list.Count) return false;
        using var seen = ScratchHashSet<T>.Rent();
        var comparer = EqualityComparer<T>.Default;
        int next = 0;
        for (int i = 0; i < list.Count; i++)
        {
            T value = list[i];
            if (valid != null && !valid(value) || !seen.Value.Add(value)) return false;
            if (next < victims.Count && comparer.Equals(value, victims[next]))
            {
                shifts += list.Count - 1 - i;
                next++;
            }
        }
        if (next != victims.Count) return false;
        int write = 0;
        next = 0;
        for (int read = 0; read < list.Count; read++)
        {
            T item = list[read];
            if (next < victims.Count && comparer.Equals(item, victims[next])) next++;
            else
            {
                if (read != write) list[write] = item;
                write++;
            }
        }
        list.RemoveRange(write, list.Count - write);
        return true;
    }
}

public sealed class VfxScrubCompactionModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.VfxScrubCompaction);
    public string DisplayName => "VFX scrub compaction";
    public string Category => "Loading & Scrub";
    public bool IsEnabled(PotatoSettings settings) => settings.VfxScrubCompaction;

    [ThreadStatic] private static List<scrFloor> validated;
    [ThreadStatic] private static int version;
    [ThreadStatic] private static int depth;
    private static readonly AccessTools.FieldRef<List<scrFloor>, int> Version =
        ListFields<scrFloor>.Version;

    public void OnResetCaches() => validated = null;

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Hook(string name) => new(typeof(VfxScrubCompactionModule), name);
        var time = new[] { typeof(float) };
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVfxPlus), nameof(scrVfxPlus.ScrubToTime), time),
            prefix: Hook(nameof(Begin)), transpiler: Hook(nameof(Compact)), finalizer: Hook(nameof(End)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.ScrubToTime), time),
            transpiler: Hook(nameof(ReuseTweens)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.Kill), Type.EmptyTypes),
            transpiler: Hook(nameof(ReuseTweens)));
        harmony.Patch(AccessTools.DeclaredPropertyGetter(typeof(ffxRecolorFloorPlus), "eventTweens"),
            prefix: Hook(nameof(Recolor)));
    }

    private static void Begin() { PotatoStats.BreakInterval(); depth++; validated = null; }
    private static void End() { depth--; validated = null; }

    private static IEnumerable<CodeInstruction> Compact(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0xA00FA88A)) return code;
        var initial = generator.DeclareLocal(typeof(List<ffxPlusBase>));
        // Keep both foreach blocks, including the enumerator's mutation check.
        LoadingIL.Insert(code, 54, new(OpCodes.Ldarg_0), new(OpCodes.Ldloc, initial), new(OpCodes.Ldloc_2),
            CodeInstruction.Call(typeof(VfxScrubCompactionModule), nameof(TryRemove)),
            new(OpCodes.Brtrue, code[74].labels[0]));
        int first = code.FindIndex(c => c.LoadsField(AccessTools.Field(typeof(scrVfxPlus), "effects")));
        code.InsertRange(first + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, initial) });
        return code;
    }

    private static bool TryRemove(scrVfxPlus vfx, List<ffxPlusBase> initial, List<ffxPlusBase> victims)
    {
        if (initial != vfx.effects || !VfxScrubCompactor.TryCompact(initial, victims, static fx => fx != null, out long shifts)) return false;
        PotatoStats.VfxShiftsAvoided += shifts;
        return true;
    }

    private static bool StockGetter(ffxPlusBase fx) => fx.GetType().Assembly == typeof(ffxPlusBase).Assembly;

    private static IEnumerable<CodeInstruction> ReuseTweens(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        var getter = AccessTools.DeclaredPropertyGetter(typeof(ffxPlusBase), "eventTweens");
        var calls = code.FindAll(c => c.Calls(getter));
        if (calls.Count is not (2 or 3) || calls.Exists(c => c.blocks.Count != 0)) return code;
        var local = generator.DeclareLocal(getter.ReturnType);
        for (int i = calls.Count - 1; i > 0; i--)
        {
            int at = code.IndexOf(calls[i]);
            var stock = generator.DefineLabel();
            var done = generator.DefineLabel();
            code[at + 1].labels.Add(done);
            LoadingIL.Insert(code, at, new(OpCodes.Dup),
                CodeInstruction.Call(typeof(VfxScrubCompactionModule), nameof(StockGetter)),
                new(OpCodes.Brfalse, stock), new(OpCodes.Pop), new(OpCodes.Ldloc, local), new(OpCodes.Br, done));
            calls[i].labels.Add(stock);
        }
        code.InsertRange(code.IndexOf(calls[0]) + 1,
            new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, local) });
        return code;
    }

    private static bool Recolor(ffxRecolorFloorPlus __instance, scrLevelMaker ___levelMaker,
        List<TweenType> ___tweenTypes, ref IEnumerable<Tween> __result)
    {
        if (Version == null || !___levelMaker || ___levelMaker.listFloors == null || ___tweenTypes == null) return true;
        var floors = ___levelMaker.listFloors;
        if (validated != floors || version != Version(floors))
        {
            for (int i = 0; i < floors.Count; i++)
                if (!floors[i] || floors[i].seqID != i) return true;
            if (depth == 1) { validated = floors; version = Version(floors); }
        }
        __result = Range(__instance, floors, ___tweenTypes, Version(floors));
        return false;
    }

    private static IEnumerable<Tween> Range(ffxRecolorFloorPlus fx, List<scrFloor> floors,
        List<TweenType> types, int expected)
    {
        if (expected != Version(floors))
        {
            foreach (var floor in floors)
                if (floor.seqID >= fx.start && floor.seqID <= fx.end)
                    foreach (var pair in floor.moveTweens)
                        if (types.Contains(pair.Key)) yield return pair.Value;
            yield break;
        }
        for (int i = Math.Max(0, fx.start); i < floors.Count && i <= fx.end; i++)
        {
            foreach (var pair in floors[i].moveTweens)
                if (types.Contains(pair.Key)) yield return pair.Value;
            if (expected != Version(floors)) throw new InvalidOperationException("Collection was modified during enumeration.");
        }
    }
}
