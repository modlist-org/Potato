using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;

namespace Potato;

internal sealed partial class EditorSession
{
    private Task writing;
    private string pendingFile;
    private bool recoverySave;
    private (long state, string path) lastBackup;
    private (long length, DateTime time) source;
    private static readonly AccessTools.FieldRef<scnEditor, bool> stall =
        AccessTools.FieldRefAccess<scnEditor, bool>("stallFileDialog");
    private static readonly Action<scnEditor> closeNotice = EditorMethod("CloseNotificationPopup");

    private static bool BeforeExport(scnEditor __instance, MethodBase __originalMethod, object[] __args)
    {
        if (!VirtualEditor.Owns(__instance)) return true;
        var session = Current;
        if (session.Stage is not (EditorStage.Editing or EditorStage.Rebuilding)) return false;
        try
        {
            // Stock reads a full JSON tree for every exported chart, including missing-file checks.
            if (session.source.length > 32 << 20 || session.Document.Count > 500000)
                throw new NotSupportedException("Chart exceeds the stock exporter memory budget. Use Save As.");
            bool ready = false, immediate = true;
            session.Flush(() =>
            {
                if (dirty(__instance)) session.Save(SaveKind.Save, null, Retry);
                else if (immediate) ready = true;
                else Retry(true);
            }, waitForRebuild: true);
            immediate = false;
            if (!ready) return false;
            if (Stamp(session.game.levelPath) != session.source)
                throw new IOException("Chart changed outside the editor. Use Save As before exporting.");
            return true;
        }
        catch (Exception ex) { Report(__instance, ex); return false; }

        void Retry(bool ok)
        {
            if (ok && Current == session) __originalMethod.Invoke(__instance, __args);
        }
    }

    // Both stock export methods rewrite the source before copying it. The virtual
    // document is already saved atomically; never overwrite it with the sparse facade.
    private static IEnumerable<CodeInstruction> ExportCalls(IEnumerable<CodeInstruction> instructions)
    {
        var encode = AccessTools.DeclaredMethod(typeof(LevelData), "Encode");
        var write = AccessTools.DeclaredMethod(typeof(RDFile), "WriteAllText", new[] { typeof(string), typeof(string), typeof(Encoding) });
        int reads = 0, writes = 0;
        foreach (var code in instructions)
        {
            if (code.Calls(encode))
            {
                reads++;
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.DeclaredMethod(typeof(EditorSession), nameof(ExportData));
            }
            else if (code.Calls(write))
            {
                writes++;
                code.operand = AccessTools.DeclaredMethod(typeof(EditorSession), nameof(ExportWrite));
            }
            yield return code;
        }
        if (reads != 1 || writes != 1) throw new InvalidOperationException("Unexpected level export contract");
    }

    private static string ExportData(LevelData level)
    {
        if (!OwnsFacade(level)) return level.Encode();
        if (Current == null || Current.Stage != EditorStage.Editing || dirty(Current.Editor) ||
            Stamp(Current.game.levelPath) != Current.source)
            throw new IOException("Chart changed during export");
        return null;
    }

    private static void ExportWrite(string path, string data, Encoding encoding)
    {
        if (data != null) RDFile.WriteAllText(path, data, encoding);
    }

    private static IEnumerator ReplacePrompt(scnEditor editor, string path, Action<bool> complete)
    {
        var expected = Stamp(path);
        if (expected.Item1 < 0) { complete(true); yield break; }
        bool? choice = null;
        editor.ShowNotificationPopup("Replace " + path + "?", new[]
        {
            new scnEditor.NotificationAction("Replace", () => choice = true),
            new scnEditor.NotificationAction("Cancel", () => choice = false)
        });
        while (!choice.HasValue) yield return null;
        closeNotice(editor);
        complete(choice.Value && expected == Stamp(path));
    }

    private static (long, DateTime) Stamp(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return (-1, default);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Refusing a linked chart path");
        return (file.Length, file.LastWriteTimeUtc);
    }

    private void FinishWrite()
    {
        if (writing != null && !writing.IsCompleted)
            try { writing.GetAwaiter().GetResult(); } catch (Exception ex) { Main.Warn(ex.Message); }
        writing = null;
        if (pendingFile == null) return;
        try { File.Delete(pendingFile); } catch (Exception ex) { Main.Warn(ex.Message); }
        pendingFile = null;
    }

    private static string Destination(string path, string name)
    {
        bool dialog = string.IsNullOrEmpty(path);
        if (dialog) path = (string)AccessTools.DeclaredMethod(AccessTools.TypeByName("UnityFileDialog.FileBrowser"), "SaveFile")
            .Invoke(null, new object[] { Persistence.GetLastUsedFolder(), name, RDString.Get("editor.dialog.adofaiLevelDescription"),
                GCS.levelTextExtensions, RDString.Get("editor.dialog.saveLevel") });
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = VirtualTileModule.LocalPath(path, dialog);
        if (!path.EndsWith(".adofai", StringComparison.OrdinalIgnoreCase)) path += ".adofai";
        return Path.GetFullPath(path);
    }

