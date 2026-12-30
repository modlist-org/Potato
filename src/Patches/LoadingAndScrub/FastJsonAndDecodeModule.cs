using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using ADOFAI;
using DG.Tweening;
using GDMiniJSON;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class HexColorFastParser
{
    internal static int Digit(char c)
    {
        if ((uint)(c - '0') <= 9) return c - '0';
        int letter = (c | 32) - 'a';
        return (uint)letter < 6 ? letter + 10 : -1;
    }

    private static readonly int[] digits = MakeDigits();
    private static readonly float[] channels = MakeChannels();

    private static int[] MakeDigits()
    {
        var table = new int[256];
        for (int i = 0; i < table.Length; i++) table[i] = Digit((char)i);
        return table;
    }

    private static float[] MakeChannels()
    {
        // Color32 divides; multiplying by the rounded reciprocal changes some channels.
        var table = new float[256];
        for (int i = 0; i < table.Length; i++) table[i] = i / 255f;
        return table;
    }

    public static unsafe bool FastTryHexToColor(string hex, out Color color)
    {
        if (hex == null || hex.Length < 6)
        {
            color = Color.black;
            return false;
        }
        fixed (char* p = hex)
        {
            bool alpha = hex.Length >= 8;
            int mask = p[0] | p[1] | p[2] | p[3] | p[4] | p[5];
            if (alpha) mask |= p[6] | p[7];
            if (mask > 255) return SlowHex(hex, out color);
            var lut = digits;
            int r = (lut[p[0]] << 4) | lut[p[1]];
            int g = (lut[p[2]] << 4) | lut[p[3]];
            int b = (lut[p[4]] << 4) | lut[p[5]];
            int a = alpha ? (lut[p[6]] << 4) | lut[p[7]] : 255;
            if ((r | g | b | a) < 0) return SlowHex(hex, out color);
            var f = channels;
            color.r = f[r];
            color.g = f[g];
            color.b = f[b];
            color.a = f[a];
            return true;
        }
    }

    private static bool SlowHex(string hex, out Color color)
    {
        // HexNumber accepts whitespace around a single digit and some trailing NULs.
        byte opacity = 255;
        if (Pair(hex, 0, out byte red) && Pair(hex, 2, out byte green) && Pair(hex, 4, out byte blue) &&
            (hex.Length < 8 || Pair(hex, 6, out opacity)))
        {
            color = new Color32(red, green, blue, opacity);
            return true;
        }
        color = Color.black;
        return false;
    }

    private static bool Pair(string hex, int index, out byte value) =>
        byte.TryParse(hex.AsSpan(index, 2), NumberStyles.HexNumber, null, out value);
}

