using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityModManagerNet;
using static Potato.GameplayIL;

namespace Potato;

// UI work with no visible or readable result while a chart plays. Only acts while EngineLoop is active.
internal static class IdleUi
{
    private const float HoverInterval = 1f / 60;
    private static readonly Action<EventSystem> Process =
        (Action<EventSystem>)Delegate.CreateDelegate(typeof(Action<EventSystem>), Method<EventSystem>("Update"));
    private static readonly AccessTools.FieldRef<BaseInputModule, BaseInput> InputOverride =
        AccessTools.FieldRefAccess<BaseInputModule, BaseInput>("m_InputOverride");

    private static readonly Dictionary<Component, Canvas[]> hidden = new();
    private static bool events, forced, busy;
    private static int skippedFrame = -1;
    private static float nextHover;
    private static Vector3 pointer;

    private static UnityModManager.UI manager;
    private static scnEditor editor;
    private static bool managerLayout, editorLayout;
    private static readonly System.Reflection.FieldInfo Popups = AccessTools.Field(typeof(UnityModManager.UI), "mPopupList");
    private static readonly System.Reflection.FieldInfo Windows =
        AccessTools.Field(AccessTools.TypeByName("UnityModManagerNet.UnityModManager+UI+Window_GUI") ??
            AccessTools.TypeByName("UnityModManagerNet.UnityModManager+Window_GUI"), "mList");
    private static IList popups, windows;

    internal static void Install(Harmony harmony)
    {
        static HarmonyMethod Hook(string name) => new(typeof(IdleUi), name);
        harmony.Patch(Method<EventSystem>("Update"), prefix: Hook(nameof(Pointer)));
        harmony.Patch(Method<EventSystem>(nameof(EventSystem.IsPointerOverGameObject), typeof(int)), prefix: Hook(nameof(Hover)));
        harmony.Patch(Method<RectMask2D>(nameof(RectMask2D.PerformClipping)), prefix: Hook(nameof(Clip)));
        harmony.Patch(Method<ScrollRect>("LateUpdate"), prefix: Hook(nameof(Scroll)));
    }

    internal static void Prepare()
    {
        events = RenderGuard.Exclusive(Method<EventSystem>("Update"));
        busy = true;
        hidden.Clear();
        if (ADOBase.isLevelEditor)
        {
            Collect<RectMask2D>(nameof(RectMask2D.PerformClipping));
            Collect<ScrollRect>("LateUpdate");
        }
        // Its only OnGUI body is a debug label at a fixed position.
        editor = ADOBase.isLevelEditor && RenderGuard.Exclusive(Method<scnEditor>("OnGUI")) ? ADOBase.editor : null;
        manager = UnityModManager.UI.Instance;
        popups = manager && Popups != null ? Popups.GetValue(Popups.IsStatic ? null : manager) as IList : null;
        windows = Windows is { IsStatic: true } ? Windows.GetValue(null) as IList : null;
        if (popups == null || windows == null || !RenderGuard.Exclusive(Method<UnityModManager.UI>("OnGUI"))) manager = null;
    }

    private static void Collect<T>(string method) where T : Component
    {
        if (!RenderGuard.Exclusive(Method<T>(method))) return;
        foreach (var item in UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None))
        {
            // A disabled canvas still leaves its nested canvases drawing.
            var parents = item.GetComponentsInParent<Canvas>(true);
            var children = item.GetComponentsInChildren<Canvas>(true);
            var all = new Canvas[parents.Length + children.Length];
            parents.CopyTo(all, 0);
            children.CopyTo(all, parents.Length);
            if (all.Length != 0) hidden.Add(item, all);
        }
    }

    // Skip IMGUI's layout pass where nothing uses automatic layout.
    internal static void BeforeGui()
    {
        if (editor && editor.useGUILayout && !editorLayout) { editorLayout = true; editor.useGUILayout = false; }
        if (!manager) return;
        bool needed = manager.Opened || popups.Count != 0 || windows.Count != 0;
        if (!needed)
            foreach (var mod in UnityModManager.modEntries)
                if (mod.OnFixedGUI != null) { needed = true; break; }
        if (needed && managerLayout) { managerLayout = false; manager.useGUILayout = true; }
        else if (!needed && manager.useGUILayout) { managerLayout = true; manager.useGUILayout = false; }
    }

    internal static void Release()
    {
        if (editorLayout && editor) editor.useGUILayout = true;
        if (managerLayout && manager) manager.useGUILayout = true;
        editorLayout = managerLayout = false;
        skippedFrame = -1;
        busy = true;
    }

    // With a still pointer and nothing selected, Update only finds the same hover target again.
    private static bool Pointer(EventSystem __instance)
    {
        if (!EngineLoop.Active || !events || forced) return true;
        var position = Input.mousePosition;
        bool now = position != pointer || Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2) ||
            Input.touchCount != 0 || Input.mouseScrollDelta != Vector2.zero;
        pointer = position;
        // Presses can start and end inside one frame.
        now |= Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2) ||
            Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2);
        bool run = now || busy || __instance.currentSelectedGameObject || Time.unscaledTime >= nextHover ||
            !Stock(__instance.currentInputModule);
        busy = now;
        if (run) nextHover = Time.unscaledTime + HoverInterval;
        else skippedFrame = Time.frameCount;
        return run;
    }

    private static bool Stock(BaseInputModule module) => module &&
        (module.GetType() == typeof(CustomStandaloneInputModule) || module.GetType() == typeof(StandaloneInputModule)) &&
        InputOverride(module) is null;

    // A reader gets this frame's answer even if this frame's update was skipped.
    private static void Hover(EventSystem __instance)
    {
        if (skippedFrame != Time.frameCount) return;
        skippedFrame = -1;
        forced = true;
        try { Process(__instance); }
        finally { forced = false; }
    }

    // Bounds and scrollbars catch up on the first frame that is not skipped. Momentum has to run on.
    private static bool Scroll(ScrollRect __instance) => Clip(__instance) || __instance.velocity != Vector2.zero;

    // False while nothing under the canvas can be seen. The clipping registry keeps every pending change until the mask
    // is next clipped.
    private static bool Clip(Component __instance)
    {
        // Leaving play shows the editor again later in the same frame, before the loop is restored.
        if (!EngineLoop.Active || !hidden.TryGetValue(__instance, out var canvases) || !ADOBase.editor.playMode) return true;
        foreach (var canvas in canvases)
            if (!canvas || canvas.isActiveAndEnabled) return true;
        return false;
    }
}