    private void Persist(string path)
    {
        filename(Editor);
        Persistence.UpdateLastUsedFolder(path);
        Persistence.UpdateLastOpenedLevel(path);
        DiscordController.instance?.UpdatePresence();
    }

    public void Save(SaveKind kind, string path, Action<bool> done)
    {
        void Start()
        {
            bool called = false;
            void Finish(bool ok)
            {
                if (called) return;
                called = true;
                done?.Invoke(ok);
            }
            Editor.StartCoroutine(Run(SaveCo(kind, path, Finish), ex =>
            {
                Report(Editor, ex);
                Finish(false);
            }));
        }
        if (Stage == EditorStage.Recovery && kind == SaveKind.SaveAs) Start();
        else Flush(Start, () => done?.Invoke(false), waitForRebuild: kind is SaveKind.Save or SaveKind.SaveAs);
    }

    private IEnumerator SaveCo(SaveKind kind, string path, Action<bool> done)
    {
        var previous = Stage;
        recoverySave = previous == EditorStage.Recovery;
        bool saved = false;
        Stage = EditorStage.Saving;
        try
        {
            while (stall(Editor)) yield return null;
            string original = game.levelPath;
            if (kind == SaveKind.Backup)
            {
                string name = string.Equals(Path.GetFileNameWithoutExtension(original), "backup", StringComparison.OrdinalIgnoreCase)
                    ? "backup2.adofai" : "backup.adofai";
                path = Path.Combine(Path.GetDirectoryName(original), name);
            }
            else if (kind == SaveKind.Save && !string.IsNullOrEmpty(original)) path = original;
            else path = Destination(path, kind == SaveKind.New || string.IsNullOrEmpty(original)
                ? "level" : Path.GetFileNameWithoutExtension(original));
            if (path != null)
            {
                if (recoverySave && !string.IsNullOrEmpty(original) &&
                    string.Equals(Path.GetFullPath(original), path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Choose a different filename for recovery.");
                if (kind is SaveKind.New or SaveKind.SaveAs)
                {
                    bool replace = false;
                    yield return ReplacePrompt(Editor, path, result => replace = result);
                    if (!replace) { Stage = previous; done(false); yield break; }
                }
                if (kind == SaveKind.New)
                {
                    Stage = previous;
                    yield return Open(Editor, path, true);
                }
                else yield return Write(kind, Path.GetFullPath(path));
                saved = true;
            }
        }
        finally
        {
            recoverySave = false;
            if (Stage == EditorStage.Saving) Stage = previous;
        }
        done(saved);
    }

    private IEnumerator Write(SaveKind kind, string path)
    {
        if (!path.EndsWith(".adofai", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose an .adofai file");
        if (kind == SaveKind.Backup && lastBackup == (Document.StateId, path) && File.Exists(path)) yield break;
        var expected = Stamp(path);
        if (kind != SaveKind.New && !string.IsNullOrEmpty(game.levelPath) &&
            string.Equals(path, Path.GetFullPath(game.levelPath), StringComparison.OrdinalIgnoreCase) &&
            (kind == SaveKind.Backup || expected != source))
            throw new IOException("Chart changed outside the editor. Use Save As with a different filename.");
        string temp = pendingFile = Path.Combine(Path.GetDirectoryName(path), ".potato-" + Guid.NewGuid().ToString("N") + ".tmp");
        long revision = Document.Revision, state = Document.StateId;
        int count = Document.Count;
        var token = lifetime.Token;
        try
        {
            var task = writing = Task.Run(() =>
            {
                Document.WriteTemp(temp, revision, token);
                using (var stream = File.Open(temp, FileMode.Open, FileAccess.Write, FileShare.None)) stream.Flush(true);
                using var draft = StreamingChartLoader.Scan(temp, token);
                if (draft.Status != LoadResult.Successful || draft.LogicalFloorCount != count)
                    throw new InvalidDataException(draft.Reason ?? "Saved chart failed verification");
            }, token);
            while (!task.IsCompleted) yield return null;
            task.GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (Document.Revision != revision || Stamp(path) != expected ||
                kind != SaveKind.New && (Current != this || !Owns(Editor) || Stage != EditorStage.Saving))
                throw new IOException("Chart changed during save");
            if (expected.Item1 < 0) File.Move(temp, path);
            else File.Replace(temp, path, kind == SaveKind.Backup ? null : path + "." + Guid.NewGuid().ToString("N") + ".bak");
            pendingFile = null;
        }
        finally { FinishWrite(); }
        if (kind == SaveKind.Backup) { lastBackup = (state, path); yield break; }
        Document.MarkSaved(state);
        if (kind == SaveKind.New) yield break;
        game.levelPath = path;
        try
        {
            source = Stamp(path);
            UpdateDirty();
            Persist(path);
            if (kind == SaveKind.SaveAs && !recoverySave) game.ReloadAssets(true, false);
            Editor.ShowNotification(RDString.Get("editor.notification.levelSaved"));
        }
        catch (Exception ex) { Main.Warn("File saved, editor refresh failed: " + ex.Message); }
    }
}