public sealed class FastJsonAndDecodeModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.FastJsonAndDecode);
    public bool IsEnabled(PotatoSettings settings) => settings.FastJsonAndDecode;
    public void OnResetCaches() => Invalidate();

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Hook(string name) => new(typeof(FastJsonAndDecodeModule), name);
        bool cacheEnums = ctx.Settings.CachePropertyEnums;
        harmony.Patch(decodeLevel, prefix: cacheEnums ? Hook(nameof(EnterDecode)) : null,
            transpiler: Hook(nameof(LegacyPauses)), finalizer: cacheEnums ? Hook(nameof(LeaveDecode)) : null);
        if (cacheEnums)
            harmony.Patch(decodeEvent, transpiler: Hook(nameof(PropertyConversions)));
        // Keep editor metadata and other non-chart consumers on the game's JSON reader.
        harmony.Patch(AccessTools.DeclaredMethod(typeof(LevelData), "LoadLevel", new[] { typeof(string), typeof(LoadResult).MakeByRefType() }),
            prefix: Hook(nameof(StockChart)), transpiler: Hook(nameof(ChartReads)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(LevelData), "GetCustomLevelName", new[] { typeof(string) }),
            transpiler: Hook(nameof(ChartReads)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Json), "DeserializePartially", new[] { typeof(string), typeof(string) }),
            prefix: Hook(nameof(Partial)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(LevelEvent), "FixDefaultValues", new[] { typeof(Dictionary<string, object>) }),
            prefix: Hook(nameof(Migrate)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(RDUtils), "TryHexToColor", new[] { typeof(string), typeof(Color).MakeByRefType() }),
            prefix: Hook(nameof(Hex)));

        var manager = typeof(TextureManager);
        var status = typeof(LoadResult).MakeByRefType();
        harmony.Patch(AccessTools.DeclaredMethod(manager, "LoadTexture", new[] { typeof(string), status, typeof(int) }),
            prefix: new HarmonyMethod(typeof(TexturePrefetch), nameof(TexturePrefetch.Load)),
            transpiler: new HarmonyMethod(typeof(TexturePrefetch), nameof(TexturePrefetch.LoadImage)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "AddTexture",
            new[] { typeof(string), status, typeof(string), typeof(int), typeof(bool) }), transpiler: Hook(nameof(Probe)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "GetOrAddSprite",
            new[] { typeof(string), typeof(string), status }), transpiler: Hook(nameof(Probe)));
        PaddedImages.Patch(harmony);
        LigatureRecords.Patch(harmony);
        harmony.Patch(AccessTools.DeclaredMethod(manager, "MarkAllUnused", Type.EmptyTypes), prefix: Hook(nameof(Invalidate)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "Unload", new[] { typeof(bool) }), prefix: Hook(nameof(Invalidate)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "ReloadAssets", new[] { typeof(bool), typeof(bool) }),
            prefix: Hook(nameof(BeginLoad)), finalizer: Hook(nameof(EndLoad)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) }),
            prefix: Hook(nameof(BeginLoad)), finalizer: Hook(nameof(EndLoad)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrDecorationManager), "ResetDecorations", Type.EmptyTypes),
            prefix: Hook(nameof(BeginLoad)), finalizer: Hook(nameof(EndLoad)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) }),
            prefix: Hook(nameof(BeginLoad)), finalizer: Hook(nameof(EndLoad)));
    }

    private static IEnumerable<CodeInstruction> ChartReads(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.DeclaredMethod(typeof(Json), nameof(Json.Deserialize)),
            AccessTools.DeclaredMethod(typeof(FastJsonAndDecodeModule), nameof(ParseChart)));

    private static object ParseChart(string json)
    {
        try
        {
            var result = FastJsonParser.Parse(json, Main.Settings.PoolChartKeys);
            Interlocked.Increment(ref PotatoStats.JsonFastParses);
            return result;
        }
        catch (FormatException)
        {
            // MiniJSON gets something out of many damaged charts. One that makes it throw is refused.
            try { return Json.Deserialize(json); }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { return null; }
        }
        catch (Exception) { return Json.Deserialize(json); }
    }

    private static readonly MethodInfo decodeLevel = AccessTools.DeclaredMethod(typeof(LevelData), "Decode",
        new[] { typeof(Dictionary<string, object>), typeof(LoadResult).MakeByRefType() });
    private static readonly MethodInfo decodeEvent = AccessTools.DeclaredMethod(typeof(LevelEvent), "Decode",
        new[] { typeof(Dictionary<string, object>), typeof(string), typeof(bool) });

    public static void IndexPause(Dictionary<int, LevelEvent> first, LevelEvent e)
    {
        if (e.eventType == LevelEventType.Pause) first?.TryAdd(e.floor, e);
    }

    private static Dictionary<int, LevelEvent> BeginPauses() =>
        RenderGuard.Exclusive(decodeLevel) && RenderGuard.Exclusive(decodeEvent) ? new() : null;

    private static LevelEvent FirstPause(Dictionary<int, LevelEvent> first, LevelEvent roam) =>
        first.TryGetValue(roam.floor, out var pause) ? pause : null;

    // Keep the map in this Decode frame. Queued pauses never pass through the original prepass.
    private static IEnumerable<CodeInstruction> LegacyPauses(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0x12C7F755)) return code;
        var map = generator.DeclareLocal(typeof(Dictionary<int, LevelEvent>));
        var stock = generator.DefineLabel();
        var store = generator.DefineLabel();
        code[776].labels.Add(store);
        code[770].labels.Add(stock);
        code.InsertRange(770, new[] {
            new CodeInstruction(OpCodes.Ldloc, map), new CodeInstruction(OpCodes.Brfalse, stock),
            new CodeInstruction(OpCodes.Ldloc, map), code[641].Clone(), code[642].Clone(),
            CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(FirstPause)),
            new CodeInstruction(OpCodes.Br, store) });
        code.InsertRange(335, new[] {
            new CodeInstruction(OpCodes.Ldloc, map), code[335].Clone(),
            CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(IndexPause)) });
        code.InsertRange(327, new[] {
            CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(BeginPauses)),
            new CodeInstruction(OpCodes.Stloc, map) });
        return code;
    }
    private static readonly string[] stockEvents = StockEvents();
    private static string[] StockEvents()
    {
        var values = (LevelEventType[])Enum.GetValues(typeof(LevelEventType));
        var result = new string[values.Length];
        foreach (var type in values)
            if (type != LevelEventType.None && (uint)type < result.Length) result[(int)type] = type.ToString();
        return result;
    }

    internal sealed class Values
    {
        internal (string Name, object Value)[] Names;
        internal object[] Dense;
        internal Dictionary<int, object> Sparse;
        private int nameCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Hash(string name, int mask) =>
            (mask < 64 ? name.Length * 31 + name[0] + name[name.Length - 1] * 7 : name.GetHashCode()) & mask;

        internal void Add(string name, object value)
        {
            if (Names == null) Names = new (string, object)[16];
            else if (nameCount * 2 >= Names.Length)
            {
                var previous = Names;
                Names = new (string, object)[previous.Length * 2];
                foreach (var entry in previous)
                    if (entry.Name != null) Insert(entry.Name, entry.Value);
            }
            Insert(name, value);
            nameCount++;
        }

        private void Insert(string name, object value)
        {
            int mask = Names.Length - 1;
            int i = Hash(name, mask);
            while (Names[i].Name != null) i = (i + 1) & mask;
            Names[i] = (name, value);
        }
    }
    public sealed class DecodeScope
    {
        private readonly Dictionary<Type, Values> types = new();
        private Type lastType;
        private Values lastValues;
        internal int Count;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Values Cache(Type type, LevelEvent ev)
        {
            if (ev != null && !Stock(ev)) return null;
            return ReferenceEquals(type, lastType) ? lastValues : Lookup(type);
        }

        private static bool Stock(LevelEvent ev) => ev.info?.type == ev.eventType &&
            ev.info.GetType() == typeof(LevelEventInfo) && (uint)ev.eventType < stockEvents.Length &&
            stockEvents[(int)ev.eventType] is string expected &&
            string.Equals(expected, ev.info.name, StringComparison.Ordinal);

        private Values Lookup(Type type)
        {
            if (type == null) return null;
            if (!types.TryGetValue(type, out var values))
            {
                // The game's own enums, and the two of other assemblies that it gives to event fields.
                if (Count >= 4096 || type == typeof(LevelEventType) || type.Assembly != typeof(LevelEvent).Assembly &&
                    type != typeof(Ease) && type != typeof(ParticleSystemShapeMultiModeValue) || !type.IsEnum) return null;
                types.Add(type, values = new());
            }
            lastType = type;
            return lastValues = values;
        }
    }
    [ThreadStatic] private static DecodeScope scope;

    public static void EnterDecode(out DecodeScope __state)
    {
        __state = scope;
        scope = RenderGuard.Exclusive(decodeLevel) && RenderGuard.Exclusive(decodeEvent) ? new() : null;
    }
    public static void LeaveDecode(DecodeScope __state) => scope = __state;

    public static object ParseProperty(Type type, string name, LevelEvent ev = null)
    {
        var current = scope;
        if (current == null || name == null || name.Length == 0) return Enum.Parse(type, name);
        var cache = current.Cache(type, ev);
        if (cache == null) return Enum.Parse(type, name);
        var names = cache.Names;
        if (names != null)
        {
            int mask = names.Length - 1;
            int i = Values.Hash(name, mask);
            while (true)
            {
                ref var entry = ref names[i];
                if (entry.Name == null) break;
                if (ReferenceEquals(entry.Name, name) || entry.Name == name)
                {
                    PotatoStats.EnumHits++;
                    return entry.Value;
                }
                i = (i + 1) & mask;
            }
        }
        object value = Enum.Parse(type, name);
        if (current.Count < 4096) { cache.Add(name, value); current.Count++; }
        return value;
    }

    public static object BoxProperty(Type type, int number, LevelEvent ev = null)
    {
        var current = scope;
        if (current == null) return Enum.ToObject(type, number);
        var cache = current.Cache(type, ev);
        if (cache == null) return Enum.ToObject(type, number);
        if ((uint)number < 64 && cache.Dense != null)
        {
            object hit = cache.Dense[number];
            if (hit != null) { PotatoStats.EnumHits++; return hit; }
        }
        return BoxSlow(current, cache, type, number);
    }

    private static object BoxSlow(DecodeScope current, Values cache, Type type, int number)
    {
        if (cache.Sparse != null && cache.Sparse.TryGetValue(number, out var hit))
        {
            PotatoStats.EnumHits++;
            return hit;
        }
        var value = Enum.ToObject(type, number);
        if (current.Count < 4096)
        {
            if ((uint)number < 64) (cache.Dense ??= new object[64])[number] = value;
            else (cache.Sparse ??= new()).Add(number, value);
            current.Count++;
        }
        return value;
    }

    private static IEnumerable<CodeInstruction> PropertyConversions(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var parse = AccessTools.DeclaredMethod(typeof(Enum), "Parse", new[] { typeof(Type), typeof(string) });
        var box = AccessTools.DeclaredMethod(typeof(Enum), "ToObject", new[] { typeof(Type), typeof(int) });
        var sites = code.FindAll(c => c.Calls(parse) || c.Calls(box));
        if (sites.Count != 3 || !sites[0].Calls(box) || !sites[1].Calls(parse) || !sites[2].Calls(parse) ||
            sites.Exists(c => c.labels.Count != 0 || c.blocks.Count != 0) ||
            code.IndexOf(sites[0]) < 1 || code.IndexOf(sites[2]) + 1 >= code.Count ||
            code[code.IndexOf(sites[0]) - 1].opcode != OpCodes.Unbox_Any ||
            code[code.IndexOf(sites[1]) - 1].opcode != OpCodes.Isinst ||
            code[code.IndexOf(sites[2]) + 1].operand as Type != typeof(TileRelativeTo))
        {
            Main.Warn("LevelEvent.Decode: unexpected property conversions, using stock");
            return code;
        }
        foreach (var call in sites)
        {
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_0));
            call.operand = AccessTools.Method(typeof(FastJsonAndDecodeModule), call.Calls(box) ? nameof(BoxProperty) : nameof(ParseProperty));
        }
        // Both maps receive an entry for each encoded property, including disabled defaults.
        for (int i = 0; i < code.Count; i++)
        {
            var op = code[i];
            if (op.opcode != OpCodes.Newobj || op.operand is not ConstructorInfo ctor || ctor.GetParameters().Length != 0 ||
                (ctor.DeclaringType != typeof(Dictionary<string, object>) && ctor.DeclaringType != typeof(Dictionary<string, bool>)) ||
                op.labels.Count != 0 || op.blocks.Count != 0) continue;
            op.operand = AccessTools.Constructor(ctor.DeclaringType, new[] { typeof(int) });
            code.Insert(i++, new CodeInstruction(OpCodes.Ldarg_0));
            code.Insert(i++, CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(PropertyCount)));
        }
        return code;
    }

    private static int PropertyCount(LevelEvent row) => scope == null ? 0 : row.info?.propertiesInfo?.Count ?? 0;

    private static bool StockChart(LevelData __instance) => !VirtualEditor.Owns(__instance);

    private static bool Partial(string __0, string __1, ref object __result)
    {
        if (__1 != "actions") return true;
        try
        {
            __result = FastJsonParser.ParsePartially(__0, __1);
            Interlocked.Increment(ref PotatoStats.JsonFastParses);
            return false;
        }
        catch (Exception) { return true; }
    }

    private static bool Migrate(LevelEvent __instance) => __instance.info?.propertiesInfo == null ||
        __instance.eventType is LevelEventType.AddDecoration or LevelEventType.AddText or LevelEventType.CustomBackground
            or LevelEventType.BackgroundSettings or LevelEventType.ScalePlanets;

    private static bool Hex(string __0, ref Color __1, ref bool __result)
    {
        __result = HexColorFastParser.FastTryHexToColor(__0, out __1);
        return false;
    }

    [ThreadStatic] private static int depth;
    [ThreadStatic] private static Dictionary<(TextureManager, string, bool), (string path, int size, bool internalAsset, DateTime time, object asset)> stamps;

    private static void Invalidate() { stamps?.Clear(); LigatureRecords.Prune(); PaddedImages.Trim(); }
    // Nested loads and forced reloads both start a fresh probe window.
    private static void BeginLoad() { depth++; Invalidate(); }
    private static void EndLoad() { depth--; Invalidate(); }

    private static IEnumerable<CodeInstruction> Probe(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        int at = code.FindIndex(c => c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo ctor &&
            ctor.DeclaringType == typeof(FileInfo) && ctor.GetParameters().Length == 1 &&
            ctor.GetParameters()[0].ParameterType == typeof(string));
        if (at < 0 || at + 1 >= code.Count || !code[at + 1].Calls(AccessTools.PropertyGetter(typeof(FileSystemInfo), "LastWriteTimeUtc")) ||
            code[at + 1].labels.Count != 0 || code[at + 1].blocks.Count != 0) return code;
        bool sprite = original.Name == "GetOrAddSprite";
        if (sprite && Main.Settings.GuardBrokenSprites)
        {
            var load = AccessTools.DeclaredMethod(typeof(TextureManager), "LoadTexture",
                new[] { typeof(string), typeof(LoadResult).MakeByRefType(), typeof(int) });
            int i = code.FindIndex(c => c.Calls(load));
            if (i <= at + 1 || i + 3 >= code.Count || i != code.FindLastIndex(c => c.Calls(load)) ||
                !code[i - 2].IsLdarg(3) || !code[i + 1].IsStloc() || !code[i + 2].IsLdarg(3) ||
                code[i + 3].opcode != OpCodes.Ldind_I4 || code[i].blocks.Count != 0 ||
                code[i + 1].blocks.Count != 0 || code[i + 1].labels.Count != 0)
            {
                Main.Warn("GetOrAddSprite: unexpected texture status flow, using stock");
                return code;
            }
            code.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_3),
                CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(GuardSprite)) });
        }
        if (sprite) code = new List<CodeInstruction>(code.MethodReplacer(AccessTools.DeclaredMethod(typeof(TextureManager), "LoadTexture"),
            AccessTools.DeclaredMethod(typeof(TexturePrefetch), nameof(TexturePrefetch.LoadSprite))));
        code[at].opcode = OpCodes.Ldarg_0;
        code[at].operand = null;
        code.RemoveAt(at + 1);
        code.InsertRange(at + 1, new[] { new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(sprite ? OpCodes.Ldc_I4_M1 : OpCodes.Ldarg_S, sprite ? null : (object)(byte)4),
            new CodeInstruction(sprite ? OpCodes.Ldc_I4_0 : OpCodes.Ldarg_S, sprite ? null : (object)(byte)5),
            new CodeInstruction(sprite ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
            CodeInstruction.Call(typeof(FastJsonAndDecodeModule), nameof(Timestamp)) });
        return code;
    }

    public static Texture2D GuardSprite(Texture2D texture, ref LoadResult status)
    {
        if (ReferenceEquals(texture, null) && status == LoadResult.Successful)
            status = LoadResult.Error;
        return texture;
    }

    private static DateTime Timestamp(string path, TextureManager manager, string key, int size, bool internalAsset, bool sprite)
    {
        if (sprite && EditorSession.Fresh(manager, key, path) && manager.customSprites.TryGetValue(key, out var known) && known?.texture)
            return known.fileLastModified;
        if (depth <= 0 || string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return TexturePrefetch.Ask(path, sprite).LastWriteTimeUtc;
        var id = (manager, key, sprite);
        object asset = null;
        DateTime recorded = default;
        if (sprite && manager.customSprites.TryGetValue(key, out var s) && s?.texture)
        {
            asset = s;
            recorded = s.fileLastModified;
        }
        if (!sprite && manager.customTextures.TryGetValue(key, out var t) && t?.texture)
        {
            asset = t;
            recorded = t.fileLastModified;
        }
        stamps ??= new();
        if (stamps.TryGetValue(id, out var memo))
        {
            if (asset != null && asset == memo.asset && memo.path == path && memo.size == size &&
                memo.internalAsset == internalAsset && memo.time == recorded) return recorded;
            stamps.Remove(id);
        }
        var file = TexturePrefetch.Ask(path, sprite);
        DateTime time = file.LastWriteTimeUtc;
        // Mutable editor assets must remain observable during a synchronous reload.
        if (asset != null && time == recorded && file.Exists && (!ADOBase.isLevelEditor || file.IsReadOnly))
            stamps[id] = (path, size, internalAsset, time, asset);
        return time;
    }
}
