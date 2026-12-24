using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using ADOFAI.Editor.Panels;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;
using static Potato.EditorView;

namespace Potato;

internal static partial class EditorHooks
{
    private static bool Active(out EditorView view) => Try(scnEditor.instance, out view);

    private static bool GetEvents(scnEditor __instance, int __0, E __1, ref List<LevelEvent> __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.FloorEvents(__0, __1);
        return false;
    }

    private static bool GetSelectedEvents(scnEditor __instance, E __0, ref List<LevelEvent> __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.FloorEvents(v.First, __0);
        return false;
    }

    private static bool Search(scnEditor __instance, string __0, ref int[] __result)
    {
        if (!Try(__instance, out var v)) return true;
        __result = v.SearchComments(__0);
        return false;
    }

    private static bool Comment(FindCommentPanel __instance, MethodBase __originalMethod)
    {
        if (!Active(out var v) || __instance != v.Editor.findCommentPanel) return true;
        v.Comment(__instance, __originalMethod.Name == "Next" ? 1 : __originalMethod.Name == "Prev" ? -1 : 0);
        return false;
    }

    private static bool Apply(scnEditor __instance)
    {
        if (!Try(__instance, out var v)) return true;
        if (v.Editing && __instance.changingState == 0 && !Input.GetMouseButton(0)) v.FlushInputs();
        return false;
    }

    private static bool TileChanges()
    {
        if (!Active(out var v)) return true;
        if (v.Editing && v.Editor.changingState == 0 && !Input.GetMouseButton(0)) v.FlushInputs();
        return false;
    }

    private static void Browse(PropertyControl ___owner)
    {
        if (Active(out var v) && ___owner is PropertyControl_File) v.Browse(___owner);
    }

    private static bool FileInput(PropertyControl_File __instance, out Action<string> __state)
    {
        __state = null;
        if (!Active(out var v)) return true;
        __state = v.Editor.soundConversionCallback;
        return v.AcceptFile(__instance);
    }

    private static void FileChanged(PropertyControl_File __instance, bool __runOriginal, Action<string> __state)
    {
        if (!__runOriginal || !Active(out var v) || !v.Editing) return;
        var editor = v.Editor;
        var callback = editor.soundConversionCallback;
        if (callback != null && __state != callback)
        {
            var selected = __instance.propertiesPanel.inspectorPanel.selectedEvent;
            long revision = v.Document.Revision;
            editor.soundConversionCallback = name =>
            {
                if (!Try(editor, out var current) || current != v || !v.Editing || revision != v.Document.Revision ||
                    !__instance || __instance.propertiesPanel.inspectorPanel.selectedEvent != selected) return;
                callback(name);
                v.FlushInputs();
            };
        }
        v.FlushInputs();
    }

    private static void PropertiesSet(LevelEvent __0, bool __runOriginal)
    {
        if (__runOriginal && Active(out var v)) v.Initialized(__0);
    }

    private static void Scope(scnEditor ___editor)
    {
        if (___editor.changingState != 0 || !Try(___editor, out var v) || !v.Editing) return;
        if (!Input.GetMouseButton(0) && !___editor.userIsEditingAnInputField && !v.FlushInputs()) return;
        if (v.Count == 1 && v.Capture().DecorationKeys != null && ___editor.selectedDecorations.Count == 0)
            v.DecorationsChanged();
    }

    private static bool Tabs(InspectorPanel __instance, int __0)
    {
        if (!Active(out var v) || __instance != v.Editor.levelEventsPanel) return true;
        v.Tabs(__instance, __0);
        return false;
    }

    private static bool ShowEvent(InspectorPanel __instance, LevelEvent __0)
    {
        if (!Active(out var v) || __instance != v.Editor.levelEventsPanel) return true;
        v.ShowEvent(__instance, __0);
        return false;
    }

