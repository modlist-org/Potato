using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class SpeedEventAggregator
{
    public readonly struct Change
    {
        public readonly float Offset, Value;
        public readonly bool IsBpm;
        public Change(float offset, bool isBpm, float value) => (Offset, IsBpm, Value) = (offset, isBpm, value);
    }

    public static bool TryAggregate(IReadOnlyList<Change> events, float bpm, float incoming, float arc,
        out float effective, out float outgoing) =>
        Aggregate(events, bpm, incoming, arc, null, out effective, out outgoing, out _);

    internal static bool Aggregate(IReadOnlyList<Change> events, float bpm, float incoming, float arc,
        List<float> offsets, out float effective, out float outgoing, out bool adjusted)
    {
        adjusted = false;
        effective = outgoing = incoming;
        if (events == null || !Positive(bpm) || !Positive(incoming) || !Positive(arc)) return false;
        if (events.Count == 0) return true;
        if (events.Count == 1)
        {
            var change = events[0];
            if (!float.IsFinite(change.Offset) || !Positive(change.Value) ||
                offsets != null && (offsets.Count != 1 || offsets[0] != change.Offset)) return false;
            float rate = change.IsBpm ? change.Value : bpm * incoming * change.Value;
            if (!Positive(rate)) return false;
            outgoing = rate / bpm;
            adjusted = change.Offset > 0f && change.Offset <= arc;
            float time = change.Offset / 180f * (60f / (bpm * incoming));
            time += (arc - change.Offset) / 180f * (60f / rate);
            effective = adjusted ? 60f / time * (arc / 180f) / bpm : outgoing;
            return float.IsFinite(effective) && Positive(outgoing);
        }
        var groups = new Dictionary<float, List<Change>>();
        var sorted = offsets ?? new List<float>();
        for (int i = 0; i < events.Count; i++)
        {
            var change = events[i];
            if (!float.IsFinite(change.Offset) || !Positive(change.Value)) return false;
            if (!groups.TryGetValue(change.Offset, out var group))
            {
                groups.Add(change.Offset, group = new List<Change>());
                if (offsets == null) sorted.Add(change.Offset);
            }
            group.Add(change);
        }
        if (offsets == null) sorted.Sort();
        if (sorted.Count != groups.Count) return false;
        float seconds = sorted[0] / 180f * (60f / (bpm * incoming));
        for (int i = 0; i < sorted.Count; i++)
        {
            float offset = sorted[i];
            if (!groups.TryGetValue(offset, out var group)) return false;
            float next = i + 1 < sorted.Count ? sorted[i + 1] : 0f;
            if (next == 0f) next = arc;
            var last = group[group.Count - 1];
            float rate = last.Value;
            if (!last.IsBpm)
            {
                rate = bpm * outgoing;
                foreach (var change in group)
                    rate = change.IsBpm ? change.Value : rate * change.Value;
            }
            if (!Positive(rate)) return false;
            float duration = (next - offset) / 180f * (60f / rate);
            seconds += duration;
            if (offset > 0f && offset <= arc) adjusted = true;
            outgoing = rate / bpm;
        }
        effective = adjusted ? 60f / seconds * (arc / 180f) / bpm : outgoing;
        return float.IsFinite(effective) && Positive(outgoing);
    }

    private static bool Positive(float value) => value > 0f && float.IsFinite(value);
}

public sealed class PrepVfxAndEventsFastModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.PrepVfxAndEventsFast);
    public string DisplayName => "VFX and event preparation";
    public string Category => "Loading & Scrub";
    public bool IsEnabled(PotatoSettings settings) => settings.PrepVfxAndEventsFast;
    [ThreadStatic] private static int prepDepth;
    [ThreadStatic] private static bool canIndex;
    [ThreadStatic] private static scrFloor current;
    [ThreadStatic] private static List<ffxPlusBase> indexed;
    [ThreadStatic] private static int indexedVersion;
    [ThreadStatic] private static Dictionary<string, List<int>> byTag;

    public void OnResetCaches() => EndFloorScope();

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        var game = typeof(scnGame);
        HarmonyMethod Hook(string name) => new(typeof(PrepVfxAndEventsFastModule), name);
        var apply = AccessTools.DeclaredMethod(game, "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
        var core = PatchProcessor.GetOriginalInstructions(apply).Select(c => c.operand).OfType<MethodInfo>()
            .Single(m => m.DeclaringType == game && m.Name.Contains("g__ApplyCoreEventsToFloors|") &&
                m.IsStatic && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(List<LevelEvent>[]));
        harmony.Patch(core, transpiler: Hook(nameof(Speed)));
        harmony.Patch(apply, transpiler: Hook(nameof(Components)));
        harmony.Patch(AccessTools.DeclaredMethod(game, "FinishCustomLevelLoading", new[] { typeof(int), typeof(bool) }),
            transpiler: Hook(nameof(Components)));
        harmony.Patch(AccessTools.DeclaredMethod(game, "ResetScene", new[] { typeof(bool) }), transpiler: Hook(nameof(Components)));
        harmony.Patch(AccessTools.DeclaredMethod(game, "PrepVfx",
            new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) }),
            prefix: Hook(nameof(BeginPrep)), transpiler: Hook(nameof(Prep)), finalizer: Hook(nameof(EndPrep)));
        var binding = AccessTools.DeclaredMethod(typeof(ffxSetInputEventPlus), "PrepVfx", Type.EmptyTypes);
        if (LoadingIL.Verified(binding, PatchProcessor.GetOriginalInstructions(binding), 0x214FD60F))
            harmony.Patch(binding, prefix: Hook(nameof(BindInput)));
    }

    private static void BeginPrep(MethodBase __originalMethod, List<scrFloor> __0, bool __runOriginal, out bool __state)
    {
        if (!__runOriginal || VirtualTileRuntime.Owns(__0)) { __state = false; return; }
        __state = true;
        ++prepDepth;
        EndFloorScope();
        if (prepDepth != 1 || ListFields<ffxPlusBase>.Version == null || !LevelLifecycle.MainThread) return;
        var ev = typeof(LevelEvent);
        canIndex = RenderGuard.Exclusive(__originalMethod) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(ffxSetInputEventPlus), "PrepVfx")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(ffxPlusBase), "PrepVfx")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(ev, "GetString")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(ev, "GetData")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(ev, "Get")?.MakeGenericMethod(typeof(string))) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(ev, "TryGenericCast")?.MakeGenericMethod(typeof(string))) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(RDEditorUtils), "IsNullOrEmpty"));
    }

    private static void EndPrep(bool __state)
    {
        if (__state) --prepDepth;
        EndFloorScope();
    }

    private static void EndFloorScope()
    {
        canIndex = false;
        LeaveFloor();
    }

    public static Dictionary<string, List<int>> IndexTags<T>(List<T> items, Func<T, string> tagText)
    {
        var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            string text = tagText(items[i]);
            if (string.IsNullOrEmpty(text)) continue;
            // Split on literal spaces, including a final empty token, without a per-effect array.
            for (int start = 0; ; )
            {
                int end = text.IndexOf(' ', start);
                string token = end < 0 ? text.Substring(start) : text.Substring(start, end - start);
                if (!result.TryGetValue(token, out var rows)) result.Add(token, rows = new());
                if (rows.Count == 0 || rows[rows.Count - 1] != i) rows.Add(i);
                if (end < 0) break;
                start = end + 1;
            }
        }
        return result;
    }

    private static bool StableTags(List<ffxPlusBase> effects)
    {
        int bindings = 0;
        foreach (var fx in effects)
        {
            if (fx is null || fx.GetType().Assembly != typeof(ffxPlusBase).Assembly) return false;
            if (fx is ffxSetInputEventPlus binding)
            {
                if (binding.inputEvents?.Comparer != EqualityComparer<ffxPlusBase>.Default) return false;
                bindings++;
            }
            var ev = fx.sourceLevelEvent;
            if (ev == null) continue;
            if (ev.GetType() != typeof(LevelEvent)) return false;
            var data = ev.GetData();
            if (data?.Comparer != EqualityComparer<string>.Default ||
                data.TryGetValue("eventTag", out var value) && value is not (null or string)) return false;
        }
        return bindings >= 2;
    }

    private static bool BindInput(ffxSetInputEventPlus __instance, ref bool ___initialized)
    {
        if (!canIndex || ___initialized || current is null || !ReferenceEquals(current, __instance.floor)) return true;
        var effects = current.plusEffects;
        if (effects == null || effects.Count < 8) return true;
        if (indexed == null)
        {
            indexed = effects;
            indexedVersion = ListFields<ffxPlusBase>.Version(effects);
            if (StableTags(effects)) byTag = IndexTags(effects, static fx => fx.sourceLevelEvent?.GetString("eventTag"));
        }
        if (byTag == null || indexed != effects || indexedVersion != ListFields<ffxPlusBase>.Version(effects)) return true;
        ___initialized = true;
        if (__instance.tag != null && byTag.TryGetValue(__instance.tag, out var rows))
            foreach (int i in rows)
            {
                var fx = effects[i];
                __instance.inputEvents.Add(fx);
                fx.triggered = true;
                fx.runManually = true;
            }
        return false;
    }

    public static List<ffxPlusBase> SortEffects(List<ffxPlusBase> effects)
    {
        if (effects == null) return Stock(effects);
        double previous = double.NaN;
        int floor = int.MinValue;
        for (int i = 0; i < effects.Count; ++i)
        {
            var fx = effects[i];
            if (fx is null || fx.floor is null) return Stock(effects);
            double time = fx.startTime - fx.startEffectOffset;
            int order = previous.CompareTo(time);
            if (order > 0 || order == 0 && floor > fx.floor.seqID) return Stock(effects);
            previous = time;
            floor = fx.floor.seqID;
        }
        return new List<ffxPlusBase>(effects);

        static List<ffxPlusBase> Stock(List<ffxPlusBase> source) => source.OrderBy(fx => fx.startTime - fx.startEffectOffset)
            .ThenBy(fx => fx.floor.seqID).ToList();
    }

    private static CodeInstruction Call(string name) => CodeInstruction.Call(typeof(PrepVfxAndEventsFastModule), name);

    private static IEnumerable<CodeInstruction> Prep(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x36FBE3C5)) return code;
        GameplayIL.Replace(code, 577, 598, Call(nameof(SortEffects)));
        // Feed the cached stock predicate directly to a reverse scan, keeping the original range arguments.
        code[536].opcode = OpCodes.Nop;
        code[536].operand = null;
        code[546].operand = Call(nameof(LastCheckpoint)).operand;
        // Release this floor before the next PrepFloor or any time-zero scrub callbacks.
        LoadingIL.Insert(code, 517, Call(nameof(LeaveFloor)));
        // IL_04a4..04d8 is the entire wrapper clear, including its enumerator finally.
        code[466] = code[425].Clone();
        code[468] = Call(nameof(Conditional));
        code.RemoveRange(426, 18);
        code.Insert(426, Call(nameof(ClearConditionals)));
        code.InsertRange(84, new[] { new CodeInstruction(OpCodes.Ldloc_S, code[83].operand), new CodeInstruction(OpCodes.Brfalse, code[76].operand) });
        // Keep the original indexer and exception path for malformed event lists.
        code.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldloca_S, (byte)0),
            Call(nameof(TryBuckets)), new CodeInstruction(OpCodes.Brtrue, code[45].labels[0]) });
        return code;
    }

    private static bool TryBuckets(List<scrFloor> floors, List<LevelEvent> events, bool remake, out List<LevelEvent>[] buckets)
    {
        buckets = null;
        if (floors == null) return false;
        int count = floors.Count;
        if (events == null) return true;
        if (remake) buckets = new List<LevelEvent>[count];
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e == null || (uint)e.floor >= (uint)count) return false;
            if (remake) (buckets[e.floor] ??= new()).Add(e);
        }
        return true;
    }

    private static scrFloor LastCheckpoint(List<scrFloor> floors, int start, int count, Func<scrFloor, bool> match)
    {
        if (start != 0 || (uint)count > (uint)floors.Count) return floors.GetRange(start, count).LastOrDefault(match);
        for (int i = count - 1; i >= 0; i--)
            if (match(floors[i])) return floors[i];
        return null;
    }

    private static HashSet<ffxPlusBase> Conditional(scrFloor f, int index) => index switch
    {
        0 => f.perfectEffects, 1 => f.earlyPerfectEffects, 2 => f.latePerfectEffects,
        3 => f.veryEarlyEffects, 4 => f.veryLateEffects, 5 => f.tooEarlyEffects,
        6 => f.tooLateEffects, 7 => f.lossEffects, 8 => f.onCheckpointEffects,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private static void ClearConditionals(scrFloor floor)
    {
        for (int i = 0; i < 9; i++) Conditional(floor, i).Clear();
        if (canIndex) current = floor;
    }

    private static void LeaveFloor()
    {
        current = null;
        indexed = null;
        byTag = null;
    }

    private static IEnumerable<CodeInstruction> Speed(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x5E6F9F13)) return code;
        // Stock computes the arc (including twirls). Commit locals only on complete success.
        LoadingIL.Insert(code, 375, code[103].Clone(), code[123].Clone(),
            code[375].Clone(), new(OpCodes.Ldloc_S, code[374].operand), new(OpCodes.Ldloca_S, (byte)0),
            new(OpCodes.Ldloca_S, (byte)1), new(OpCodes.Ldloca_S, (byte)2),
            Call(nameof(TrySpeed)), new(OpCodes.Brtrue, code[535].labels[0]));
        var store = code[122];
        code.RemoveRange(104, 21);
        code.InsertRange(104, new[] { Call(nameof(Offsets)), store });
        return code;
    }

    private static List<float> Offsets(List<LevelEvent> events)
    {
        using var seen = ScratchHashSet<float>.Rent();
        var result = new List<float>();
        foreach (var e in events)
        {
            float offset = e.GetFloat("angleOffset");
            if (seen.Value.Add(offset)) result.Add(offset);
        }
        result.Sort();
        return result;
    }

    private static bool TrySpeed(List<LevelEvent> events, List<float> offsets, float bpm, float arc,
        ref float outgoing, ref float effective, ref bool adjusted)
    {
        if (adjusted) return false;
        using var lease = ScratchList<SpeedEventAggregator.Change>.Rent();
        foreach (var e in events)
        {
            var data = e.GetData();
            if (!data.TryGetValue("speedType", out var type) || type is not SpeedType kind ||
                kind is not (SpeedType.Bpm or SpeedType.Multiplier) ||
                !data.TryGetValue("angleOffset", out var offset) || offset is not float angle ||
                !data.TryGetValue(kind == SpeedType.Bpm ? "beatsPerMinute" : "bpmMultiplier", out var value) ||
                value is not float amount) return false;
            lease.Value.Add(new(angle, kind == SpeedType.Bpm, amount));
        }
        if (!SpeedEventAggregator.Aggregate(lease.Value, bpm, outgoing, arc, offsets,
                out float current, out float next, out bool changed)) return false;
        outgoing = next;
        adjusted = changed;
        if (changed) effective = current;
        return true;
    }

    private static IEnumerable<CodeInstruction> Components(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        bool destroy = original.Name == "ApplyEventsToFloors";
        bool reset = original.Name == "ResetScene";
        if (!LoadingIL.Verified(original, code, destroy ? 0xB7D0981Cu : reset ? 0xFDC00B00u : 0xFD061892u)) return code;
        int at = destroy ? 83 : reset ? 227 : 18;
        int end = code.FindIndex(at, c => c.opcode == OpCodes.Blt_S);
        if (end != at + (destroy ? 17 : 18)) return code;
        code.RemoveRange(at, end - at + 1);
        code.InsertRange(at, new[] { new CodeInstruction(destroy ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
            Call(nameof(VisitEffects)) });
        if (reset)
        {
            var field = AccessTools.DeclaredField(typeof(Tween), "isIndependentUpdate");
            if (field?.FieldType == typeof(bool) && !field.IsStatic)
            {
                // ldsfld FieldInfo; ldloc tween; GetValue; unbox.any bool -> ldloc tween; ldfld bool
                code.RemoveRange(179, 2);
                code.Insert(179, new CodeInstruction(OpCodes.Ldfld, field));
                code.RemoveAt(177);
            }
        }
        return code;
    }

    private static void VisitEffects(Component floor, bool destroy)
    {
        if (VirtualTileRuntime.Active && floor is scrFloor f && VirtualTileRuntime.Pool.Owns(f)) return;
        using var effects = ScratchList<ffxPlusBase>.Rent();
        floor.GetComponents(effects.Value);
        foreach (var fx in effects.Value)
            if (destroy) UnityEngine.Object.DestroyImmediate(fx);
            else fx.triggered = false;
    }
}
