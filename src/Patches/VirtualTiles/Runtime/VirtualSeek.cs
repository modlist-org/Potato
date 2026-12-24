using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class VirtualTileModule
{
    private static readonly List<scrFloor> empty = new();
    private static readonly MethodInfo item = AccessTools.PropertyGetter(typeof(List<scrFloor>), "Item");
    internal static readonly MethodInfo enumerator = AccessTools.DeclaredMethod(typeof(List<scrFloor>), "GetEnumerator");
    private static readonly Action<scrMarginTracker, HitMargin, int> addHits =
        AccessTools.MethodDelegate<Action<scrMarginTracker, HitMargin, int>>(Target(typeof(scrMarginTracker), "AddHits"));

    internal static scrFloor At(List<scrFloor> floors, int id)
    {
        if (!Owns(floors)) return floors[id];
        id = Math.Clamp(id, 0, Store.Count - 1);
        if (floors[id] is scrFloor f) return f;
        if (Pool.Residents.Count > 200) Window(ADOBase.controller.currentSeqID);
        var temp = Pool.Pin(id);
        Pool.Release(temp);
        return temp;
    }

    private static List<scrFloor> Snapshot(List<scrFloor> source)
    {
        if (!Owns(source)) return source;
        var list = new List<scrFloor>(Pool.Residents);
        list.Sort((a, b) => a.seqID.CompareTo(b.seqID));
        return list;
    }

    internal static IEnumerable<CodeInstruction> ResidentLoops(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var c in instructions)
        {
            if (c.Calls(enumerator)) yield return Call(nameof(Snapshot)).MoveLabelsFrom(c);
            yield return c;
        }
    }

    private static List<scrFloor> Rewind(List<scrFloor> list) => Owns(list) ? empty : list;
    internal static List<scrFloor> BeatList(List<scrFloor> list) => Owns(list) ? Running ? Pool.Residents : empty : list;
    private static List<scrFloor> Before(List<scrFloor> floors, Predicate<scrFloor> predicate) => Snapshot(floors).FindAll(predicate);
    private static HashSet<Filter> Filters() => Live && Ready ? new HashSet<Filter>(Events.Filters) : new HashSet<Filter>();

    private static IEnumerable<CodeInstruction> Results(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var search = Target(typeof(List<scrFloor>), "BinarySearch", typeof(scrFloor), typeof(IComparer<scrFloor>));
        int index = code.FindIndex(c => c.Calls(search));
        int list = code.FindIndex(c => c.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) &&
            m.Name == "ToList" && m.ReturnType == typeof(List<scrFloor>));
        if (list < 1 || index <= list || index != code.FindLastIndex(c => c.Calls(search)) ||
            !code[list - 1].LoadsField(AccessTools.Field(typeof(scrLevelMaker), "PlayerHitFloors")) ||
            code.Skip(list).Take(index - list).Count(c => c.Calls(item)) != 1)
            throw new InvalidOperationException("DetailedResults hit search changed");
        code[list].opcode = OpCodes.Nop;
        code[list].operand = null;
        Replace(code[index], nameof(SearchHits));
        return Access(code);
    }

    private static int SearchHits(IEnumerable<scrFloor> hits, scrFloor floor, IComparer<scrFloor> comparer)
    {
        if (!Live || !ReferenceEquals(hits, Maker.PlayerHitFloors)) return hits.ToList().BinarySearch(floor, comparer);
        int rank = Store.HitRank(floor.seqID);
        return rank < Store.PlayerHitCount && Store.HitSelect(rank) == floor.seqID ? rank : ~rank;
    }
    private static CodeInstruction Call(string name) => CodeInstruction.Call(typeof(VirtualTileModule), name);
    private static void Replace(CodeInstruction c, string name)
    {
        c.opcode = OpCodes.Call;
        c.operand = Target(typeof(VirtualTileModule), name);
    }

    private static IEnumerable<CodeInstruction> Beat(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.LoadsField(AccessTools.Field(typeof(scrLevelMaker), "listFloors")));
        if (i < 0) throw new InvalidOperationException("Missing floor beat loop");
        code.Insert(i + 1, Call(nameof(BeatList)));
        return code;
    }

    // The game parents decorations under the manager. parentFloorNum is already the
    // clamped binding; retaining even a currently resident parent would alias its next tenant.
    private static scrFloor DecorationParent(List<scrFloor> floors, int id) => Owns(floors) ? null : floors[id];

    private static bool DecorationStart(scrDecoration __instance)
    {
        if (!Active || !ReferenceEquals(__instance.manager, Game.decManager)) return true;
        // Both stock HitFloor implementations are empty. Never register with a recycled floor.
        __instance.hitOnce = false;
        return false;
    }

    private static IEnumerable<CodeInstruction> DecorationSetup(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.Calls(item));
        if (i < 0 || !code[i + 1].StoresField(AccessTools.Field(typeof(scrDecoration), "parentFloor")))
            throw new InvalidOperationException("Decoration parent assignment changed");
        Replace(code[i], nameof(DecorationParent));
        return code;
    }

    private static Vector3 Placement(List<scrFloor> floors, int id) =>
        Owns(floors) ? DecorationPose(id).Position : floors[id].transform.position;

    private static IEnumerable<CodeInstruction> TilePosition(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.Calls(item));
        if (i < 0 || !code[i + 1].Calls(AccessTools.PropertyGetter(typeof(Component), "transform")) ||
            !code[i + 2].Calls(AccessTools.PropertyGetter(typeof(Transform), "position")))
            throw new InvalidOperationException("Decoration floor position changed");
        Replace(code[i], nameof(Placement));
        code.RemoveRange(i + 1, 2);
        return code;
    }

    private static bool Logical(scrDecoration d) => Active && d.parentFloor is null &&
        ReferenceEquals(d.manager, Game.decManager);
    private static Vector3 ParentPosition(scrDecoration d) =>
        Logical(d) ? DecorationPose(d.parentFloorNum).Position : d.parentFloor.transform.position;
    private static Vector3 ParentScale(scrDecoration d) =>
        Logical(d) ? DecorationPose(d.parentFloorNum).Scale : d.parentFloor.transform.localScale;
    private static Vector3 ParentEuler(scrDecoration d) =>
        Logical(d) ? Quaternion.Euler(DecorationPose(d.parentFloorNum).Euler).eulerAngles : d.parentFloor.transform.eulerAngles;
    private static float ParentOpacity(scrDecoration d) =>
        Logical(d) ? DecorationPose(d.parentFloorNum).Opacity : d.parentFloor.opacity;
    private static int ParentOrder(scrDecoration d) =>
        Logical(d) ? DecorationPose(d.parentFloorNum).Order : d.parentFloor.floorRenderer.sortingOrder;
    private static int ParentLayer(scrDecoration d) =>
        Logical(d) ? Maker.meshFloor.layer : d.parentFloor.gameObject.layer;
    private static string ParentSorting(scrDecoration d)
    {
        if (!Logical(d)) return d.parentFloor.floorRenderer.renderer.sortingLayerName;
        Sample(Math.Clamp(d.parentFloorNum, 0, Store.Count - 1), Ready ? TimeNow : 0, out _, out var p);
        return p.SortingLayerId == 0 ? "Floor" : SortingLayer.IDToName(p.SortingLayerId);
    }

    // Replace only the value reads. Keep stock lock, pivot, parallax, masking and colour math.
    private static IEnumerable<CodeInstruction> ParentReads(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var parent = AccessTools.Field(typeof(scrDecoration), "parentFloor");
        int reads = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (!code[i].LoadsField(parent)) continue;
            int end = i + 1;
            while (end < code.Count && code[end].operand is MemberInfo m &&
                m.Name is "get_transform" or "get_gameObject" or "floorRenderer" or "renderer" or "get_renderer") end++;
            string read = (code[end].operand as MemberInfo)?.Name switch
            {
                "get_position" => nameof(ParentPosition), "get_eulerAngles" => nameof(ParentEuler),
                "get_localScale" => nameof(ParentScale), "opacity" => nameof(ParentOpacity),
                "get_sortingLayerName" => nameof(ParentSorting), "get_layer" => nameof(ParentLayer),
                "get_sortingOrder" => nameof(ParentOrder),
                _ => throw new InvalidOperationException("Unexpected decoration read: " + code[end])
            };
            Replace(code[i], read);
            code.RemoveRange(i + 1, end - i);
            reads++;
        }
        if (reads == 0) throw new InvalidOperationException("Missing decoration parent reads");
        return code;
    }

    // A root-hosted camera gets its ID after AddComponent invokes Awake. Stock
    // snapshots the post-PositionTrack origin before any MoveTrack activation.
    private static Vector3 CameraOrigin(ffxCameraPlus c) => c.floor ? c.floor.transform.position : default;
    private static void CameraDecoded(ffxCameraPlus __instance)
    {
        if (__instance.floor is not null || !Owns(__instance.floors)) return;
        Store.Read(__instance.floorID, out var f);
        __instance.floorPos = VirtualFloorProxyPool.FloorWorldPosition(f.StartPos);
    }
    private static bool CameraHasFloor(ffxCameraPlus c) => c.floor || Owns(c.floors);
    private static int CameraId(ffxCameraPlus c) => c.floor ? c.floor.seqID : c.floorID;

    private static IEnumerable<CodeInstruction> CameraReads(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var floor = AccessTools.Field(typeof(ffxPlusBase), "floor");
        int reads = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (!code[i].LoadsField(floor)) continue;
            string read = (code[i + 1].operand as MemberInfo)?.Name switch
            {
                "get_transform" when code[i + 2].Calls(AccessTools.PropertyGetter(typeof(Transform), "position")) => nameof(CameraOrigin),
                "op_Implicit" => nameof(CameraHasFloor),
                "seqID" => nameof(CameraId),
                _ => throw new InvalidOperationException("Unexpected camera floor read in " + original)
            };
            Replace(code[i], read);
            code.RemoveRange(i + 1, read == nameof(CameraOrigin) ? 2 : 1);
            reads++;
        }
        if (reads != (original.Name == "Awake" ? 1 : 4)) throw new InvalidOperationException("Camera floor reads changed");
        return code;
    }

    private static IEnumerable<CodeInstruction> Access(IEnumerable<CodeInstruction> instructions)
    {
        int count = 0;
        foreach (var c in instructions)
        {
            if (c.Calls(item)) { Replace(c, nameof(At)); count++; }
            yield return c;
        }
        if (count == 0) throw new InvalidOperationException("Missing indexed floor read");
    }

    private static IEnumerable<CodeInstruction> Project(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        int count = 0;
        var find = Target(typeof(List<scrFloor>), "FindAll");
        foreach (var c in instructions)
        {
            if (c.Calls(item)) Replace(c, nameof(At));
            else if (c.Calls(find)) Replace(c, nameof(Before));
            else if (c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(HashSet<Filter>))
                Replace(c, nameof(Filters));
            else if (c.Calls(enumerator))
            {
                count++;
                var call = original.Name == "DrawMultiPlanet"
                    ? CodeInstruction.Call(typeof(VirtualAttachmentsBridge), nameof(VirtualAttachmentsBridge.Changes))
                    : Call(original.Name == "Start_Rewind" ? nameof(Rewind) : nameof(Snapshot));
                yield return call.MoveLabelsFrom(c);
            }
            yield return c;
        }
        if (count == 0) throw new InvalidOperationException("Missing floor iteration in " + original);
    }

    private static bool Focus(int __0)
    {
        if (!Live) return true;
        if (!Running) return false;
        if ((uint)__0 >= Store.Count) return false;
        Window(__0);
        int id = VirtualAttachmentsBridge.Conditional(__0);
        if (id > 0) At(Pool.Slots, id);
        VirtualAttachmentsBridge.SyncGrid(__0);
        return true;
    }

    private static bool Scrub(int __0, out bool? __state)
    {
        __state = null;
        if (!Live) return true;
        if (!Focus(__0)) return false;
        __state = AudioListener.pause;
        // The controller advances a multi-planet midspin before handing off to the planet.
        // Keep the requested floor itself intact for the stock windback/extra-beat clock.
        var requested = Pool.Slots[__0];
        StartId = requested.midSpin && requested.numPlanets > 2 && requested.nextfloor ? __0 + 1 : __0;
        return true;
    }

    private static Exception EndScrub(bool? __state, Exception __exception)
    {
        if (!__state.HasValue) return __exception;
        AudioListener.pause = __state.Value;
        if (__exception == null && Live) VirtualGameplayStep.Prepare();
        return EndFrame(__exception);
    }

    private static bool Find(int __0, bool __1, ref int __result)
    {
        if (!Live) return true;
        int id = __result = Math.Clamp(__0, 0, Store.Count - 1);
        if (__1 || Store.Count < 2) return false;
        Store.Read(id, out var f);
        var c = ADOBase.conductor;
        double threshold = f.EntryTime - c.adjustedCountdownTicks * (c.crotchetAtStart / f.Speed);
        int index = Math.Min(id - 1, Store.UpperBound(threshold) - 1);
        Store.Read(1, out var first);
        if (first.EntryTime > threshold) __result = 1;
        else if (index >= 1) __result = index;
        return false;
    }

    private static bool ByTime(float __0, ref int __result)
    {
        if (!Live) return true;
        __result = Math.Max(0, Store.LowerBound(__0) - 1);
        return false;
    }

    private static bool Dead(scrMarginTracker __instance, int __0)
    {
        if (!Live) return true;
        int count = Store.PlayerHitCount - Store.HitRank(Math.Clamp(__0, 0, Store.Count));
        if (count > 0) addHits(__instance, HitMargin.FailedFloor, count);
        return false;
    }

    private static void Reserve(scrMarginTracker __instance)
    {
        if (!Live || Borrower != null && Borrower.Stage != EditorStage.StartingPlay) return;
        int cap = Math.Min(Store.Count, (16 << 20) / Math.Max(1, ADOBase.playerManager.players.Length));
        if (__instance.hitMargins.Capacity < cap) __instance.hitMargins.Capacity = cap;
    }

    private static bool Cleanup(int id) => Live && VirtualAttachmentsBridge.Cleanup(id);
    private static IEnumerable<CodeInstruction> PlanetSeek(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (!code.Any(c => c.operand is MethodInfo { Name: "TryCleanup" }))
        {
            if (!code[10].Branches(out var branch)) throw new InvalidOperationException("Planet cleanup changed");
            LoadingIL.Insert(code, 11, new(OpCodes.Ldarg_1), Call(nameof(Cleanup)), new(OpCodes.Brtrue, branch.Value));
        }
        int read = code.FindLastIndex(c => c.Calls(item));
        int at = code.FindLastIndex(read, c => c.IsLdarg(1));
        if (read < 0 || at < 0 || !code[at + 1].IsStloc() ||
            !code[read + 2].LoadsField(AccessTools.Field(typeof(scrFloor), "hasConditionalChange")) &&
            !code[read + 3].LoadsField(AccessTools.Field(typeof(scrFloor), "hasConditionalChange")))
            throw new InvalidOperationException("Conditional backscan changed");
        code.Insert(at + 1, CodeInstruction.Call(typeof(VirtualAttachmentsBridge), nameof(VirtualAttachmentsBridge.Conditional)));
        return code;
    }

    internal static float Entry(int id)
    {
        Store.Read(Math.Clamp(id, 0, Store.Count - 1), out var f);
        return (float)f.EntryTime;
    }

    private static bool PracticeTime(int __0, ref float __result)
    {
        if (!Live) return true;
        __result = Entry(__0);
        return false;
    }

    private static bool PracticeFloor(float __0, ref int __result)
    {
        if (!Live) return true;
        int lo = 0, hi = Store.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (Entry(mid) < __0) lo = mid + 1;
            else hi = mid;
        }
        __result = lo;
        return false;
    }

    private static IEnumerable<float> Times(IEnumerable<scrFloor> list, Func<scrFloor, float> projection) =>
        Active && ReferenceEquals(list, Pool.Slots) ? new[] { Entry(Store.Count - 1) } : list.Select(projection);
    private static int Length(IEnumerable<float> times) => Live ? Store.Count : times.Count();
    private static float ReadTime(float[] times, int index) => Live ? Entry(index) : times[index];

    private static IEnumerable<CodeInstruction> Timeline(IEnumerable<CodeInstruction> instructions)
    {
        int changes = 0;
        foreach (var c in instructions)
        {
            if (c.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) && m.Name is "Select" or "Count")
            {
                Replace(c, m.Name == "Select" ? nameof(Times) : nameof(Length));
                changes++;
            }
            else if (c.opcode == OpCodes.Ldelem_R4) { Replace(c, nameof(ReadTime)); changes++; }
            yield return c;
        }
        if (changes != 3) throw new InvalidOperationException("Practice timing projection changed");
    }
}