    private static bool Panel(InspectorPanel __instance, E __0, ref int __1)
    {
        if (!Active(out var v)) return true;
        if (v.Editing && v.Editor.changingState == 0 && !v.FlushInputs()) return false;
        if (__instance == v.Editor.levelEventsPanel && v.Count == 1 && __0 != E.None)
        {
            v.Editor.cacheSelectedEventIndex = 0;
            __1 = Math.Clamp(__1, 0, Math.Max(0, v.RowCount(__0) - 1));
        }
        return true;
    }

    private static void Opened(InspectorPanel __instance, E __0, bool __runOriginal)
    {
        if (__runOriginal && Active(out var v)) v.PanelOpened(__instance, __0);
    }

    private static bool Cycle(CycleButtons __instance, bool __0)
    {
        if (!Active(out var v) || __instance.panel != v.Editor.levelEventsPanel) return true;
        var tab = __instance.tab;
        int n = v.RowCount(tab.levelEventType);
        if (n > 0) __instance.panel.ShowPanel(tab.levelEventType, (tab.eventIndex + n + (__0 ? 1 : -1)) % n);
        return false;
    }

    // Replace only the three consumers of the temporary list. Keep stock panel creation and decoration editing.
    private static IEnumerable<CodeInstruction> PanelIL(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var get = AccessTools.Method(typeof(scnEditor), nameof(scnEditor.GetSelectedFloorEvents));
        var count = AccessTools.PropertyGetter(typeof(List<LevelEvent>), "Count");
        var item = AccessTools.PropertyGetter(typeof(List<LevelEvent>), "Item");
        bool tab = __originalMethod.DeclaringType == typeof(InspectorTab);
        int reads = 0, counts = 0, items = 0;
        foreach (var c in instructions)
        {
            string replace = null;
            if (c.Calls(get)) { reads++; replace = nameof(ResolveRows); }
            else if (reads == 1 && items == 0 && c.Calls(count)) { counts++; replace = nameof(ResolveCount); }
            else if (reads == 1 && c.Calls(item)) { items++; replace = nameof(ResolveItem); }
            if (replace != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(EditorHooks), replace); }
            yield return c;
        }
        if (reads != 1 || counts != (tab ? 1 : 2) || items != (tab ? 0 : 1))
            throw new InvalidOperationException("Unexpected inspector event-list access.");
    }

    private static List<LevelEvent> ResolveRows(scnEditor editor, E type) =>
        Try(editor, out var v) ? v.PanelRows(type) : editor.GetSelectedFloorEvents(type);

    private static int ResolveCount(List<LevelEvent> list) =>
        list == null && Active(out var v) ? v.PanelCount : list.Count;

    private static LevelEvent ResolveItem(List<LevelEvent> list, int index) =>
        list == null && Active(out var v) ? v.PanelRow(index) : list[index];

    private static bool Item(ListItem __instance)
    {
        if (!Active(out var v)) return true;
        if (v.Editing) v.Item(__instance);
        return false;
    }

    private static bool GoTo(PropertyControl_Text __instance)
    {
        if (!Active(out var v)) return true;
        if (int.TryParse(__instance.text, out int id)) v.Select(id, false, true);
        return false;
    }

    private static bool Filter(PropertyControl_EventsList __instance, string __0, bool __1)
    {
        if (!Active(out var v) || __instance != v.Editor.propertyControlEventsList) return true;
        v.Filter(__instance, __0, __1);
        return false;
    }

    private static bool ListUpdate(PropertyControl_List __instance, ref bool ___applyUpdateList, ref bool ___shouldUpdateForce)
    {
        if (__instance is not PropertyControl_EventsList list || !Active(out var v) || list != v.Editor.propertyControlEventsList) return true;
        if (v.Editing)
        {
            v.UpdateList(list);
            ___applyUpdateList = ___shouldUpdateForce = false;
        }
        return false;
    }

    private static bool Adjust(PropertyControl_List __instance, ref bool ___applyRefreshScrollRect, ref LevelEvent ___cacheEventForRectAdjust)
    {
        if (__instance is not PropertyControl_EventsList list || !Active(out var v) || list != v.Editor.propertyControlEventsList) return true;
        ___applyRefreshScrollRect = false;
        ___cacheEventForRectAdjust = null;
        v.ListStep(list, 0);
        return false;
    }

    private static bool ListAction(PropertyControl_List __instance, MethodBase __originalMethod)
    {
        if (__instance is not PropertyControl_EventsList list || !Active(out var v) || list != v.Editor.propertyControlEventsList) return true;
        if (__originalMethod.Name == "SelectPreviousItem") v.ListStep(list, -1);
        if (__originalMethod.Name == "SelectNextItem") v.ListStep(list, 1);
        return false;
    }

    private static void ListKeys(PropertyControl_List __instance)
    {
        if (__instance is not PropertyControl_EventsList list || !Active(out var v) || list != v.Editor.propertyControlEventsList ||
            !v.Editing || v.Editor.userIsEditingAnInputField || !v.Editor.SelectionDecorationIsEmpty()) return;
        list.noItemsText.gameObject.SetActive(list.ShownItems.Count == 0);
        if (Input.GetKeyDown(KeyCode.UpArrow)) v.ListStep(list, -1);
        else if (Input.GetKeyDown(KeyCode.DownArrow)) v.ListStep(list, 1);
    }

    private static MethodInfo SpeedCallback()
    {
        var setup = AccessTools.DeclaredMethod(typeof(PropertyControl_Text), "Setup", new[] { typeof(bool) });
        return PatchProcessor.GetOriginalInstructions(setup)
            .Where(i => i.opcode == OpCodes.Ldftn).Select(i => (MethodInfo)i.operand)
            .Single(m => SpeedIndex(PatchProcessor.GetOriginalInstructions(m)) >= 0);
    }

    private static int SpeedIndex(List<CodeInstruction> code)
    {
        var data = AccessTools.Field(typeof(scrLevelMaker), "leveldata");
        var floor = AccessTools.Field(typeof(LevelEvent), "floor");
        var chars = AccessTools.PropertyGetter(typeof(string), "Chars");
        int match = -1;
        for (int i = 3; i + 2 < code.Count; i++)
        {
            if (!code[i].Calls(chars) || !code[i - 1].LoadsField(floor) || !code[i - 3].LoadsField(data) ||
                !code[i + 1].LoadsConstant(33) || code[i + 2].opcode.FlowControl != FlowControl.Cond_Branch) continue;
            if (match >= 0) throw new InvalidOperationException("Ambiguous SetSpeed angleOffset index.");
            match = i;
        }
        return match;
    }

    private static IEnumerable<CodeInstruction> SpeedIL(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = SpeedIndex(code);
        var type = AccessTools.Field(typeof(LevelEvent), "eventType");
        int property = code.FindIndex(c => c.opcode == OpCodes.Ldstr && (string)c.operand == "angleOffset");
        int check = property < 0 ? -1 : code.FindIndex(property, c => c.LoadsField(type));
        var clamp = AccessTools.Method(typeof(Mathf), "Clamp", new[] { typeof(float), typeof(float), typeof(float) });
        if (check < 0 || check + 2 >= i || !code[check + 1].LoadsConstant((int)E.SetSpeed) ||
            code[check + 2].opcode.FlowControl != FlowControl.Cond_Branch || i + 3 >= code.Count ||
            code[i + 3].opcode != OpCodes.Ldc_R4 || (float)code[i + 3].operand != 360f ||
            !code.Skip(i + 4).Take(12).Any(c => c.Calls(clamp)))
            throw new InvalidOperationException("Missing SetSpeed angleOffset clamp.");
        code[i].opcode = OpCodes.Call;
        code[i].operand = AccessTools.Method(typeof(EditorHooks), nameof(PathChar));
        return code;
    }

    private static char PathChar(string path, int floor)
    {
        if (!Active(out var v)) return path[floor];
        v.Document.Store.Read(floor, out var sample);
        return sample.MidSpin ? '!' : 'R';
    }
}
