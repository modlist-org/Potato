using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class ClsAndScalingOptModule : IPotatoModule
{
    public string Id => nameof(ClsAndScalingOptModule);
    public string DisplayName => "Level library, text and texture scaling";
    public string Category => "Loading & Scrub";
    public bool IsEnabled(PotatoSettings settings) => settings.EditorSnapshotAndBatch || settings.FastJsonAndDecode;

    private static readonly MethodInfo search = AccessTools.DeclaredMethod(typeof(scnCLS), "SearchLevels");
    private static readonly MethodInfo select = AccessTools.DeclaredMethod(typeof(scnCLS), "SelectLevel");
    private static readonly MethodInfo sort = AccessTools.DeclaredMethod(typeof(scnCLS), "SortLevelKeys");
    private static readonly MethodInfo strip = AccessTools.DeclaredMethod(typeof(RDUtils), "RemoveRichTags");
    private static readonly MethodInfo extension = AccessTools.DeclaredMethod(typeof(RDExtensions), "RemoveRichTags");
    private static readonly MethodInfo scale = AccessTools.DeclaredMethod(typeof(TextureScale), "ThreadedScale");
    private static readonly ParallelOptions stripes = new() { MaxDegreeOfParallelism = 4, TaskScheduler = TaskScheduler.Default };
    private static ConditionalWeakTable<Dictionary<string, GenericDataCLS>, SearchCache> searches = new();
    private static ConditionalWeakTable<List<string>, KeyIndex> indices = new();

    public void OnResetCaches()
    {
        searches = new();
        indices = new();
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Hook(string name) => new(typeof(ClsAndScalingOptModule), name);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnCLS), "CreateFloors"), transpiler: Hook(nameof(Membership)));
        harmony.Patch(strip, prefix: Hook(nameof(Strip)));
        harmony.Patch(search, transpiler: Hook(nameof(Search)));
        harmony.Patch(sort, postfix: Hook(nameof(Reindex)));
        harmony.Patch(select, transpiler: Hook(nameof(Select)));
        harmony.Patch(scale, transpiler: Hook(nameof(Schedule)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(RDString), "CharIsCJKPunctuation"), prefix: Hook(nameof(Punctuation)));
    }

    public static HashSet<string> SavedKeys(string[] lines) => new(lines, StringComparer.Ordinal);

    private static IEnumerable<CodeInstruction> Membership(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x96B360D3)) return code;
        // Only the file-present branch. A hit can skip the write-only list of existing keys.
        var keys = generator.DeclareLocal(typeof(HashSet<string>));
        code[37].operand = code[43].operand;
        code.RemoveRange(44, 3);
        code[36] = new CodeInstruction(OpCodes.Callvirt, AccessTools.Method(typeof(HashSet<string>), "Contains"));
        code[34] = new CodeInstruction(OpCodes.Ldloc, keys);
        code[24] = new CodeInstruction(OpCodes.Stloc, keys);
        code.Insert(24, CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(SavedKeys)));
        code.RemoveRange(20, 2);
        return code;
    }

    private static bool Strip(string __0, ref string __result)
    {
        __result = RemoveRichTags(__0);
        return false;
    }

    public static string RemoveRichTags(string text)
    {
        StringBuilder kept = null;
        int start = 0, open = -1;
        for (int i = 0; i < text.Length; ++i)
        {
            if (text[i] == '<') open = i;
            else if (text[i] == '>' && open >= 0)
            {
                (kept ??= new StringBuilder(text.Length)).Append(text, start, open - start);
                start = i + 1;
                open = -1;
            }
        }
        return kept == null ? text : kept.Append(text, start, text.Length - start).ToString();
    }

    public sealed class SearchCache
    {
        private readonly Dictionary<string, (string stripped, string lower)> fields = new(StringComparer.Ordinal);
        private CultureInfo culture;

        public string Normalize(string raw)
        {
            var current = CultureInfo.CurrentCulture;
            if (raw == null || current.GetType() != typeof(CultureInfo)) return raw.RemoveRichTags().ToLower();
            if (!ReferenceEquals(current, culture))
            {
                culture = current;
                fields.Clear();
            }
            if (!fields.TryGetValue(raw, out var field))
            {
                string stripped = RemoveRichTags(raw);
                field = (stripped, stripped.ToLower(current));
                fields.Add(raw, field);
            }
            return field.lower;
        }
    }

    private static SearchCache BeginSearch(scnCLS scene) =>
        scene.loadedLevels != null && RenderGuard.Exclusive(search) && RenderGuard.Exclusive(strip) &&
        RenderGuard.Exclusive(extension) ? searches.GetOrCreateValue(scene.loadedLevels) : null;

    private static bool Matches(SearchCache cache, string artist, string author, string title, string value)
    {
        return Has(artist) || Has(author) || Has(title);

        bool Has(string raw) => (cache == null ? raw.RemoveRichTags().ToLower() : cache.Normalize(raw)).Contains(value);
    }

    private static IEnumerable<CodeInstruction> Search(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x7CF6AD14)) return code;
        var cache = generator.DeclareLocal(typeof(SearchCache));
        // Read the three properties in their original order, but keep them in locals instead of a per-row array.
        var read = new List<CodeInstruction>();
        var test = new List<CodeInstruction> { new(OpCodes.Ldloc, cache) };
        foreach (int getter in new[] { 38, 43, 48 })
        {
            var field = generator.DeclareLocal(typeof(string));
            read.Add(code[getter - 1].Clone());
            read.Add(code[getter].Clone());
            read.Add(new(OpCodes.Stloc, field));
            test.Add(new(OpCodes.Ldloc, field));
        }
        test.Add(new(OpCodes.Ldloc_1));
        test.Add(CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(Matches)));
        test.Add(code[79].Clone());
        test.Add(code[90].Clone());
        code.RemoveRange(65, 26);
        code.InsertRange(65, test);
        code.RemoveRange(33, 18);
        code.InsertRange(33, read);
        code.InsertRange(15, new[] { new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(BeginSearch)),
            new CodeInstruction(OpCodes.Stloc, cache) });
        return code;
    }

    private sealed class KeyIndex
    {
        internal int Version;
        internal Dictionary<string, int> First;
        private Dictionary<string, CustomLevelTile> validated;
        private int tileVersion;
        private static readonly FieldInfo version = AccessTools.DeclaredField(typeof(Dictionary<string, CustomLevelTile>), "_version");

        // The first sort precedes prefab creation. Validate once when all tiles exist, then reject stale bindings.
        internal bool Valid(Dictionary<string, CustomLevelTile> tiles)
        {
            if (version?.GetValue(tiles) is not int stamp) return false;
            if (validated != null) return ReferenceEquals(tiles, validated) && stamp == tileVersion;
            foreach (string key in First.Keys)
                if (!tiles.TryGetValue(key, out var tile) || !tile || tile.levelKey != key) return false;
            validated = tiles;
            tileVersion = stamp;
            return true;
        }
    }

    public static Dictionary<string, int> IndexKeys(List<string> keys)
    {
        var first = new Dictionary<string, int>(keys.Count, StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; ++i)
            if (keys[i] != null) first.TryAdd(keys[i], i);
        return first;
    }

    private static void Reindex(scnCLS __instance, bool __runOriginal)
    {
        var keys = __instance.sortedLevelKeys;
        if (!__runOriginal || keys == null || ListFields<string>.Version == null) return;
        indices.Remove(keys);
        if (RenderGuard.Exclusive(sort))
            indices.Add(keys, new KeyIndex { Version = ListFields<string>.Version(keys), First = IndexKeys(keys) });
    }

    private static int TileIndex(scnCLS scene, CustomLevelTile tile, Dictionary<string, CustomLevelTile> tiles)
    {
        var keys = scene.sortedLevelKeys;
        if (keys != null && tiles != null && tiles.Count == keys.Count && tile && tile.levelKey != null &&
            indices.TryGetValue(keys, out var index) && index.Version == ListFields<string>.Version(keys) &&
            index.First.TryGetValue(tile.levelKey, out int i) && keys[i] == tile.levelKey &&
            tiles.TryGetValue(keys[i], out var candidate) && ReferenceEquals(candidate, tile) &&
            RenderGuard.Exclusive(select) && RenderGuard.Exclusive(sort) && index.Valid(tiles)) return i;
        return -1;
    }

    private static IEnumerable<CodeInstruction> Select(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0xF54A8EB0)) return code;
        // Keep the original scan on a miss, including Unity object equality and missing-key errors.
        code.InsertRange(56, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_0), code[60].Clone(),
            CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(TileIndex)), new CodeInstruction(OpCodes.Stloc_1),
            new CodeInstruction(OpCodes.Ldloc_1), new CodeInstruction(OpCodes.Ldc_I4_0),
            new CodeInstruction(OpCodes.Bge, code[71].operand) });
        return code;
    }

    private static bool Punctuation(char __0, ref bool __result)
    {
        __result = IsCjkPunctuation(__0);
        return false;
    }

    public static bool IsCjkPunctuation(char c) => (int)c switch
    {
        65292 or 65281 or 65311 or 65307 or 65306 or 65288 or 65289 or 65339 or 65341 or 12304 or 12305 or 12290 => true,
        _ => false
    };

    private static bool CanScale(Color[] inFlight, Texture2D texture, int width, int height, bool bilinear) =>
        inFlight == null && LevelLifecycle.MainThread && width > 0 && height > 0 && (long)width * height <= int.MaxValue &&
        texture && texture.isReadable && texture.width > (bilinear ? 1 : 0) && texture.height > (bilinear ? 1 : 0) &&
        RenderGuard.Exclusive(scale) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(TextureScale), "BilinearScale")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(TextureScale), "PointScale")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(TextureScale), "ColorLerpUnclamped"));

    private static IEnumerable<CodeInstruction> Schedule(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x5BE07EBA)) return code;
        // Branch around just the thread loop. Preserve the instance buffers, finish count and texture upload.
        var stock = generator.DefineLabel();
        var eligible = generator.DeclareLocal(typeof(bool));
        code[71].labels.Add(stock);
        code.InsertRange(71, new[] {
            new CodeInstruction(OpCodes.Ldloc, eligible), new CodeInstruction(OpCodes.Brfalse, stock),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[3].operand),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[56].operand),
            new CodeInstruction(OpCodes.Ldarg_1), code[29].Clone(),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[9].operand),
            new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldarg_3), code[10].Clone(),
            CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(ScalePixels)),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldloc_0), code[70].Clone(),
            new CodeInstruction(OpCodes.Br, code[132].operand) });
        code.InsertRange(0, new[] {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[3].operand),
            new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_3), code[10].Clone(),
            CodeInstruction.Call(typeof(ClsAndScalingOptModule), nameof(CanScale)), new CodeInstruction(OpCodes.Stloc, eligible) });
        return code;
    }

    public static void ScalePixels(Color[] source, int width, int height, Color[] output,
        int newWidth, int newHeight, bool bilinear = true)
    {
        float rx = bilinear ? 1f / ((float)newWidth / (width - 1)) : (float)width / newWidth;
        float ry = bilinear ? 1f / ((float)newHeight / (height - 1)) : (float)height / newHeight;
        void Rows(int start, int end)
        {
            for (int y = start; y < end; ++y)
            {
                int dst = y * newWidth;
                if (!bilinear)
                {
                    int row = (int)(ry * y) * width;
                    for (int x = 0; x < newWidth; ++x)
                        output[dst + x] = source[(int)(row + rx * x)];
                    continue;
                }
                int top = (int)Mathf.Floor(y * ry);
                float v = y * ry - top;
                for (int x = 0; x < newWidth; ++x)
                {
                    int left = (int)Mathf.Floor(x * rx);
                    int p = top * width + left;
                    float u = x * rx - left;
                    output[dst + x] = Lerp(Lerp(source[p], source[p + 1], u),
                        Lerp(source[p + width], source[p + width + 1], u), v);
                }
            }
        }
        if ((long)newWidth * newHeight <= 1024) Rows(0, newHeight);
        else Parallel.For(0, 4, stripes, stripe => Rows((int)((long)newHeight * stripe / 4),
            (int)((long)newHeight * (stripe + 1) / 4)));
    }

    private static Color Lerp(Color a, Color b, float t) => new(a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t,
        a.b + (b.b - a.b) * t, a.a + (b.a - a.a) * t);
}
