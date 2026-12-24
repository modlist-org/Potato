using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using TMPro;
using UnityEngine.Networking;

namespace Potato;

internal sealed partial class EditorSession
{
    private const long ImportLimit = 2L << 30;
    private static CancellationTokenSource download;
    private static scnEditor downloader;
    private static readonly AccessTools.FieldRef<scnEditor, bool> downloading =
        AccessTools.FieldRefAccess<scnEditor, bool>("downloadingLevel");
    private static readonly AccessTools.FieldRef<scnEditor, bool> animating =
        AccessTools.FieldRefAccess<scnEditor, bool>("popupIsAnimating");

    private static bool Archive(string path) => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".adozip", StringComparison.OrdinalIgnoreCase);

    private static string TempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "potato-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(path)) throw new IOException("Import directory already exists");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemp(string path)
    {
        try { Directory.Delete(path, true); }
        catch (Exception ex) { Main.Warn(ex.Message); }
    }

    private static string Extract(string path, out string directory, CancellationToken token)
    {
        directory = TempDirectory();
        // The game ships System.IO.Compression; the mod's net472 reference set omits it.
        var assembly = Assembly.Load("System.IO.Compression, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        var archive = assembly.GetType("System.IO.Compression.ZipArchive", true);
        var entry = assembly.GetType("System.IO.Compression.ZipArchiveEntry", true);
        using var input = File.OpenRead(path);
        if (input.Length > ImportLimit) throw new IOException("Archive exceeds 2 GiB");
        using var zip = (IDisposable)Activator.CreateInstance(archive, input);
        var files = new List<(object item, string path, long length)>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        string chart = null;
        foreach (var item in (IEnumerable)archive.GetProperty("Entries").GetValue(zip))
        {
            token.ThrowIfCancellationRequested();
            string name = ((string)entry.GetProperty("FullName").GetValue(item)).Replace('\\', '/');
            int attr = (int)entry.GetProperty("ExternalAttributes").GetValue(item);
            long size = (long)entry.GetProperty("Length").GetValue(item);
            int kind = (attr >> 16) & 0xf000;
            if (name.Length > 1024 || name.Contains(":") || Path.IsPathRooted(name) ||
                name.TrimEnd('/').Split('/').Any(s => s.Length == 0 || s == "." || s == ".." || s.EndsWith(" ") || s.EndsWith(".")) ||
                kind is not (0 or 0x4000 or 0x8000) || (attr & (int)FileAttributes.ReparsePoint) != 0 ||
                !unique.Add(name) || unique.Count > 16384 || size < 0 || checked(total += size) > ImportLimit)
                throw new InvalidDataException("Unsafe or oversized ZIP entry");
            if (name.EndsWith("/")) continue;
            string output = Path.GetFullPath(Path.Combine(directory, name));
            if (!output.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("ZIP entry escapes the import directory");
            files.Add((item, output, size));
            if (output.EndsWith(".adofai", StringComparison.OrdinalIgnoreCase) &&
                (chart == null || Path.GetFileName(output).Equals("level.adofai", StringComparison.OrdinalIgnoreCase))) chart = output;
        }
        if (chart == null) throw new InvalidDataException("No .adofai chart in archive");
        var buffer = new byte[262144];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.path));
            using var source = (Stream)entry.GetMethod("Open").Invoke(file.item, null);
            using var output = new FileStream(file.path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int n;
            while ((n = source.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Position + n > file.length) throw new InvalidDataException("ZIP size mismatch");
                output.Write(buffer, 0, n);
            }
            if (output.Length != file.length) throw new InvalidDataException("Truncated ZIP entry");
        }
        return chart;
    }

    private static bool Url(scnEditor __instance, CancellationToken __0)
    {
        if (opening != null || download != null || Current != null && Current.Stage != EditorStage.Editing) return false;
        var owner = download = CancellationTokenSource.CreateLinkedTokenSource(__0);
        downloader = __instance;
        __instance.StartCoroutine(Run(Download(__instance, owner), ex => Report(__instance, ex)));
        return false;
    }

    private static void CancelDownload(scnEditor __instance)
    {
        if (ReferenceEquals(downloader, __instance)) download?.Cancel();
    }

    private static IEnumerator Download(scnEditor editor, CancellationTokenSource owner)
    {
        string folder = null;
        var token = owner.Token;
        try
        {
            downloading(editor) = true;
            editor.popupURLDownload.interactable = false;
            editor.popupURLDownload.GetComponentInChildren<TMP_Text>().text = RDString.Get("editor.dialog.downloading");
            string path = editor.levelLinkInput.text;
            if (!path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                // Await the game's provider-specific URL resolver without a compile-time UniTask reference.
                object task = AccessTools.DeclaredMethod(typeof(RDEditorUtils), "ParseLevelURL").Invoke(null, new object[] { path });
                var awaiter = task.GetType().GetMethod("GetAwaiter").Invoke(task, null);
                var completed = awaiter.GetType().GetProperty("IsCompleted");
                while (!(bool)completed.GetValue(awaiter)) { token.ThrowIfCancellationRequested(); yield return null; }
                path = (string)awaiter.GetType().GetMethod("GetResult").Invoke(awaiter, null);
            }
            if (string.IsNullOrEmpty(path)) throw new InvalidDataException("Chart URL did not resolve");
            if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                path = VirtualTileModule.LocalPath(path);
                if (Directory.Exists(path)) path = Directory.EnumerateFiles(path, "*.adofai").First();
            }
            else
            {
                if (new Uri(path).Scheme is not ("http" or "https")) throw new InvalidDataException("Unsupported URL scheme");
                folder = TempDirectory();
                string target = Path.Combine(folder, "level.adofai");
                using (var request = new UnityWebRequest(path, "GET", new DownloadHandlerFile(target), null))
                {
                    var op = request.SendWebRequest();
                    while (!op.isDone)
                    {
                        token.ThrowIfCancellationRequested();
                        if (request.downloadedBytes > ImportLimit) throw new IOException("Download exceeds 2 GiB");
                        yield return null;
                    }
                    if (request.result != UnityWebRequest.Result.Success) throw new IOException(request.error);
                }
                path = target;
                using (var stream = File.OpenRead(target))
                {
                    if (stream.Length > ImportLimit) throw new IOException("Download exceeds 2 GiB");
                    if (stream.ReadByte() == 'P' && stream.ReadByte() == 'K') path = target + ".zip";
                }
                if (path != target) File.Move(target, path);
            }
            token.ThrowIfCancellationRequested();
            editor.ShowPopup(false);
            IEnumerator open;
            openingUrl = true;
            try { open = (IEnumerator)AccessTools.DeclaredMethod(typeof(scnEditor), "OpenLevelCo").Invoke(editor, new object[] { path }); }
            finally { openingUrl = urlApproved = false; }
            yield return open;
            if (editor.customLevel.levelPath == path) folder = null;
        }
        finally
        {
            if (folder != null) DeleteTemp(folder);
            if (download == owner) { download = null; downloader = null; }
            owner.Dispose();
            if (editor)
            {
                downloading(editor) = false;
                editor.popupURLDownload.interactable = true;
                editor.popupURLDownload.GetComponentInChildren<TMP_Text>().text = RDString.Get("editor.dialog.download");
            }
        }
    }
}
