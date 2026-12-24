using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using Runtime = Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class EditorSession
{
    private static HarmonyMethod First(string method) => new(typeof(EditorSession), method) { priority = Priority.First };

    internal static void Install(Harmony h)
    {
        var editor = typeof(scnEditor);
        var flag = typeof(bool);
        void Prefix(Type type, string method, string handler, params Type[] args)
        {
            var target = AccessTools.DeclaredMethod(type, method, args);
            var result = method switch
            {
                "TryApplicationQuit" => typeof(bool),
                "ResetCustomLevel" or "SaveLevelAsCo" => typeof(IEnumerator),
                "Encode" => typeof(string),
                "EncodeToDictionary" => typeof(Dictionary<string, object>),
                "Copy" => typeof(LevelData),
                _ => typeof(void)
            };
            if (target == null || target.IsStatic || target.DeclaringType != type || target.ContainsGenericParameters ||
                target.ReturnType != result)
                throw new MissingMethodException(type.Name, method);
            h.Patch(target, prefix: First(handler));
        }
        Prefix(editor, "Start", nameof(StartEditor));
        Prefix(editor, "Update", nameof(UpdateEditor));
        Prefix(editor, "CheckUnsavedChanges", nameof(Confirm), typeof(Action), flag);
        Prefix(editor, "ShowPopup", nameof(Popup), flag, typeof(scnEditor.PopupType), flag);
        Prefix(editor, "SaveLevel", nameof(SaveLevel));
        Prefix(editor, "SaveLevelAs", nameof(SaveAs), flag, typeof(string));
        Prefix(editor, "SaveLevelAsCo", nameof(SaveAsCo), flag, typeof(string));
        Prefix(editor, "SaveAndQuit", nameof(SaveAndQuit));
        Prefix(editor, "SaveBackup", nameof(Backup));
        Prefix(editor, "NewLevel", nameof(New));
        Prefix(editor, "SaveState", nameof(SaveState), flag, flag);
        h.Patch(AccessTools.DeclaredMethod(editor, "LateUpdate"), postfix: new HarmonyMethod(typeof(EditorSession), nameof(FinishState)));
        Prefix(editor, "UndoOrRedo", nameof(Undo), flag);
        Prefix(editor, "ShowExportWindow", nameof(BeforeExport), typeof(int));
        Prefix(editor, "ExportLevel", nameof(BeforeExport), flag);
        Prefix(editor, "ExportInternalLevel", nameof(Export));
        var export = new HarmonyMethod(typeof(EditorSession), nameof(ExportCalls));
        h.Patch(AccessTools.DeclaredMethod(editor, "ExportLevel", new[] { flag }), transpiler: export);
        h.Patch(AccessTools.DeclaredMethod(editor, "GetExportLevelFiles", new[] { typeof(string),
            flag.MakeByRefType(), typeof(DLCManager[]).MakeByRefType() }), transpiler: export);
        h.Patch(AccessTools.DeclaredMethod(editor, "PublishToSteam"), prefix: First(nameof(BeforeExport)));
        foreach (var method in new[] { "Encode", "EncodeToDictionary", "Copy" })
            Prefix(typeof(LevelData), method, nameof(GuardFacade));
        Prefix(editor, "Play", nameof(PlayEditor));
        Prefix(editor, "SwitchToEditMode", nameof(Switch), flag);
        Prefix(editor, "TogglePause", nameof(Stop), flag);
        Prefix(editor, "ResetScene", nameof(Stop), flag);
        Prefix(editor, "RemakePath", nameof(Remake), flag, flag);
        Prefix(typeof(scnGame), "RemakePath", nameof(RemakeGame), flag, flag);
        Prefix(typeof(scnGame), "ResetScene", nameof(Reset), flag);
        foreach (var name in new[] { "ReloadSongCo", "ReloadCustomSoundsCo" })
            h.Patch(AccessTools.DeclaredMethod(typeof(scnGame), name, new[] { flag }),
                postfix: new HarmonyMethod(typeof(EditorSession), nameof(AssetLoad)));
        Prefix(typeof(scrController), "ResetCustomLevel", nameof(Retry), flag);
        h.Patch(AccessTools.PropertySetter(editor, "pausedInPlayMode"), postfix: new HarmonyMethod(typeof(EditorSession), nameof(Paused)));
        Prefix(editor, "TryApplicationQuit", nameof(QuitAllowed));
        Prefix(editor, "QuitToMenu", nameof(QuitMenu));
        Prefix(editor, "OnApplicationQuit", nameof(Shutdown));
    }

    private static bool UpdateEditor(scnEditor __instance) =>
        opening == null || !ReferenceEquals(opening.Editor, __instance);

    private readonly int[] assetLoads = new int[2];

    private static void AssetLoad(scnGame __instance, MethodBase __originalMethod, bool __runOriginal, ref IEnumerator __result)
    {
        if (!__runOriginal || __result == null || Current == null || !ReferenceEquals(Current.game, __instance)) return;
        int slot = __originalMethod.Name == "ReloadSongCo" ? 0 : 1;
        __result = Current.OwnedAssets(__result, __instance.levelPath, slot, ++Current.assetLoads[slot]);
    }

    private IEnumerator OwnedAssets(IEnumerator inner, string path, int slot, int generation)
    {
        try
        {
            while (Current == this && game && game.levelPath == path && assetLoads[slot] == generation && inner.MoveNext())
                yield return inner.Current is IEnumerator child ? OwnedAssets(child, path, slot, generation) : inner.Current;
        }
        finally { (inner as IDisposable)?.Dispose(); }
    }

    private static void StartEditor(scnEditor __instance, bool ___fromScnGame)
    {
        if (!___fromScnGame || !scnGame.instance || ADOBase.isInternalLevel || ADOBase.isBundleLevel) return;
        __instance.customLevel = scnGame.instance;
        if (Runtime.Active || Candidate(scnGame.instance.levelPath))
            scnEditor.levelToOpenOnLoad = null; // SwitchToEditMode(true) owns this request.
    }

    private static bool Switch(scnEditor __instance, bool __0)
    {
        if (VirtualEditor.Owns(__instance)) return Stop(__instance);
        if (!__0 || !__instance.customLevel || ADOBase.isInternalLevel || ADOBase.isBundleLevel ||
            !Runtime.Active && !Candidate(__instance.customLevel.levelPath)) return true;
        if (opening == null) Route(__instance.customLevel, __instance.customLevel.levelPath);
        return false;
    }

    private static bool QuitAllowed(scnEditor __instance, ref bool __result)
    {
        if (opening == null && download == null)
        {
            if (Current == null || Current.Stage == EditorStage.Recovery) return true;
            if (Current.Stage == EditorStage.Editing && Current.View.FlushInputs()) return true;
        }
        if (VirtualEditor.Owns(__instance)) Current.ReturnToEdit(null);
        __result = false;
        return false;
    }

    private static bool QuitMenu() => opening == null && download == null && (Current == null ||
        Current.Stage is EditorStage.Editing or EditorStage.Recovery);

    private static void Shutdown(scnEditor __instance) => Destroy(__instance.customLevel);

    private static void GuardFacade(LevelData __instance, MethodBase __originalMethod)
    {
        if (OwnsFacade(__instance))
            throw new InvalidOperationException($"LevelData.{__originalMethod.Name} cannot serialize a virtual chart. Use editor Save As.");
    }

    private static bool Export(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return true;
        Report(__instance, new NotSupportedException("Internal level export requires a stock editor."));
        return false;
    }

    private static bool SaveState(scnEditor __instance, bool __0, bool __1)
    {
        if (!VirtualEditor.Owns(__instance)) return true;
        if (__instance.changingState == 0 && __instance.initialized && Current.Stage == EditorStage.Editing)
        {
            Current.beforeScope ??= Current.View.Capture();
            Current.clearRedo = __0;
            Current.dataChanged = __1;
        }
        return false;
    }

    private static void FinishState(scnEditor __instance, bool __runOriginal)
    {
        var session = Current;
        if (!__runOriginal || session?.beforeScope is not EditorSelection before || !session.Owns(__instance) ||
            session.Stage != EditorStage.Editing || __instance.changingState != 0 || __instance.userIsEditingAnInputField ||
            Input.GetMouseButton(0)) return;
        session.beforeScope = null;
        if (session.dataChanged && !session.View.FlushInputs()) return;
        var after = session.View.Capture();
        if (before.Equals(after)) return;
        var edit = session.Document.Begin(session.Document.Revision, before, session.clearRedo);
        try { edit.Select(after); }
        catch { edit.Dispose(); throw; }
        session.Submit(edit);
    }

    private static bool Undo(scnEditor __instance, bool __0)
    {
        if (!VirtualEditor.Owns(__instance)) return true;
        var session = Current;
        if (__instance.changingState != 0) return false;
        // The backup timer can start a save on any frame. The key press must survive it.
        if (session.Stage == EditorStage.Saving) __instance.StartCoroutine(session.UndoAfterSave(__0));
        else session.StepHistory(__0);
        return false;
    }

    private void StepHistory(bool redo) => Flush(() => Submit(Document.History(redo)));

    private IEnumerator UndoAfterSave(bool redo)
    {
        while (Stage is EditorStage.Saving or EditorStage.Rebuilding) yield return null;
        StepHistory(redo);
    }

    private static bool Remake(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return true;
        if (Current.Stage == EditorStage.Editing) Current.View.FlushInputs();
        return false;
    }

    private static bool RemakeGame(scnGame __instance) => Runtime.Borrower == null || !ReferenceEquals(Runtime.Game, __instance);

    private static bool SaveLevel(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return opening == null;
        Current.Save(SaveKind.Save, null, null);
        return false;
    }

    private static bool SaveAs(scnEditor __instance, bool __0, string __1)
    {
        if (!VirtualEditor.Owns(__instance)) return opening == null;
        __instance.StartCoroutine(SaveRequest(Current, __0, __1));
        return false;
    }

    private static bool SaveAsCo(scnEditor __instance, bool __0, string __1, ref IEnumerator __result)
    {
        if (!VirtualEditor.Owns(__instance))
        {
            if (opening == null) return true;
            __result = Empty();
            return false;
        }
        __result = SaveRequest(Current, __0, __1);
        return false;
    }

    private static IEnumerator SaveRequest(EditorSession session, bool create, string path)
    {
        if (session != Current) yield break;
        bool complete = false;
        session.Save(create ? SaveKind.New : SaveKind.SaveAs, path, _ => complete = true);
        while (!complete && session.Stage != EditorStage.Closing) yield return null;
    }

    private static bool SaveAndQuit(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return opening == null;
        var session = Current;
        session.Save(session.Stage == EditorStage.Recovery ? SaveKind.SaveAs : SaveKind.Save, null, ok =>
        {
            if (ok && session == Current && session.Document.SavedStateId == session.Document.StateId) quit(__instance);
        });
        return false;
    }

    private static bool Backup(scnEditor __instance)
    {
        if (!VirtualEditor.Owns(__instance)) return opening == null;
        if (Current.Stage == EditorStage.Editing && dirty(__instance) && !string.IsNullOrEmpty(Current.game.levelPath))
            Current.Save(SaveKind.Backup, null, null);
        return false;
    }

    private static bool New(scnEditor __instance)
    {
        if (Main.Settings.VirtualTileMode == VirtualTileMode.Off || ADOBase.isInternalLevel || ADOBase.isBundleLevel)
            return opening == null;
        if (opening != null || download != null || Current != null && Current.Stage != EditorStage.Editing) return false;
        var session = Current;
        void Create()
        {
            if (session != Current) return;
            if (session != null) session.Save(SaveKind.New, null, null);
            else __instance.StartCoroutine(Run(NewFile(__instance), ex => Report(__instance, ex)));
        }
        if (approved) Create();
        else __instance.CheckUnsavedChanges(Create);
        return false;
    }

    private static IEnumerator NewFile(scnEditor editor)
    {
        while (stall(editor)) yield return null;
        string path = Destination(null, "level");
        if (path == null) yield break;
        bool replace = false;
        yield return ReplacePrompt(editor, path, result => replace = result);
        if (replace) yield return Open(editor, path, true);
    }
}
