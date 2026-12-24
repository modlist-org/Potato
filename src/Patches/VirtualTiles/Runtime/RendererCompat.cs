using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace Potato;

public sealed partial class PatchRegistry
{
    // NeoUMM loads Melon mods after Potato. Check once on first update and after mod toggles.
    internal void AttachRenderer()
    {
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var scanner = assembly.GetType("ADOFAIRenderer.Core.Freeroam.FreeroamLevelScanner");
                if (scanner == null) continue;
                var scan = scanner.GetMethod("ScanLevel", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string) }, null);
                if (scan == null || !scan.ReturnType.IsGenericType ||
                    scan.ReturnType.GetGenericTypeDefinition() != typeof(List<>) ||
                    Harmony.GetPatchInfo(scan)?.Owners.Contains(HarmonyId) == true) return;
                var prefix = AccessTools.DeclaredMethod(typeof(PatchRegistry), nameof(ScanFreeRoam))
                    .MakeGenericMethod(scan.ReturnType);
                harmony.Patch(scan, prefix: new HarmonyMethod(prefix));
                PatchCount++;
                return;
            }
        }
        catch (Exception ex) { Main.Warn($"Renderer compatibility skipped: {ex.Message}"); }
    }

    private static bool ScanFreeRoam<T>(string __0, ref T __result) where T : new()
    {
        try
        {
            if (!File.Exists(__0)) return true;
            using var file = File.OpenRead(__0);
            if (file.Length < 8 * 1024 * 1024 || !NoFreeRoam(file)) return true;
            __result = new T();
            Main.Log("ADOFAI Renderer: no FreeRoam events; skipped full chart scan.");
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    // Only prove absence. Escaped event names and UTF-16/32 need the renderer's parser.
    internal static bool NoFreeRoam(Stream file)
    {
        var buffer = new byte[65536];
        var name = System.Text.Encoding.ASCII.GetBytes("FreeRoam");
        int kept = 0, read;
        while ((read = file.Read(buffer, kept, buffer.Length - kept)) > 0)
        {
            ReadOnlySpan<byte> block = buffer.AsSpan(0, kept + read);
            if (block.IndexOfAny((byte)0, (byte)'\\') >= 0 || block.IndexOf(name) >= 0) return false;
            kept = Math.Min(block.Length, name.Length - 1);
            block.Slice(block.Length - kept).CopyTo(buffer);
        }
        return true;
    }
}
