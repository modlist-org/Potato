using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using ADOFAI.LevelEditor.Controls;
using DG.Tweening;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.SceneManagement;

namespace Potato;

public sealed partial class EditorSnapshotAndBatchModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.EditorSnapshotAndBatch);
    public string DisplayName => "Editor snapshots and batching";
    public string Category => "Loading & Scrub";
    public bool IsEnabled(PotatoSettings settings) => settings.EditorSnapshotAndBatch;

    private static readonly Dictionary<(int, int, int, int, int, bool, bool), string> keys = new();
    private static NumberFormatInfo format;
    public void OnResetCaches() { keys.Clear(); format = null; }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Hook(string name) => new(typeof(EditorSnapshotAndBatchModule), name);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnEditor), "SaveState", new[] { typeof(bool), typeof(bool) }),
            transpiler: Hook(nameof(Snapshot)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(PropertyControl_DecorationsList), "ApplyHideAll", Type.EmptyTypes),
            prefix: Hook(nameof(HideAll)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(FloorMesh), "UpdateMesh", Type.EmptyTypes),
            transpiler: Hook(nameof(Mesh)));
        harmony.Patch(weld.Method, prefix: Hook(nameof(Weld)));
        harmony.Patch(generate.Method, transpiler: Hook(nameof(Hexagon)));
        foreach (string name in new[] { "PasteTrackColorSingleTile", "PasteHitsoundSingleTile" })
            harmony.Patch(EditorMethod(name), transpiler: Hook(nameof(SingleTile)));
        harmony.Patch(EditorMethod("MultiCopyFloors"), prefix: Hook(nameof(CopyFloors)));
        harmony.Patch(EditorMethod("MultiCopyDecorations"), prefix: Hook(nameof(CopyDecorations)));
        foreach (string name in new[] { "DeleteSubsequentFloors", "DeletePrecedingFloors", "DeleteMultiSelection" })
            harmony.Patch(EditorMethod(name), transpiler: Hook(nameof(DeleteFloors)));
        harmony.Patch(EditorMethod("PasteFloors"), transpiler: Hook(nameof(InsertFloors)));
        if (ctx.Settings.ReleaseClosedEditor && quit?.ReturnType == typeof(bool) && !quit.IsStatic)
            harmony.Patch(AccessTools.DeclaredMethod(typeof(scnEditor), "Start", Type.EmptyTypes), postfix: Hook(nameof(TrackEditor)));
        if (ctx.Settings.BulkEditorPicking)
            harmony.Patch(pick, transpiler: Hook(nameof(PickFloors)));
        if (ctx.Settings.PrewarmRecolorMeshes)
            harmony.Patch(LevelLifecycle.Prepare, postfix: new HarmonyMethod(typeof(EditorSnapshotAndBatchModule),
                nameof(Prewarm)) { priority = Priority.Last });
    }

    private static MethodInfo EditorMethod(string name) => AccessTools.DeclaredMethod(typeof(scnEditor), name);
    private static CodeInstruction Call(string name) => CodeInstruction.Call(typeof(EditorSnapshotAndBatchModule), name);
    private static bool EditorExclusive(params string[] names)
    {
        foreach (string name in names)
            if (!RenderGuard.Exclusive(EditorMethod(name))) return false;
        return true;
    }

    public static LevelEvent FindPredecessor(List<LevelEvent> events, int id, LevelEventType type, out bool next)
    {
        LevelEvent previous = null;
        next = false;
        int best = 0;
        foreach (var e in events)
        {
            if (e.eventType != type) continue;
            if (e.floor == id + 1) next = true;
            else if (e.floor > best && e.floor <= id)
            {
                previous = e;
                best = e.floor;
            }
        }
        return previous;
    }

    private static bool CanCopy() => EditorExclusive("CopyEvent", "get_events", "get_levelData") &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "CopyShallow")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredConstructor(typeof(LevelEvent), new[] { typeof(int),
            typeof(LevelEventType), typeof(LevelEventInfo), typeof(Dictionary<string, object>),
            typeof(Dictionary<string, bool>), typeof(bool), typeof(bool), typeof(bool) }));

    private static bool TryPrevious(scnEditor editor, int id, LevelEventType type,
        List<LevelEvent> matches, out bool next)
    {
        next = false;
        if (VirtualEditor.Owns(editor) || id <= 0 || !CanCopy() || !EditorExclusive(type == LevelEventType.ColorTrack ?
                "PasteTrackColorSingleTile" : "PasteHitsoundSingleTile", "get_floors") ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(EventsArray<LevelEvent>), "Add"))) return false;
        var previous = FindPredecessor(editor.events, id, type, out next);
        if (previous != null) matches.Add(previous);
        return true;
    }

    private static IEnumerable<CodeInstruction> SingleTile(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        bool color = original.Name == "PasteTrackColorSingleTile";
        if (!LoadingIL.Verified(original, code, color ? 0x9DBFEAA2u : 0x0BF346D3u)) return code;
        // Jump over only the two searches. All save, copy, remove, append and UI calls stay in the game.
        var fast = generator.DeclareLocal(typeof(bool));
        var next = generator.DeclareLocal(typeof(bool));
        var scan = generator.DefineLabel();
        var found = generator.DefineLabel();
        code[87].labels.Add(scan);
        code[94].labels.Add(found);
        code.InsertRange(87, new[] { new CodeInstruction(OpCodes.Ldloc, fast), new CodeInstruction(OpCodes.Brfalse, scan),
            new CodeInstruction(OpCodes.Ldloc, next), new CodeInstruction(OpCodes.Br, found) });
        code.InsertRange(21, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldc_I4, (int)(color ? LevelEventType.ColorTrack : LevelEventType.SetHitsound)),
            new CodeInstruction(OpCodes.Ldloc_2), new CodeInstruction(OpCodes.Ldloca, next),
            Call(nameof(TryPrevious)), new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, fast),
            new CodeInstruction(OpCodes.Brtrue, code[37].operand) });
        return code;
    }

    public static Dictionary<int, List<LevelEvent>> BucketEvents(List<LevelEvent> events, HashSet<int> selected)
    {
        var buckets = new Dictionary<int, List<LevelEvent>>(selected.Count);
        foreach (var e in events)
            if (selected.Contains(e.floor)) AddToBucket(buckets, e);
        return buckets;
    }

    private static void AddToBucket(Dictionary<int, List<LevelEvent>> buckets, LevelEvent e)
    {
        if (!buckets.TryGetValue(e.floor, out var bucket)) buckets.Add(e.floor, bucket = new());
        bucket.Add(e);
    }

    public static Dictionary<LevelEvent, int> FirstIndices(List<LevelEvent> source)
    {
        var result = new Dictionary<LevelEvent, int>(source.Count);
        for (int i = 0; i < source.Count; ++i)
            if (source[i] != null) result.TryAdd(source[i], i);
        return result;
    }

    private static bool CopyDecorations(scnEditor __instance)
    {
        if (VirtualEditor.Owns(__instance)) return true;
        var editor = __instance;
        var selected = editor.selectedDecorations;
        if (selected.Count < 4 || !EditorExclusive("MultiCopyDecorations", "get_levelData") ||
            selected.Exists(e => e == null || e.GetType() != typeof(LevelEvent))) return true;
        var source = editor.levelData.decorations;
        if (source == null || source.Exists(e => e != null && e.GetType() != typeof(LevelEvent))) return true;
        editor.clipboard.Clear();
        var first = FirstIndices(source);
        foreach (var e in selected.OrderBy(e => first.TryGetValue(e, out int i) ? i : -1).ToList())
            editor.CopyDecoration(e, clearClipboard: false);
        return false;
    }

    private static class EditorCalls
    {
        internal static readonly Action<scnEditor, scrFloor> Flash =
            AccessTools.MethodDelegate<Action<scnEditor, scrFloor>>(EditorMethod("FlashTile"));
        internal static readonly Func<scnEditor, LevelEvent, int, LevelEvent> Copy =
            AccessTools.MethodDelegate<Func<scnEditor, LevelEvent, int, LevelEvent>>(EditorMethod("CopyEvent"));
        internal static readonly Action<scnEditor, LevelEvent, int, bool> Changed =
            AccessTools.MethodDelegate<Action<scnEditor, LevelEvent, int, bool>>(EditorMethod("FloorWasCreatedOrDeleted"));
        internal static readonly AccessTools.FieldRef<scnEditor, bool> Background =
            AccessTools.FieldRefAccess<scnEditor, bool>("refreshBgSprites");
        internal static readonly AccessTools.FieldRef<scnEditor, bool> Decorations =
            AccessTools.FieldRefAccess<scnEditor, bool>("refreshDecSprites");
        internal static readonly AccessTools.FieldRef<scnEditor, int> LastCount =
            AccessTools.FieldRefAccess<scnEditor, int>("lastSelectedFloorsCount");
        internal static readonly AccessTools.FieldRef<scnEditor, scrFloor> LastFloor =
            AccessTools.FieldRefAccess<scnEditor, scrFloor>("lastSelectedFloor");
    }

    // FlashTile kills by ID between copies. An onKill callback could retarget a later event in place.
    private static bool ObservableFlash()
    {
        var manager = typeof(DOTween).Assembly.GetType("DG.Tweening.Core.TweenManager");
        if (manager == null || AccessTools.DeclaredField(manager, "_activeTweens")?.GetValue(null) is not Tween[] active ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(DOTween), "Kill", new[] { typeof(object), typeof(bool) })) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorRenderer), "TweenFlash")) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorRenderer), "SetFlash"))) return true;
        foreach (var t in active)
            if (t != null && (t.onKill != null || t is Sequence) &&
                (FlashId(t.id) || FlashId(t.stringId) || FlashId(t.target))) return true;
        return false;

        static bool FlashId(object id) => id is string s && s.StartsWith("copyFlashTween", StringComparison.Ordinal);
    }

    private static bool CopyFloors(scnEditor __instance)
    {
        if (VirtualEditor.Owns(__instance)) return true;
        var editor = __instance;
        if (editor.selectedFloors.Count < 4 || !LevelLifecycle.MainThread || !CanCopy() ||
            !EditorExclusive("MultiCopyFloors", "CopyFloor", "CopyOfFloor", "FlashTile", "get_allDecorations", "get_isOldLevel") ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorHelper), "TryGetPathInDegrees")) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "get_Item")) ||
            !scrDecorationManager.instance || ObservableFlash()) return true;
        var selected = new HashSet<int>();
        foreach (var floor in editor.selectedFloors)
        {
            if (!floor || !floor.floorRenderer || floor.floorRenderer.GetType().Assembly != typeof(FloorRenderer).Assembly)
                return true;
            selected.Add(floor.seqID);
        }
        var live = editor.allDecorations;
        if (live == null || editor.events == null || editor.events.Exists(e => e == null)) return true;
        var events = BucketEvents(editor.events, selected);
        var tiles = new Dictionary<int, List<LevelEvent>>();
        foreach (var decoration in live)
        {
            if (!decoration || decoration.sourceLevelEvent is not LevelEvent e || e.GetData() == null ||
                e["relativeTo"] is not DecPlacementType placement) return true;
            if (placement == DecPlacementType.Tile && selected.Contains(e.floor)) AddToBucket(tiles, e);
        }
        editor.clipboard.Clear();
        foreach (var floor in editor.selectedFloors)
        {
            int id = floor.seqID;
            char direction = 'R';
            float angle = 0;
            if (id != 0)
            {
                if (editor.levelData.isOldLevel)
                {
                    direction = floor.stringDirection;
                    FloorHelper.TryGetPathInDegrees(direction, out angle);
                }
                else angle = floor.floatDirection;
            }
            var copies = new List<LevelEvent>();
            var attached = new List<LevelEvent>();
            if (events.TryGetValue(id, out var matches))
                foreach (var e in matches) copies.Add(EditorCalls.Copy(editor, e, -1));
            if (tiles.TryGetValue(id, out var decorations))
                foreach (var e in decorations) attached.Add(EditorCalls.Copy(editor, e, e.floor));
            editor.clipboard.Add(new scnEditor.FloorData(direction, angle, copies, attached));
            editor.clipboardContent = scnEditor.ClipboardContent.Floors;
            EditorCalls.Flash(editor, floor);
        }
        return false;
    }

    public static void CompactRange(List<LevelEvent> events, List<LevelEvent> decorations,
        int first, int last, Action<LevelEvent> removed = null)
    {
        int count = last - first + 1;
        var buckets = new List<LevelEvent>[count];
        int write = 0;
        for (int i = 0; i < events.Count; ++i)
        {
            var e = events[i];
            if (e.floor >= first && e.floor <= last)
                (buckets[e.floor - first] ??= new()).Add(e);
            else
            {
                if (e.floor > last) e.floor -= count;
                if (write != i) events[write] = e;
                ++write;
            }
        }
        events.RemoveRange(write, events.Count - write);
        foreach (var e in decorations)
            if (e.floor > first) e.floor = Math.Max(first, e.floor - count);
        foreach (var bucket in buckets)
        {
            if (bucket == null) continue;
            foreach (var e in bucket)
            {
                e.floor = first;
                removed?.Invoke(e);
            }
        }
    }

    private static bool RegularPath(scnEditor editor, int deleted)
    {
        var floors = editor.floors;
        var data = editor.levelData;
        if (editor.lockPathEditing || data?.angleData == null || data.pathData == null || floors == null ||
            (data.isOldLevel ? data.pathData.Length : data.angleData.Count) != floors.Count - 1 - deleted) return false;
        for (int i = 0; i < floors.Count; ++i)
        {
            var f = floors[i];
            if (!f || f.isFake || f.seqID != i || f.GetType() != typeof(scrFloor)) return false;
        }
        return true;
    }

    private static bool RegularSelection(scnEditor editor)
    {
        int previous = -1;
        foreach (var floor in editor.selectedFloors)
        {
            if (!floor || (uint)floor.seqID >= (uint)editor.floors.Count ||
                !ReferenceEquals(floor, editor.floors[floor.seqID]) ||
                (previous >= 0 && floor.seqID != previous + 1)) return false;
            previous = floor.seqID;
        }
        return previous >= 0;
    }

    private static bool PlainEvents(LevelData data, int max, HashSet<LevelEvent> seen)
    {
        if (data.levelEvents == null || data.decorations == null) return false;
        var dictionaries = new HashSet<Dictionary<string, object>>();
        foreach (var e in data.levelEvents)
        {
            if (!Plain(e) || !dictionaries.Add(e.GetData()) ||
                e.eventType == LevelEventType.CustomBackground && e["bgImage"] is not string ||
                !ValidTile(e, "startTile") || !ValidTile(e, "endTile")) return false;
        }
        foreach (var e in data.decorations)
            if (!Plain(e) || !dictionaries.Add(e.GetData())) return false;
        return true;

        bool Plain(LevelEvent e) => e != null && !e.locked && !e.isFake && e.GetType() == typeof(LevelEvent) &&
            (uint)e.floor <= (uint)max && seen.Add(e) && e.info != null && e.GetData() != null;
        static bool ValidTile(LevelEvent e, string key) =>
            !e.GetData().TryGetValue(key, out var value) || value is Tuple<int, TileRelativeTo>;
    }

    private static bool UnobservedPath() => LevelLifecycle.MainThread &&
        EditorExclusive("get_floors", "get_levelData", "get_isOldLevel", "get_events", "get_decorations",
            "EventHasBackgroundSprite", "OffsetFloorIDsInEvents") &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "get_IsDecoration")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "get_Item")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "GetData"));

    private static bool CanDelete(scnEditor editor, string operation)
    {
        if (VirtualEditor.Owns(editor) || editor.lockPathEditing || !UnobservedPath() || !EditorExclusive(operation, "DeleteFloor", "SaveState", "UpdateSelectedFloor",
                "SelectionIsSingle", "RemoveCharFloor", "RemoveFloatFloor", "FloorWasCreatedOrDeleted") ||
            !RenderGuard.Exclusive(AccessTools.DeclaredConstructor(typeof(SaveStateScope),
                new[] { typeof(scnEditor), typeof(bool), typeof(bool), typeof(bool) })) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(SaveStateScope), "Dispose")) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "set_Item")) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "TryGet")
                .MakeGenericMethod(typeof(Tuple<int, TileRelativeTo>)))) return false;
        return RegularSelection(editor);
    }

    // The first stock deletion delivers any pending selection notification. Revalidate after that callback.
    // The last stock deletion owns the remake, subsequent notification and selection.
    private static bool DeleteMiddle(scnEditor editor, int first, int last)
    {
        if (first < 1 || first > last || editor.changingState <= 0 ||
            EditorCalls.LastCount(editor) != editor.selectedFloors.Count ||
            (editor.SelectionIsSingle() && EditorCalls.LastFloor(editor) != editor.selectedFloors[0]) ||
            !RegularPath(editor, 1) || last >= editor.floors.Count - 2 ||
            !PlainEvents(editor.levelData, editor.floors.Count - 2, new())) return false;
        using (new SaveStateScope(editor))
        {
            CompactRange(editor.events, editor.decorations, first, last, e =>
            {
                if (editor.EventHasBackgroundSprite(e)) EditorCalls.Background(editor) = true;
                if (e.IsDecoration) EditorCalls.Decorations(editor) = true;
                EditorCalls.Changed(editor, e, first, false);
            });
            EditorCalls.Decorations(editor) = true;
            var data = editor.levelData;
            if (data.isOldLevel) data.pathData = data.pathData.Remove(first - 1, last - first + 1);
            else data.angleData.RemoveRange(first - 1, last - first + 1);
        }
        return true;
    }

    private static IEnumerable<CodeInstruction> DeleteFloors(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        var (hash, check, afterFirst, final) = original.Name switch
        {
            "DeleteSubsequentFloors" => (0xD6455B24u, 17, 31, 38),
            "DeletePrecedingFloors" => (0xABE4CE1Fu, 19, 25, 32),
            _ => (0xA64DD626u, 28, 36, 48)
        };
        if (!LoadingIL.Verified(original, code, hash)) return code;
        var eligible = generator.DeclareLocal(typeof(bool));
        var resume = generator.DefineLabel();
        var remake = generator.DefineLabel();
        code[afterFirst].labels.Add(resume);
        code[final].labels.Add(remake);
        var middle = new List<CodeInstruction> {
            new(OpCodes.Ldloc, eligible), new(OpCodes.Brfalse, resume),
            new(OpCodes.Ldc_I4_0), new(OpCodes.Stloc, eligible), new(OpCodes.Ldarg_0) };
        // Bounds are the original loop locals before their first decrement.
        if (original.Name == "DeleteSubsequentFloors")
        {
            middle.Add(new(OpCodes.Ldloc_1));
            middle.Add(new(OpCodes.Ldc_I4_1));
            middle.Add(new(OpCodes.Add));
            middle.Add(new(OpCodes.Ldloc_2));
            middle.Add(new(OpCodes.Ldc_I4_1));
        }
        else
        {
            bool preceding = original.Name == "DeletePrecedingFloors";
            middle.Add(new(preceding ? OpCodes.Ldc_I4_1 : OpCodes.Ldloc_1));
            middle.Add(new(preceding ? OpCodes.Ldloc_1 : OpCodes.Ldloc_2));
            middle.Add(new(OpCodes.Ldc_I4_2));
        }
        middle.Add(new(OpCodes.Sub));
        middle.Add(Call(nameof(DeleteMiddle)));
        middle.Add(new(OpCodes.Brtrue, remake));
        code.InsertRange(afterFirst, middle);
        code.InsertRange(check, new[] { new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldstr, original.Name), Call(nameof(CanDelete)),
            new CodeInstruction(OpCodes.Stloc, eligible) });
        return code;
    }

    public static void InsertPath(LevelData data, int start, List<object> clipboard)
    {
        if (data.isOldLevel)
        {
            var chars = new char[clipboard.Count];
            for (int i = 0; i < chars.Length; ++i) chars[i] = ((scnEditor.FloorData)clipboard[i]).stringDirection;
            data.pathData = data.pathData.Insert(start, new string(chars));
        }
        else
        {
            var angles = new float[clipboard.Count];
            for (int i = 0; i < angles.Length; ++i) angles[i] = ((scnEditor.FloorData)clipboard[i]).floatDirection;
            data.angleData.InsertRange(start, angles);
        }
    }

    private static bool TryInsert(scnEditor editor, int start, bool decorations)
    {
        if (VirtualEditor.Owns(editor)) return false;
        var clipboard = editor.clipboard;
        if (clipboard.Count < 4 || !UnobservedPath() || !EditorExclusive("PasteFloors") || !CanCopy() ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(EventsArray<LevelEvent>), "Add")) ||
            !RegularPath(editor, 0) || !RegularSelection(editor) || editor.selectedFloors.Count != 1 ||
            editor.selectedFloors[0].seqID != start) return false;
        var seen = new HashSet<LevelEvent>();
        if (!PlainEvents(editor.levelData, editor.floors.Count - 1 + clipboard.Count, seen)) return false;
        foreach (object item in clipboard)
        {
            if (item is not scnEditor.FloorData floor || floor.levelEventData == null ||
                (decorations && floor.attachedDecorations?.Count != 0)) return false;
            foreach (var e in floor.levelEventData)
                if (e == null || e.isFake || e.locked || e.GetType() != typeof(LevelEvent) || !seen.Add(e) || !Valid(e) ||
                    (e.eventType == LevelEventType.CustomBackground && e["bgImage"] is not string)) return false;
        }
        InsertPath(editor.levelData, start, clipboard);
        return true;
    }

    private static IEnumerable<CodeInstruction> InsertFloors(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x8141DAA4)) return code;
        var inserted = generator.DeclareLocal(typeof(bool));
        code.InsertRange(73, new[] { new CodeInstruction(OpCodes.Ldloc, inserted),
            new CodeInstruction(OpCodes.Brtrue, code[89].operand) });
        code.InsertRange(61, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldloc_1),
            new CodeInstruction(OpCodes.Ldarg_1), Call(nameof(TryInsert)), new CodeInstruction(OpCodes.Stloc, inserted) });
        return code;
    }

    private static readonly MethodInfo quit = AccessTools.DeclaredMethod(typeof(scnEditor), "TryApplicationQuit", Type.EmptyTypes);
    private static readonly List<(int scene, WeakReference<scnEditor> editor)> editors = new();
    private static bool subscribed;

    private static void TrackEditor(scnEditor __instance, bool __runOriginal)
    {
        if (!__runOriginal || !__instance) return;
        editors.Add((__instance.gameObject.scene.handle, new WeakReference<scnEditor>(__instance)));
        if (subscribed) return;
        SceneManager.sceneUnloaded += Closed;
        subscribed = true;
    }

    private static void Closed(Scene scene)
    {
        for (int i = editors.Count - 1; i >= 0; --i)
        {
            var record = editors[i];
            if (record.scene != scene.handle) continue;
            editors.RemoveAt(i);
            if (!record.editor.TryGetTarget(out var editor) || ReferenceEquals(editor, null) || editor) continue;
            if (Delegate.CreateDelegate(typeof(Func<bool>), editor, quit, false) is Func<bool> callback &&
                callback.Method == quit && ReferenceEquals(callback.Target, editor))
            {
                Application.wantsToQuit -= callback;
                PotatoStats.EditorsReleased++;
            }
        }
    }

    internal static void Unsubscribe()
    {
        if (subscribed) SceneManager.sceneUnloaded -= Closed;
        subscribed = false;
        editors.Clear();
    }

    private static readonly MethodInfo pick = AccessTools.DeclaredMethod(typeof(scnEditor), "ObjectsAtMouse", Type.EmptyTypes);
    private static readonly AccessTools.FieldRef<List<scrFloor>, int> version =
        ListFields<scrFloor>.Version;
    private static bool picking;
    private struct ReadPositions : IJobParallelForTransform
    {
        [WriteOnly] public NativeArray<Vector3> Positions;
        public void Execute(int index, TransformAccess transform) => Positions[index] = transform.position;
    }

    private static IEnumerable<CodeInstruction> PickFloors(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var getter = AccessTools.PropertyGetter(typeof(scnEditor), "floors");
        int at = code.FindIndex(c => c.Calls(getter));
        var distanceMethod = AccessTools.DeclaredMethod(typeof(Vector2), "Distance", new[] { typeof(Vector2), typeof(Vector2) });
        int distance = code.FindIndex(c => c.Calls(distanceMethod));
        if (at < 1 || at + 1 >= code.Count || at != code.FindLastIndex(c => c.Calls(getter)) ||
            !code[at+1].Calls(AccessTools.Method(typeof(List<scrFloor>), "GetEnumerator")) ||
            distance <= at || code[distance-1].opcode != OpCodes.Ldloc_1 ||
            pick.GetMethodBody().LocalVariables.Count < 2 || pick.GetMethodBody().LocalVariables[1].LocalType != typeof(Vector2) ||
            code[at].blocks.Count != 0 || code[at+1].blocks.Count != 0 || code[at+1].labels.Count != 0)
            Main.Warn("ObjectsAtMouse: unexpected cursor or enumeration, using stock");
        else code.InsertRange(at+1, new[] { new CodeInstruction(OpCodes.Ldloc_1),
            CodeInstruction.Call(typeof(EditorSnapshotAndBatchModule), nameof(Nearby)) });
        return code;
    }

    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    private static List<scrFloor> Nearby(List<scrFloor> floors, Vector2 cursor)
    {
        if (VirtualTileRuntime.Owns(floors)) return VirtualTileRuntime.Pool.Residents;
        if (version == null || picking || floors == null || floors.Count < 2000 || !LevelLifecycle.MainThread ||
            !ADOBase.isEditingLevel || !Finite(cursor.x) || !Finite(cursor.y) || !RenderGuard.Exclusive(pick) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorMesh), "GenerateCollider")) ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrFloor), "GenerateCollider"))) return floors;
        PotatoStats.GuardAttempts++;
        picking = true;
        try
        {
            int stamp = version(floors), generation = LevelLifecycle.FloorGeneration;
            var transforms = new Transform[floors.Count];
            using var distinct = ScratchHashSet<Transform>.Rent();
            for (int i = 0; i < transforms.Length; ++i)
            {
                var f = floors[i];
                if (!f || f.GetType() != typeof(scrFloor) || f.seqID != i) return floors;
                var transform = f.transform;
                if (!transform || !distinct.Value.Add(transform)) return floors;
                transforms[i] = transform;
            }
            using var access = new TransformAccessArray(transforms);
            using var positions = new NativeArray<Vector3>(transforms.Length, Allocator.TempJob);
            var job = new ReadPositions { Positions = positions };
            job.ScheduleReadOnly(access, 64).Complete();
            if (version(floors) != stamp || generation != LevelLifecycle.FloorGeneration ||
                !ReferenceEquals(floors, scnEditor.instance.floors)) return floors;
            float radius = scrFloor.LongDimensions.magnitude + 0.25f;
            var nearby = new List<scrFloor>();
            for (int i = 0; i < transforms.Length; i++)
            {
                var p = positions[i];
                if (!transforms[i] || !ReferenceEquals(floors[i].transform, transforms[i]) ||
                    !Finite(p.x) || !Finite(p.y)) return floors;
                if (WithinRadius(p, cursor, radius)) nearby.Add(floors[i]);
            }
            PotatoStats.BulkPicks++;
            return nearby;
        }
        catch (Exception) { PotatoStats.GuardFallbacks++; return floors; }
        finally { picking = false; }
    }

    internal static bool WithinRadius(Vector3 position, Vector2 cursor, float radius) =>
        ((Vector2)position - cursor).sqrMagnitude <= radius * radius;

    private static IEnumerable<CodeInstruction> Snapshot(IEnumerable<CodeInstruction> instructions)
    {
        var copy = AccessTools.DeclaredMethod(typeof(LevelData), "Copy", Type.EmptyTypes);
        var code = new List<CodeInstruction>(instructions);
        int at = code.FindIndex(c => c.Calls(copy));
        if (at < 0 || code[at].blocks.Count != 0 || code.FindLastIndex(c => c.Calls(copy)) != at) return code;
        code[at].opcode = OpCodes.Ldarg_2;
        code[at].operand = null;
        code.Insert(at + 1, CodeInstruction.Call(typeof(EditorSnapshotAndBatchModule), nameof(CopyIfChanged)));
        return code;
    }

    private static bool Observed(Type type, string method) =>
        Harmony.GetPatchInfo(AccessTools.DeclaredMethod(type, method))?.Owners.Count > 0;

    private static bool Valid(LevelEvent e) => e?.info != null && e.GetData() != null && e.disabled != null &&
        GCS.levelEventTypeString != null && GCS.levelEventTypeString.ContainsKey(e.eventType);

    private static LevelData CopyIfChanged(LevelData data, bool changed)
    {
        if (VirtualEditor.Owns(data)) throw new InvalidOperationException("Cannot snapshot a virtual facade");
        if (changed || data.angleData == null || data.levelEvents == null || data.decorations == null ||
            !Valid(data.songSettings) || !Valid(data.levelSettings) || !Valid(data.trackSettings) ||
            !Valid(data.backgroundSettings) || !Valid(data.cameraSettings) || !Valid(data.miscSettings) ||
            !Valid(data.eventSettings) || !Valid(data.decorationSettings) ||
            Observed(typeof(LevelData), "Copy") || Observed(typeof(LevelEvent), "Copy") ||
            Observed(typeof(PropertyControl_DecorationsList), "OnDecorationUpdate")) return data.Copy();
        foreach (var e in data.levelEvents) if (!Valid(e)) return data.Copy();
        foreach (var e in data.decorations) if (!Valid(e)) return data.Copy();
        if (data.decorations.Count > 0 && scnEditor.instance != null)
            scnEditor.instance.propertyControlDecorationsList.OnDecorationUpdate();
        return null;
    }

    private static bool HideAll(bool ___forceHideAll)
    {
        var editor = scnEditor.instance;
        if (!editor || !scrDecorationManager.instance || Observed(typeof(scnEditor), "ForceHideEvent") ||
            Observed(typeof(scnEditor), "UpdateEventVisibility")) return true;
        var list = editor.allDecorations;
        if (list == null) return true;
        var first = new Dictionary<LevelEvent, scrDecoration>(list.Count);
        foreach (var decoration in list)
        {
            if (!decoration || decoration.sourceLevelEvent == null ||
                decoration.GetType().Assembly != typeof(scrDecoration).Assembly) return true;
            first.TryAdd(decoration.sourceLevelEvent, decoration);
        }
        foreach (var decoration in list)
        {
            var e = decoration.sourceLevelEvent;
            decoration.forceHide = ___forceHideAll;
            var target = first[e];
            target.SetVisible(e.visible && !target.forceHide);
        }
        return false;
    }

    public static bool TryWeld(List<Vector2> polygon, List<int> connections, List<Vector2> inset, int start, int count)
    {
        if (polygon == null || connections == null || inset == null || ReferenceEquals(polygon, inset) ||
            polygon.Count != connections.Count || start <= 0 || count <= 0 ||
            count > polygon.Count - start || count > inset.Count - start) return false;
        for (int i = 0; i < connections.Count; ++i)
            if (connections[i] != i) return false;
        inset.RemoveRange(start, count);
        int end = start + count;
        for (int i = start; i < end; ++i) connections[i] = start - 1;
        for (int i = end; i < connections.Count; ++i) connections[i] = i - count;
        return true;
    }

    private static readonly Owned positions = new("GetPositions"), angleBetween = new("SmallestAngleBetweenTwoAngles"),
        generate = new("GenerateMesh"), weld = new("WeldConnectionsForVertices"), weldOne = new("WeldWithPreviousVertexConnection");

    // Harmony unpacks a method's whole patch record for every question, and one frame can build a thousand meshes.
    // It stores a new record on every change, so the answer holds while the record is the same object.
    private sealed class Owned
    {
        private static readonly Dictionary<MethodBase, byte[]> records = AccessTools.Field(
            typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState"), "state")?.GetValue(null) as Dictionary<MethodBase, byte[]>;
        internal readonly MethodInfo Method;
        private byte[] record;
        private bool known, exclusive;

        internal Owned(string name) => Method = AccessTools.DeclaredMethod(typeof(FloorMesh), name);

        internal bool Exclusive()
        {
            if (records == null || Method == null) return RenderGuard.Exclusive(Method);
            records.TryGetValue(Method, out var current);
            if (known && ReferenceEquals(current, record)) return exclusive;
            (record, known) = (current, true);
            return exclusive = RenderGuard.Exclusive(Method);
        }
    }

    private static bool StockGeometry() => positions.Exclusive() && angleBetween.Exclusive() && generate.Exclusive();

    private static bool Weld(List<Vector2> __0, List<int> __1, List<Vector2> __2, int __3, int __4) =>
        !StockGeometry() || !weld.Exclusive() || !weldOne.Exclusive() || !TryWeld(__0, __1, __2, __3, __4);

    private static IEnumerable<CodeInstruction> Hexagon(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x496F1CDD)) return code;
        var stock = generator.DeclareLocal(typeof(bool));
        // Local 17 is the exact array assigned to Mesh.vertices at the start of the hexagon branch.
        foreach (int getter in new[] { 294, 283, 264, 253 })
        {
            code[getter] = Call(nameof(HexVertices));
            code.InsertRange(getter, new[] { code[151].Clone(), new CodeInstruction(OpCodes.Ldloc, stock) });
        }
        code.InsertRange(153, new[] { Call(nameof(StockGeometry)), new CodeInstruction(OpCodes.Stloc, stock) });
        return code;
    }

    private static Vector3[] HexVertices(Mesh mesh, Vector3[] vertices, bool stockGeometry) =>
        stockGeometry ? vertices : mesh.vertices;

    private static IEnumerable<CodeInstruction> Mesh(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x08BF9F4D)) return code;
        // Leave the sprite branch, public dictionary, generator and mesh assignment untouched.
        code.RemoveRange(4, 34);
        code.Insert(4, new CodeInstruction(OpCodes.Ldarg_0));
        code.Insert(5, CodeInstruction.Call(typeof(EditorSnapshotAndBatchModule), nameof(MeshKey)));
        return code;
    }

    private static string MeshKey(FloorMesh mesh) => FormatKey(mesh._angle0, mesh._angle1, mesh._width,
        mesh._length, mesh._curvaturePoints, mesh._isHexagon, mesh._useFInset2);

    private static string FormatKey(float a, float b, float w, float l, int curvature, bool hex, bool inset)
    {
        var current = NumberFormatInfo.CurrentInfo;
        if (!current.IsReadOnly) return $"{a},{b},{w},{l},{curvature}";
        if (format != current) { keys.Clear(); format = current; }
        var key = (BitConverter.SingleToInt32Bits(a), BitConverter.SingleToInt32Bits(b),
            BitConverter.SingleToInt32Bits(w), BitConverter.SingleToInt32Bits(l),
            curvature, hex, inset);
        if (keys.TryGetValue(key, out string text)) return text;
        if (keys.Count >= 4096) keys.Clear();
        return keys[key] = $"{a},{b},{w},{l},{curvature}";
    }
}
