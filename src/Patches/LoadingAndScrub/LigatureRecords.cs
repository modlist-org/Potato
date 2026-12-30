using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine.TextCore;

namespace Potato;

// TextMeshPro searches a font's whole ligature table for every new character. Only texts with the "liga" feature read the
// result, so the search waits until one of them is laid out.
internal static class LigatureRecords
{
    private static readonly List<(TMP_FontAsset Font, uint Glyph)> waiting = new();
    private static Action<TMP_FontAsset, uint> search;
    private static bool needed;

    internal static void Patch(Harmony harmony)
    {
        PatchKerning(harmony);
        var update = AccessTools.DeclaredMethod(typeof(TMP_FontAsset), "UpdateGSUBFontFeaturesForNewGlyphIndex");
        if (update == null) return;
        search ??= (Action<TMP_FontAsset, uint>)update.CreateDelegate(typeof(Action<TMP_FontAsset, uint>));
        static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(LigatureRecords), name));
        harmony.Patch(update, prefix: Hook(nameof(Search)));
        foreach (var type in new[] { typeof(TextMeshPro), typeof(TextMeshProUGUI) })
            harmony.Patch(AccessTools.DeclaredMethod(type, "SetArraySizes"), prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
    }

    internal static void Prune()
    {
        for (int i = waiting.Count - 1; i >= 0; i--)
            if (!waiting[i].Font) waiting.RemoveAt(i);
    }

    private static bool Search(TMP_FontAsset __instance, uint __0)
    {
        if (needed) return true;
        waiting.Add((__instance, __0));
        return false;
    }

    private static void Begin(TMP_Text __instance, out bool __state)
    {
        __state = needed;
        var features = __instance.fontFeatures;
        for (int i = 0; features != null && i < features.Count; i++)
            if (features[i] == OTL_FeatureTag.liga) { needed = true; break; }
        if (!needed || waiting.Count == 0) return;
        for (int i = 0; i < waiting.Count; i++)
            if (waiting[i].Font) search(waiting[i].Font, waiting[i].Glyph);
        waiting.Clear();
    }

    private static void End(bool __state) => needed = __state;

    // In the twelve Source Han Sans fonts of the game none of these glyphs, all Hangul syllables and Han characters
    // among them, starts a kerning pair or carries a mark. A search makes the font engine free the table of the last
    // font and read this one, only to find nothing.
    private const uint FirstPlain = 1829, LastPlain = 58973, LastSyllable = 58782;
    private static Func<TMP_FontAsset, uint, uint> glyphOf;
    private static MethodInfo[] searches;

    private static void PatchKerning(Harmony harmony)
    {
        static MethodInfo Find(string name, params Type[] types) => AccessTools.DeclaredMethod(typeof(TMP_FontAsset), name, types);
        var update = Find("UpdateGPOSFontFeaturesForNewlyAddedGlyphs");
        var glyph = Find("GetGlyphIndex", typeof(uint));
        searches = new[] { Find("UpdateGlyphAdjustmentRecords"), Find("UpdateDiacriticalMarkAdjustmentRecords") };
        if (update == null || glyph == null || Array.IndexOf(searches, null) >= 0) return;
        glyphOf = (Func<TMP_FontAsset, uint, uint>)glyph.CreateDelegate(typeof(Func<TMP_FontAsset, uint, uint>));
        harmony.Patch(update, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(LigatureRecords), nameof(Kern))));
    }

    private static bool Kern(TMP_FontAsset __instance, List<uint> ___m_GlyphIndexListNewlyAdded)
    {
        if (___m_GlyphIndexListNewlyAdded == null || ___m_GlyphIndexListNewlyAdded.Count == 0) return true;
        foreach (uint glyph in ___m_GlyphIndexListNewlyAdded)
            if (glyph < FirstPlain || glyph > LastPlain) return true;
        var source = __instance.sourceFontFile;
        if (!source || !source.name.StartsWith("SourceHanSans", StringComparison.Ordinal) ||
            glyphOf(__instance, 0xD7A3) != LastSyllable) return true;
        foreach (var search in searches)
            if (Harmony.GetPatchInfo(search)?.Owners.Count > 0) return true;
        ___m_GlyphIndexListNewlyAdded.Clear();
        return false;
    }
}
