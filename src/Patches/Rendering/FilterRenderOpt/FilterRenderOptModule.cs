using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityStandardAssets.ImageEffects;

namespace Potato;

internal sealed class FilterRenderOptModule : IPotatoModule
{
    public string Id => nameof(FilterRenderOptModule);
    public bool IsEnabled(PotatoSettings s) => s.FilterPropertyIds;

    // Single-pass effects with a private material, one setter per property and destruction on disable.
    // Grayscale, Invert and legacy Gaussian already belong to FilterGpuPassModule.
    private static readonly Type[] effects =
    {
        typeof(CameraFilterPackLegacy_TV_80), typeof(CameraFilterPackLegacy_Color_Sepia),
        typeof(CameraFilterPackLegacy_Blur_Focus), typeof(CameraFilterPackLegacy_Distortion_FishEye),
        typeof(CameraFilterPackLegacy_Color_Contrast), typeof(CameraFilterPackLegacy_Distortion_Wave_Horizontal),
        typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration), typeof(CameraFilterPackLegacy_FX_Glitch1),
        typeof(CameraFilterPackLegacy_Film_Grain), typeof(CameraFilterPackLegacy_Light_Water2),
        typeof(CameraFilterPackLegacy_Sharpen_Sharpen), typeof(CameraFilterPackLegacy_TV_CompressionFX),
        typeof(CameraFilterPackLegacy_TV_LED), typeof(CameraFilterPackLegacy_TV_Posterize),
        typeof(CameraFilterPackLegacy_Noise_TV), typeof(CameraFilterPackLegacy_Atmosphere_Rain),
        typeof(CameraFilterPackLegacy_Edge_Neon), typeof(CameraFilterPackLegacy_Drawing_Paper),
        typeof(CameraFilterPackLegacy_Pixelisation_OilPaint), typeof(CameraFilterPackLegacy_Atmosphere_Snow_8bits),
        typeof(CameraFilterPack_Blur_GaussianBlur), typeof(CameraFilterPack_Blur_Radial),
        typeof(CameraFilterPack_Blur_Radial_Fast), typeof(CameraFilterPack_Blur_Noise),
        typeof(CameraFilterPack_Color_Chromatic_Aberration), typeof(CameraFilterPack_Color_Contrast),
        typeof(CameraFilterPack_TV_Chromatical2), typeof(CameraFilterPack_Edge_Edge_filter),
        typeof(CameraFilterPack_FX_Glitch1), typeof(CameraFilterPack_Light_Water2),
        typeof(CameraFilterPack_TV_Old_Movie_2), typeof(CameraFilterPack_Distortion_FishEye),
        typeof(CameraFilterPack_EXTRA_Rotation), typeof(CameraFilterPack_Pixel_Pixelisation),
        typeof(CameraFilterPack_AAA_SuperComputer), typeof(ScreenTile), typeof(ScreenScroll)
    };

    private static readonly Dictionary<string, int> ids = new(128);
    // The filters whose method is rewritten. A chart adds the others that it uses.
    private static readonly HashSet<Type> rewritten = new();
    private static Harmony patcher;
    private static ConditionalWeakTable<Material, Uniforms> cache = new();
    private static ConditionalWeakTable<MonoBehaviour, Uniforms> owners = new();
    internal static int generation;
    internal static bool Installed { get; private set; }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        var render = new HarmonyMethod(typeof(FilterRenderOptModule), nameof(Rewrite));
        foreach (var effect in effects) harmony.Patch(FilterGpuPassModule.Render(effect), transpiler: render);
        patcher = harmony;
        rewritten.Clear();
        rewritten.UnionWith(effects);
        // FilterChain rewrites these two.
        rewritten.Add(typeof(CameraMotionBlur));
        rewritten.Add(typeof(VideoBloom));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVfxPlus), "ScrubToTime"),
            prefix: new HarmonyMethod(typeof(FilterRenderOptModule), nameof(Invalidate)));
        // Filters that may rest or join, and the effects that may then read or draw to another image.
        FilterFusion.Apply(harmony, effects.Concat(new[]
        {
            typeof(CameraFilterPackLegacy_Color_Invert), typeof(CameraFilterPackLegacy_Real_VHS),
            typeof(CameraFilterPackLegacy_TV_50), typeof(CameraFilterPackLegacy_TV_ARCADE),
            typeof(CameraFilterPackLegacy_TV_Video3D), typeof(CameraFilterPackLegacy_Blizzard),
            typeof(CameraFilterPackLegacy_Pixel_Pixelisation), typeof(CameraFilterPackLegacy_Edge_BlackLine),
            typeof(CameraFilterPackLegacy_FX_Hexagon_Black), typeof(CameraFilterPackLegacy_FX_superDot),
            typeof(CameraFilterPackLegacy_FX_8bits_gb), typeof(CameraFilterPackLegacy_FX_Funk),
            typeof(CameraFilterPackLegacy_AAA_WaterDrop), typeof(CameraFilterPackLegacy_Oculus_NightVision1),
            typeof(CameraFilterPack_Glow_Glow), typeof(CameraFilterPack_Glow_Glow_Color),
            typeof(CameraFilterPack_Blur_Tilt_Shift), typeof(CameraFilterPack_Blur_Tilt_Shift_Hole),
            typeof(CameraFilterPack_Blur_Tilt_Shift_V), typeof(CameraFilterPack_Blur_Movie),
            typeof(CameraFilterPack_Blur_Blurry), typeof(CameraFilterPack_Blur_Focus),
            typeof(CameraFilterPack_Color_GrayScale), typeof(CameraFilterPack_Color_Invert),
            typeof(CameraFilterPack_Colors_Brightness), typeof(CameraFilterPack_Color_Sepia),
            typeof(CameraFilterPack_Sharpen_Sharpen), typeof(CameraFilterPack_TV_WideScreenHorizontal),
            typeof(CameraFilterPack_TV_WideScreenVertical), typeof(CameraFilterPack_TV_WideScreenHV),
            typeof(CameraFilterPack_TV_WideScreenCircle), typeof(CameraFilterPack_TV_PlanetMars),
            typeof(CameraFilterPack_Atmosphere_Rain_Pro), typeof(CameraFilterPack_Blur_Bloom),
            typeof(CameraFilterPack_Color_Noise), typeof(PolarScreen), typeof(CameraMotionBlur), typeof(VideoBloom)
        }));
        FilterChain.Apply(harmony);
        FilterPrewarm.Apply(harmony);
        Installed = true;
    }

    internal static bool Fuse(MonoBehaviour __instance, ref RenderTexture __0, ref RenderTexture __1) =>
        FilterFusion.Render(__instance, ref __0, ref __1);

    internal static void Invalidate() => generation++;

    internal static void Prepare(MonoBehaviour owner)
    {
        if (!Installed || !owner) return;
        if (!owners.TryGetValue(owner, out _)) owners.Add(owner, new Uniforms());
        var type = owner.GetType();
        if (!rewritten.Add(type) || FilterGpuPassModule.Render(type) is not { } method) return;
        try { patcher.Patch(method, transpiler: new HarmonyMethod(typeof(FilterRenderOptModule), nameof(Rewrite)) { priority = Priority.Last }); }
        catch (Exception ex) { Main.Warn($"{type.Name} keeps the game's own uniforms: {ex.Message}"); }
    }

    public void OnResetCaches()
    {
        Invalidate();
        FilterFusion.Forget();
    }

    internal static void Shutdown()
    {
        Installed = false;
        cache = new();
        owners = new();
        FilterFusion.Shutdown();
        FilterPrewarm.Release();
    }

    internal sealed class Uniforms
    {
        internal Material Material;
        internal Shader Shader;
        internal int Width, Height, Generation, Valid;
        internal bool Dynamic;
        internal readonly Vector4[] Values = new Vector4[12];

        internal unsafe bool Same(int slot, Vector4 value)
        {
            if ((Valid & (1 << slot)) == 0) return false;
            var old = Values[slot];
            var a = (uint*)&old;
            var b = (uint*)&value;
            return a[0] == b[0] && a[1] == b[1] && a[2] == b[2] && a[3] == b[3];
        }

        internal void Record(int slot, Vector4 value)
        {
            Values[slot] = value;
            Valid |= 1 << slot;
        }
    }

    internal static Uniforms Begin(Material material, MonoBehaviour owner, RenderTexture source)
    {
        if (source is null) return null;
        if (!owners.TryGetValue(owner, out var state)) owners.Add(owner, state = new Uniforms());
        if (!ReferenceEquals(state.Material, material))
        {
            state.Valid = 0;
            if (cache.TryGetValue(material, out var prior))
            {
                if (!ReferenceEquals(prior, state))
                {
                    prior.Valid = 0;
                    prior.Material = null;
                    return null;
                }
            }
            else cache.Add(material, state);
            state.Material = material;
        }
        var shader = material.shader;
        if (!ReferenceEquals(shader, state.Shader))
        {
            state.Valid = 0;
            state.Shader = shader;
            // Never allocate keyword arrays or assume a variant is unchanged.
            state.Dynamic = !shader || shader.keywordSpace.keywordCount != 0;
        }
        if (state.Dynamic) return null;
        int width = source.width, height = source.height;
        if (state.Generation != generation || state.Width != width || state.Height != height)
        {
            state.Valid = 0;
            state.Generation = generation;
            state.Width = width;
            state.Height = height;
        }
        return state;
    }

    internal static void SetFloat(Material material, int id, float value, Uniforms state, int slot)
    {
        var bits = new Vector4(value, 0);
        if (state != null && state.Same(slot, bits)) return;
        material.SetFloat(id, value);
        state?.Record(slot, bits);
    }

    internal static void SetVector(Material material, int id, Vector4 value, Uniforms state, int slot)
    {
        if (state != null && state.Same(slot, value)) return;
        material.SetVector(id, value);
        state?.Record(slot, value);
    }

    internal static void SetColor(Material material, int id, Color value, Uniforms state, int slot)
    {
        if (state != null && state.Same(slot, value)) return;
        material.SetColor(id, value);
        state?.Record(slot, value);
    }

    // Keep stock value producers (including RNG and TimeX), branch targets and both Blits.
    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator) =>
        FilterChain.Guard(Number(CacheUniforms(instructions, original, generator)), original, generator);

    // A name costs a search in the engine for each write. The methods that CacheUniforms leaves alone still get numbers.
    private static IEnumerable<CodeInstruction> Number(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int name = -1;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].opcode == OpCodes.Ldstr) name = i;
            if (code[i].operand is not MethodInfo call) continue;
            var args = call.GetParameters();
            if (!args.Any(p => p.ParameterType == typeof(string))) continue;
            if (name >= 0 && call.DeclaringType == typeof(Material) && args.Length == 2 && args[0].ParameterType == typeof(string) &&
                AccessTools.DeclaredMethod(typeof(Material), call.Name, new[] { typeof(int), args[1].ParameterType }) is { } numbered)
            {
                code[name].operand = Numbered((string)code[name].operand);
                code[name].opcode = OpCodes.Ldc_I4;
                code[i].operand = numbered;
            }
            name = -1;
        }
        return code;
    }

    private static int Numbered(string name)
    {
        if (!ids.TryGetValue(name, out int id)) ids.Add(name, id = Shader.PropertyToID(name));
        return id;
    }

    private static IEnumerable<CodeInstruction> CacheUniforms(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = instructions.ToList();
        var getter = AccessTools.PropertyGetter(original.DeclaringType, "material");
        if (getter == null) return code;
        var sites = new List<(int start, int end, string name, MethodInfo setter)>();
        int last = -1;
        for (int i = 1; i < code.Count; i++)
        {
            if (!code[i].Calls(getter)) continue;
            if (last >= 0 || code[i - 1].opcode != OpCodes.Ldarg_0 || code[i].labels.Count != 0 ||
                i + 1 >= code.Count) return code;
            if (code[i + 1].opcode != OpCodes.Ldstr)
            {
                if (code[i + 1].operand is not MethodInfo { Name: "Blit" }) return code;
                last = i;
                continue;
            }
            string name = (string)code[i + 1].operand;
            int end = i + 2;
            while (end < code.Count && (code[end].operand as MethodInfo)?.DeclaringType != typeof(Material)) end++;
            if (end >= code.Count || code[end].operand is not MethodInfo setter ||
                setter.Name is not ("SetFloat" or "SetVector" or "SetColor" or "SetTexture") ||
                setter.GetParameters().Length != 2 || setter.GetParameters()[0].ParameterType != typeof(string) ||
                sites.Any(s => s.name == name)) return code;
            sites.Add((i, end, name, setter));
            i = end;
        }
        if (sites.Count is 0 or > 12 || last < 0) return code;
        for (int i = sites[0].start; i <= last; i++)
            if (code[i].labels.Count != 0 || code[i].blocks.Count != 0 ||
                code[i].opcode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch) return code;

        var mat = generator.DeclareLocal(typeof(Material));
        var state = generator.DeclareLocal(typeof(Uniforms));
        void Reuse(int i)
        {
            code[i - 1] = new CodeInstruction(OpCodes.Ldloc, mat);
            code[i] = new CodeInstruction(OpCodes.Nop);
        }
        Reuse(last);
        for (int slot = sites.Count - 1; slot >= 0; slot--)
        {
            var (start, end, name, setter) = sites[slot];
            code[start + 1] = new CodeInstruction(OpCodes.Ldc_I4, Numbered(name));
            if (slot != 0) Reuse(start);
            if (name == "_TimeX" || setter.Name == "SetTexture")
            {
                code[end].operand = AccessTools.DeclaredMethod(typeof(Material), setter.Name,
                    new[] { typeof(int), setter.GetParameters()[1].ParameterType });
                continue;
            }
            code[end] = CodeInstruction.Call(typeof(FilterRenderOptModule), setter.Name);
            code.InsertRange(end, new[] { new CodeInstruction(OpCodes.Ldloc, state), new(OpCodes.Ldc_I4, slot) });
        }
        code.InsertRange(sites[0].start + 1, new[]
        {
            new CodeInstruction(OpCodes.Dup), new(OpCodes.Stloc, mat), new(OpCodes.Dup),
            new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1),
            CodeInstruction.Call(typeof(FilterRenderOptModule), nameof(Begin)), new(OpCodes.Stloc, state)
        });
        return code;
    }
}
