using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ADOFAI;
using ADOFAI.Editor;
using ADOFAI.Editor.Actions;
using ADOFAI.Editor.Panels;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;
using Op = ADOFAI.FloorHelper.TransformOperation;
using static Potato.LogicalSelection;
using static Potato.EditorView;

namespace Potato;

internal static partial class EditorHooks
{
    private static HarmonyMethod Hook(string name, int priority = Priority.First) =>
        name == null ? null : new HarmonyMethod(typeof(EditorHooks), name) { priority = priority };

    internal static void Install(Harmony harmony)
    {
        var callback = SpeedCallback();
        void Patch(Type type, string name, string prefix, string post = null, string il = null, int overloads = 1)
        {
            var targets = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && !m.IsStatic).ToArray();
            if (targets.Length != overloads) throw new MissingMethodException(type.FullName, name);
            foreach (var target in targets)
                harmony.Patch(target, Hook(prefix), Hook(post, Priority.Last), Hook(il, Priority.Last));
        }
        void Editor(string name, string prefix, int overloads = 1) =>
            Patch(typeof(scnEditor), name, prefix, overloads: overloads);
        void Many(string names, string prefix)
        {
            foreach (string name in names.Split(' ')) Editor(name, prefix);
        }
        Many("SelectFloor MultiSelectFloors DeselectFloors DeselectAllFloors SelectBookmark SelectBookmarkOrFloor MoveCameraToFloor", nameof(Selection));
        Editor("SelectFloorInfo", nameof(Selection), 2);
        Many("SelectFirstFloor NextFloor PreviousFloor", nameof(Neighbor));
        Many("SelectionIsEmpty SelectionIsSingle", nameof(SelectionTest));
        Many("DrawFloorNums DrawFloorOffsetLines DrawHolds DrawMultiPlanet ClearFloorGlows ShowSelectedColor ShowDeselectedColor UpdateSelectedFloor", nameof(Stock));
        Many("ShowEventIndicators DestroyEventIndicators", nameof(Indicators));
        Editor("ObjectsAtMouse", nameof(Objects));
        Editor("SmartObjectSelect", nameof(Smart));
        Editor("HandleMouseActions", nameof(Mouse));
        Many("CycleObjectSelection DragTilesStart DragTiles", nameof(Pointer));
        Many("DragEventIndicatorStart DragEventIndicator", nameof(IndicatorDrag));
        // SelectDecoration already deselects for plain clicks. Its list callback would
        // also clear the retained floor and the new decoration on Ctrl/Shift clicks.
        Editor("OnDecorationSelected", nameof(Stock));
        Patch(typeof(scnEditor), "SelectDecoration", nameof(Decoration), nameof(DecorationChanged), overloads: 2);
        foreach (string name in new[] { "DeselectDecoration", "DeselectAllDecorations" })
            Patch(typeof(scnEditor), name, null, nameof(DecorationChanged));
        Editor("HandleKeyboardActions", nameof(Keyboard));
        Patch(typeof(scnEditor), "LateUpdate", nameof(FinishNavigation));
        Patch(typeof(scnEditor), "ShowFindFloorPanel", null, nameof(FindOpened));
        foreach (string action in ("SelectFirstFloor SelectNextFloor SelectPreviousFloor MoveSelectionLeft MoveSelectionRight " +
                 "SelectLastFloor SelectToFirstFloor SelectToLastFloor ToggleFloorNums PasteFloor PasteFloorWithoutDecorations " +
                 "PasteEvents CutFloor ToggleBookmark CreatePentagon CreateUpsideDownPentagon CreateHeptagon CreateUpsideDownHeptagon").Split(' '))
            Patch(typeof(scnEditor).Assembly.GetType("ADOFAI.Editor.Actions." + action + "EditorAction", true), "Execute", nameof(Action));
        Editor("DeleteFloor", nameof(DeleteFloor));
        Editor("CopyOfFloor", nameof(CopyOf));
        Editor("CreateFloor", nameof(Edit), 2);
        Many("CreateFloorWithCharOrAngle CreateArbitraryFloor CreateArbitraryMidspin InsertCharFloor InsertFloatFloor " +
             "DeleteSingleSelection DeleteMultiSelection DeletePrecedingFloors DeleteSubsequentFloors DeleteMultiSelectionDecorations " +
             "FlipFloor FlipSelection RotateFloor RotateSelection RotateFloor180 RotateSelection180 CopyFloor CutFloor " +
             "MultiCopyFloors MultiCutFloors PasteFloors PasteEvents CopyTrackColor PasteTrackColor PasteTrackColorSingleTile " +
             "CopyHitSound PasteHitsoundSingleTile CopyDecoration MultiCopyDecorations CutDecoration MultiCutDecorations " +
             "PasteDecorations DuplicateDecorations AddEventAtSelected AddEvent RemoveEvent RemoveEvents RemoveEventAtSelected " +
             "EnableEvent ShowEvent LockEvent", nameof(Edit));
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(scnEditor)).Where(m => m.Name == "AddDecoration"))
            harmony.Patch(method, Hook(method.ReturnType == typeof(void) ? nameof(InsertDecoration) : nameof(NewDecoration)));
        Editor("GetFloorEvents", nameof(GetEvents));
        Editor("GetSelectedFloorEvents", nameof(GetSelectedEvents));
        Editor("SearchByComment", nameof(Search));
        Editor("ApplyEventsToFloors", nameof(Apply));
        Patch(typeof(PropertyControl), "ApplyTileChanges", nameof(TileChanges));
        Patch(typeof(PropertyControl_File), "ProcessFile", nameof(FileInput), nameof(FileChanged));
        Patch(typeof(BrowseButton), "BrowseFile", nameof(Browse));
        Patch(typeof(PropertiesPanel), "SetProperties", null, nameof(PropertiesSet));
        Patch(typeof(EventIndicator), "LateUpdate", null, nameof(IndicatorOrder));
        Patch(typeof(scnEditor), "UpdateDecorationObject", null, nameof(DecorationEdited));
        Patch(typeof(scnEditor), "UpdateEventVisibility", nameof(EventVisibility));
        Patch(typeof(scnEditor), "UpdateDecorationObjects", null, nameof(DecorationMoved));
        Patch(typeof(scnEditor), "ForceHideEvent", null, nameof(DecorationMoved));
        Patch(typeof(scnEditor), "ForceLockEvent", null, nameof(DecorationMoved));
        Patch(typeof(PropertyControl_DecorationsList), "OnItemDropSides", nameof(Reorder));
        foreach (string name in new[] { "ToggleHideAll", "ToggleLockAll", "ApplyOnDecorationUpdate" })
            Patch(typeof(PropertyControl_DecorationsList), name, null, nameof(ForceRows));
        Patch(typeof(PropertyControl_DecorationsList), "FilterSearchResults", null, il: nameof(ListRows));
        Patch(typeof(ListItem_Decoration), "SetEvent", null, il: nameof(ListRows));
        Patch(typeof(SaveStateScope), "Dispose", null, nameof(Scope));
        Patch(typeof(InspectorPanel), "ShowTabsForFloor", nameof(Tabs));
        Patch(typeof(InspectorPanel), "ShowPanelOfEvent", nameof(ShowEvent));
        Patch(typeof(InspectorPanel), "ShowPanel", nameof(Panel), nameof(Opened), nameof(PanelIL));
        Patch(typeof(InspectorTab), "SetSelected", null, il: nameof(PanelIL));
        Patch(typeof(CycleButtons), "CycleEvent", nameof(Cycle));
        Patch(typeof(ListItem), "SelectFloorButton", nameof(Item));
        Patch(typeof(ListItem_Event), "SelectItemButton", nameof(Item));
        Patch(typeof(PropertyControl_Text), "GoToFloorButton", nameof(GoTo));
        foreach (var name in new[] { "Search", "Next", "Prev" }) Patch(typeof(FindCommentPanel), name, nameof(Comment));
        Patch(typeof(PropertyControl_EventsList), "FilterSearchResults", nameof(Filter));
        Patch(typeof(PropertyControl_List), "ApplyUpdateList", nameof(ListUpdate));
        Patch(typeof(PropertyControl_List), "AdjustItemListScrollRect", nameof(Adjust), overloads: 2);
        foreach (string method in new[] { "SelectPreviousItem", "SelectNextItem", "BeginDrag" })
            Patch(typeof(PropertyControl_List), method, nameof(ListAction));
        Patch(typeof(PropertyControl_List), "SelectItemsInRange", nameof(ListAction), il: nameof(ListRows));
        Patch(typeof(PropertyControl_List), "Update", null, nameof(ListKeys), nameof(ListCount));
        harmony.Patch(callback, transpiler: Hook(nameof(SpeedIL), Priority.Last));
    }

    private static bool Stock(scnEditor __instance) => !Try(__instance, out _);

    private static void FinishNavigation(scnEditor __instance)
    {
        if (Try(__instance, out var v)) v.FinishNavigation();
    }

    private static void FindOpened(scnEditor __instance, bool __0)
    {
        if (__0 && Try(__instance, out var v)) v.Info();
    }

    private static bool SelectionTest(scnEditor __instance, MethodBase __originalMethod, ref bool __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.Count == (__originalMethod.Name == "SelectionIsSingle" ? 1 : 0);
        return false;
    }

    private static bool Neighbor(scnEditor __instance, MethodBase __originalMethod, object[] __args, ref scrFloor __result)
    {
        if (!Try(__instance, out var v)) return true;
        if (__args.Length == 0) __result = v.Select(0, false, true) ? v.Proxy(0) : null;
        else
        {
            int id = v.Id((scrFloor)__args[0]);
            __result = id < 0 ? null : v.Proxy(id + (__originalMethod.Name == "NextFloor" ? 1 : -1));
        }
        return false;
    }

    private static bool Selection(scnEditor __instance, MethodBase __originalMethod, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        int Clamp(int i) => Math.Clamp(i, 0, v.Document.Count - 1);
        switch (__originalMethod.Name)
        {
            case "SelectFloor": v.Select(v.Id((scrFloor)__args[0]), false, (bool)__args[1]); break;
            case "MultiSelectFloors":
                int a = v.Id((scrFloor)__args[0]), b = v.Id((scrFloor)__args[1]);
                if (a >= 0 && b >= 0) v.ChangeSelection((bool)__args[2] || v.Capture().Anchor != b ? Range(a, b) : Range(b, a));
                break;
            case "SelectFloorInfo": v.Info(); break;
            case "MoveCameraToFloor": v.Jump(v.Id((scrFloor)__args[0])); break;
            case "SelectBookmark":
                int steps = (int)__args[0];
                if ((bool)__args[1] && v.Count == 0) { v.Select(steps < 0 ? 0 : v.Document.Count - 1, false, true); break; }
                int origin = (bool)__args[1] && v.Count > 0 ? steps < 0 ? v.First : v.LastId : 0;
                v.Select(Clamp(v.Document.Bookmark(origin, steps)), false, true);
                break;
            case "SelectBookmarkOrFloor":
                int.TryParse(__instance.findValue.control.text, out int value);
                int id = Clamp(value);
                if (__instance.findType.control.text == nameof(FindFloorType.Bookmark)) id = v.Document.Bookmark(0, id);
                v.Select(Clamp(id), false, true);
                break;
            default: v.ChangeSelection(Empty); break;
        }
        return false;
    }

    private static bool Keyboard(scnEditor __instance, EditorKeybindManager ___keybindManager, bool ___showingPopup)
    {
        if (!Try(__instance, out var v)) return true;
        if (!v.Editing) { v.RepeatKey = KeyCode.None; return ___showingPopup; }
        if (__instance.userIsEditingAnInputField || ___showingPopup || __instance.prefsContainer.gameObject.activeSelf ||
            __instance.particleEditorContainer.gameObject.activeSelf) { v.RepeatKey = KeyCode.None; return true; }
        // Stock dispatches GetKeyDown only. Repeat just the unmodified, singly bound arrows.
        if (Input.GetKeyDown(KeyCode.LeftArrow) || Input.GetKeyDown(KeyCode.RightArrow))
        {
            var key = Input.GetKeyDown(KeyCode.RightArrow) ? KeyCode.RightArrow : KeyCode.LeftArrow;
            var bindingKey = new EditorKeybind(key);
            v.RepeatKey = KeyCode.None;
            if (bindingKey.IsPressed() && ___keybindManager.dictionary.TryGetValue(bindingKey, out var actions) &&
                actions.Count == 1 && (key == KeyCode.RightArrow ? actions[0] is SelectNextFloorEditorAction :
                    actions[0] is SelectPreviousFloorEditorAction))
            {
                v.RepeatKey = key;
                v.RepeatAt = Time.unscaledTime + .3f;
            }
        }
        else if (v.RepeatKey != KeyCode.None)
        {
            if (!new EditorKeybind(v.RepeatKey).IsHeld() || Input.anyKeyDown || v.Count == 0)
                v.RepeatKey = KeyCode.None;
            else if (Time.unscaledTime >= v.RepeatAt)
            {
                int steps = Math.Min(8, 1 + (int)((Time.unscaledTime - v.RepeatAt) * 60));
                v.RepeatAt = Math.Max(v.RepeatAt + steps / 60f, Time.unscaledTime);
                for (int i = 0; i < steps; i++)
                    if (!v.Select(v.RepeatKey == KeyCode.RightArrow ? v.LastId + 1 : v.First - 1, false, true)) break;
                return false;
            }
        }
        var angle = new EditorKeybind(KeyModifier.Control, KeyCode.Return);
        if (angle.IsPressed() && !___keybindManager.dictionary.ContainsKey(angle) &&
            __instance.floorButtonArbitrary.gameObject.activeInHierarchy)
        {
            v.ReplaceAngle();
            return false;
        }
        var binding = new EditorKeybind(KeyModifier.Control, KeyCode.A);
        if (!binding.IsPressed() || ___keybindManager.dictionary.ContainsKey(binding)) return true;
        v.ChangeSelection(Range(0, v.Document.Count - 1));
        return false;
    }

    private static bool Action(object __instance, scnEditor __0)
    {
        if (!Try(__0, out var v)) return true;
        if (!v.Editing) return false;
        int last = v.Document.Count - 1;
        switch (__instance)
        {
            case CreatePentagonEditorAction: v.Polygon(5, 72f); break;
            case CreateUpsideDownPentagonEditorAction: v.Polygon(5, -72f); break;
            case CreateHeptagonEditorAction: v.Polygon(7, 51.42857f); break;
            case CreateUpsideDownHeptagonEditorAction: v.Polygon(7, -51.42857f); break;
            case SelectFirstFloorEditorAction: v.Select(0, false, true); break;
            case SelectLastFloorEditorAction: v.Select(last, false, true); break;
            case ToggleFloorNumsEditorAction: __0.showFloorNums = !__0.showFloorNums; break;
            case PasteFloorEditorAction: v.Paste(false, true); break;
            case PasteFloorWithoutDecorationsEditorAction: v.Paste(false, false); break;
            case PasteEventsEditorAction e: v.Paste(true, AccessTools.FieldRefAccess<PasteEventsEditorAction, bool>(e, "alsoPasteDecorations")); break;
            case CutFloorEditorAction:
                if (v.Count > 0) v.Copy(v.Capture(), true, false, false);
                else if (!__0.SelectionDecorationIsEmpty()) v.CopyDecorations(null, true, true);
                break;
            default:
                if (v.Count == 0) break;
                switch (__instance)
                {
                    case SelectNextFloorEditorAction: v.Select(v.LastId + 1, false, true); break;
                    case SelectPreviousFloorEditorAction: v.Select(v.First - 1, false, true); break;
                    case MoveSelectionLeftEditorAction: v.Select(v.Capture().Focus - 1, true, true); break;
                    case MoveSelectionRightEditorAction: v.Select(v.Capture().Focus + 1, true, true); break;
                    case SelectToFirstFloorEditorAction: v.Select(0, true, true); break;
                    case SelectToLastFloorEditorAction: v.Select(last, true, true); break;
                    case ToggleBookmarkEditorAction: v.Add(v.First, E.Bookmark, true); break;
                }
                break;
        }
        return false;
    }

    private static bool DeleteFloor(scnEditor __instance, int __0, ref bool __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.Delete(Range(__0, __0), true);
        return false;
    }

    private static bool CopyOf(scnEditor __instance, scrFloor __0, bool __1, bool __2, ref scnEditor.FloorData __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.CopyOf(v.Id(__0), __1, __2);
        return false;
    }

    private static bool Edit(scnEditor __instance, MethodBase __originalMethod, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        if (!v.Editing) return false;
        var a = __args;
        string name = __originalMethod.Name;
        int Id() => v.Id((scrFloor)a[0]);
        try
        {
            switch (name)
            {
                case "CreateFloor":
                    v.Create(a[0] is char c ? v.CharAngle(v.First, c) : (float)a[0], (bool)a[2], false);
                    break;
                case "CreateFloorWithCharOrAngle":
                    if (FloorHelper.TryGetPathInDegrees((char)a[1], out float degrees)) v.Create(degrees, false, false);
                    else v.Create((float)a[0], (bool)a[3], false);
                    break;
                case "CreateArbitraryFloor": case "CreateArbitraryMidspin": v.Arbitrary(name == "CreateArbitraryMidspin"); break;
                case "InsertCharFloor": case "InsertFloatFloor":
                    v.Insert((int)a[0], a[1] is char ch ? v.CharAngle((int)a[0], ch) : (float)a[1], false, false); break;
                case "DeleteMultiSelectionDecorations": v.Remove(__instance.selectedDecorations); break;
                case "DeleteSingleSelection": case "DeleteMultiSelection": case "DeletePrecedingFloors": case "DeleteSubsequentFloors":
                    v.DeleteSelection(name, a.Length == 0 || (bool)a[0]); break;
                case "FlipFloor": case "FlipSelection": case "RotateFloor": case "RotateSelection": case "RotateFloor180": case "RotateSelection180":
                    bool range = name.Contains("Selection");
                    bool clockwise = name.EndsWith("180", StringComparison.Ordinal) || (bool)a[range ? 0 : 1];
                    v.Transform(range ? v.First : Id(), name.StartsWith("Flip", StringComparison.Ordinal)
                        ? clockwise ? Op.HorizontalFlip : Op.VerticalFlip
                        : name.EndsWith("180", StringComparison.Ordinal) ? Op.ClockwiseRotation180
                        : clockwise ? Op.ClockwiseRotation90 : Op.ClockwiseRotation270, range);
                    break;
                case "CopyFloor": case "CutFloor":
                    var source = v.Capture();
                    if (source.Count != 1 || source.Focus != Id()) source = Range(Id(), Id());
                    v.Copy(source, name == "CutFloor", (bool)a[a.Length - 2], (bool)a[a.Length - 1]); break;
                case "MultiCopyFloors": case "MultiCutFloors": v.Copy(v.Capture(), name == "MultiCutFloors", false, false); break;
                case "PasteFloors": v.Paste(false, (bool)a[0], true); break;
                case "PasteEvents": v.PasteEvents(Id(), (scnEditor.FloorData)a[1], (bool)a[2], (bool)a[3], (bool)a[4]); break;
                case "CopyDecoration": case "CutDecoration": v.CopyDecorations((LevelEvent)a[0], a.Length == 1 || (bool)a[1], name == "CutDecoration"); break;
                case "MultiCopyDecorations": case "MultiCutDecorations": v.CopyDecorations(null, true, name == "MultiCutDecorations"); break;
                case "DuplicateDecorations": case "PasteDecorations": v.PasteDecorations(name == "DuplicateDecorations" || (bool)a[0]); break;
                case "AddEventAtSelected": if (v.Count == 1) v.Add(v.First, (E)a[0], true); break;
                case "AddEvent": v.Add((int)a[0], (E)a[1], false); break;
                case "RemoveEventAtSelected": v.RemoveSelected((E)a[0]); break;
                case "RemoveEvent": v.Remove(new[] { (LevelEvent)a[0] }); break;
                case "RemoveEvents": v.Remove((List<LevelEvent>)a[0]); break;
                case "EnableEvent": case "ShowEvent": case "LockEvent": v.Flag(name, (LevelEvent)a[0], (bool)a[1]); break;
                default: v.Style(name, (int)a[0]); break;
            }
        }
        catch (Exception ex) { __instance.ShowNotification(ex.Message); }
        return false;
    }

    private static bool NewDecoration(scnEditor __instance, E __0, int __1, ref LevelEvent __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.AddDecoration(__0, null, __1);
        return false;
    }

    private static bool InsertDecoration(scnEditor __instance, LevelEvent __0, int __1)
    {
        if (!Try(__instance, out var v)) return true;
        v.AddDecoration(__0.eventType, __0, __1);
        return false;
    }

    private static bool Decoration(scnEditor __instance, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        var e = __args[0] is int index ? (uint)index < v.Document.Facade.decorations.Count
            ? v.Document.Facade.decorations[index] : null : (LevelEvent)__args[0];
        return v.TrackDecoration(e);
    }

    private static void DecorationChanged(scnEditor __instance, bool __runOriginal)
    {
        if (__runOriginal && Try(__instance, out var v)) v.DecorationsChanged();
    }

    private static void DecorationMoved(scnEditor __instance, bool __runOriginal)
    {
        if (__runOriginal && Try(__instance, out var v)) v.DecorationMoved();
    }

    private static void DecorationEdited(scnEditor __instance, LevelEvent __0, bool __runOriginal)
    {
        if (!__runOriginal || !Try(__instance, out var v)) return;
        DecoStore.Current?.Refresh(__0);
        v.DecorationMoved();
    }

    // Stock looks for the native object and does not expect a miss.
    private static bool EventVisibility(LevelEvent __0) => DecoStore.Current?.ShowRow(__0) != true;

    private static void ForceRows()
    {
        DecoStore.ForceRows();
        if (Active(out var v)) v.DecorationMoved();
    }

    private static IEnumerable<CodeInstruction> ListRows(IEnumerable<CodeInstruction> instructions)
    {
        int found = 0;
        foreach (var c in instructions)
        {
            foreach (var type in new[] { typeof(int), typeof(LevelEvent) })
                if (c.Calls(AccessTools.DeclaredMethod(typeof(scrDecorationManager), "GetDecoration", new[] { type })))
                {
                    c.operand = AccessTools.DeclaredMethod(typeof(DecoStore), "ListRow", new[] { type });
                    found++;
                    break;
                }
            yield return c;
        }
        if (found != 1) throw new InvalidOperationException("Decoration list lookup changed");
    }

    private static IEnumerable<CodeInstruction> ListCount(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.PropertyGetter(typeof(List<scrDecoration>), "Count"),
            AccessTools.DeclaredMethod(typeof(EditorHooks), nameof(CountRows)));

    private static int CountRows(List<scrDecoration> natives) => DecoStore.Current?.Count ?? natives.Count;

    private static bool Reorder(PropertyControl_DecorationsList __instance, ListItem ___cachedHighlightedItem,
        List<scrDecoration> ___cachedDecorations)
    {
        if (!Active(out var v) || __instance != v.Editor.propertyControlDecorationsList) return true;
        if (___cachedHighlightedItem)
            v.Reorder(___cachedDecorations, ___cachedHighlightedItem.sourceLevelEvent,
                !Mathf.Approximately(__instance.draggingIndicatorBar.position.y, ___cachedHighlightedItem.rt.position.y));
        return false;
    }

    private static void IndicatorOrder(EventIndicator __instance, bool __runOriginal)
    {
        if (!__runOriginal || !Active(out var v) || !v.Owns(__instance)) return;
        int rank = v.Editor.levelEventsPanel.selectedEvent == __instance.evnt ? 64 : __instance.order;
        __instance.circle.sortingOrder = rank * 2 + 1;
        __instance.icon.sortingOrder = rank * 2 + 2;
    }

    private static bool Objects(scnEditor __instance, ref GameObject[] __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.Objects(false);
        return false;
    }

    private static bool Smart(scnEditor __instance, bool __0, ref GameObject __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.Objects(!__0)?[0];
        return false;
    }

    private static bool Mouse(scnEditor __instance, ref bool ___dragging, ref bool ___cancelDrag, bool ___showingPopup)
    {
        if (!Try(__instance, out var v)) return true;
        if (Input.GetMouseButtonDown(0)) ___dragging = ___cancelDrag = false;
        return v.Mouse(___dragging, ___showingPopup);
    }

    private static bool Pointer(scnEditor __instance, MethodBase __originalMethod, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        if (__originalMethod.Name == "CycleObjectSelection") v.Cycle();
        else if (__args.Length == 0) v.StartDrag();
        else v.Drag((Vector3)__args[0]);
        return false;
    }

    private static bool IndicatorDrag(scnEditor __instance, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        if (!v.Editing) return false;
        if (__args[0] == null) return false;
        if (__args[0] is GameObject[] objects)
            return objects.Length != 0 && objects[0] && objects[0].GetComponentInParent<EventIndicator>();
        return __instance.draggedEvIndicator && v.Id(__instance.draggedEvIndicator.floor) >= 0;
    }

    private static bool Indicators(scnEditor __instance, object[] __args)
    {
        if (!Try(__instance, out var v)) return true;
        if (__instance.selectedDecorations.Count != 0) v.HideFloorControls();
        else if (__args.Length == 0) v.HideIndicators();
        else v.ShowIndicators((scrFloor)__args[0]);
        return false;
    }
}
