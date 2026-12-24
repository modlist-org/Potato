using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class FilterGpuPassModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.FilterPropertyIds);
    public string DisplayName => "Filter IDs, temporary lifetimes and resolution";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings s) => s.FilterPropertyIds || s.ExtraFilterLifetimeFix ||
        (s.FilterReflectionAndBlitFix && NormalizeScale(s.FilterResolutionScale) < 1f);

    internal static MethodInfo Render(Type type) =>
        AccessTools.DeclaredMethod(type, "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });

    // Rewritten filters that ask FilterFusion whether their own pass is needed.
    internal static readonly HashSet<MethodBase> Fused = new();

    private static readonly Dictionary<Type, string[]> signatures = new()
    {
        [typeof(CameraFilterPackLegacy_Color_GrayScale)] = new[] { "_TimeX", "_Intensity", "_ScreenResolution" },
        [typeof(CameraFilterPackLegacy_Color_Invert)] = new[] { "_TimeX", "_ScreenResolution" },
        [typeof(CameraFilterPackLegacy_Blur_Blurry)] = new[] { "_TimeX", "_Amount", "_ScreenResolution" },
        [typeof(CameraFilterPackLegacy_Blur_GaussianBlur)] = new[] { "_TimeX", "_Distortion", "_ScreenResolution", "_BlurDirection", "_BlurDirection" },
        [typeof(CameraFilterPack_Color_GrayScale)] = new[] { "_TimeX", "_Fade", "_ScreenResolution" },
        [typeof(CameraFilterPack_Color_Invert)] = new[] { "_TimeX", "_Fade", "_ScreenResolution" }
    };

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        RenderGuard.Install(harmony);
        HarmonyMethod Hook(string name) => new(typeof(FilterGpuPassModule), name);
        if (ctx.Settings.FilterPropertyIds)
            foreach (var type in signatures.Keys)
            {
                var method = Render(type);
                if (!RenderGuard.Exclusive(method)) continue;
                RenderGuard.Watch(method);
                harmony.Patch(method, transpiler: Hook(nameof(PropertyIds)));
            }
        if (NormalizeScale(ctx.Settings.FilterResolutionScale) < 1f)
        {
            RenderGuard.Watch(Render(typeof(CameraFilterPack_Glow_Glow)));
            RenderGuard.Watch(Render(typeof(CameraFilterPack_Blur_Tilt_Shift)));
        }
        if (!ctx.Settings.ExtraFilterLifetimeFix) return;
        foreach (var type in new[] { typeof(CameraFilterPack_Glow_Glow_Color),
            typeof(CameraFilterPack_Blur_Tilt_Shift_Hole), typeof(CameraFilterPack_Blur_Tilt_Shift_V) })
        {
            var method = Render(type);
            if (!RenderGuard.Exclusive(method)) continue;
            RenderGuard.Watch(method);
            harmony.Patch(method, prefix: Hook(nameof(Extra)));
        }
    }

    public void OnResetCaches()
    {
        if (RenderGuard.Active<FilterGpuPassModule>()) RenderGuard.CheckOwners();
    }

    public static float NormalizeScale(float scale) => scale == 0.5f || scale == 0.75f ? scale : 1f;

    internal static void ScaleIntermediates(MonoBehaviour effect, ref int width, ref int height)
    {
        float scale = NormalizeScale(Main.Settings.FilterResolutionScale);
        if (scale == 1f || width <= 0 || height <= 0 || !RenderGuard.Active<FilterGpuPassModule>() ||
            !RenderGuard.Gameplay()) return;
        var cam = ADOBase.controller.camy;
        if (effect.gameObject != cam.camobj.gameObject && effect.gameObject != cam.BGcam.gameObject) return;
        width = Mathf.Max(1, Mathf.RoundToInt(width * scale));
        height = Mathf.Max(1, Mathf.RoundToInt(height * scale));
    }

    private static bool Extra(MonoBehaviour __instance, RenderTexture sourceTexture, RenderTexture destTexture,
        ref float ___TimeX, ref Material ___SCMaterial)
    {
        CustomFpsRenderModule.Effect(__instance);
        if (!Main.Settings.ExtraFilterLifetimeFix || !RenderGuard.Gameplay() || sourceTexture == null) return true;
        int divisor;
        float amount, a, b, c;
        Shader shader;
        switch (__instance)
        {
            case CameraFilterPack_Glow_Glow_Color glow:
                (shader, divisor, amount, a, b, c) = (glow.SCShader, glow.FastFilter, glow.Amount, glow.Threshold, glow.Intensity, glow.Precision);
                break;
            case CameraFilterPack_Blur_Tilt_Shift_Hole hole:
                (shader, divisor, amount, a, b, c) = (hole.SCShader, hole.FastFilter, hole.Amount, hole.Smooth, hole.Size, hole.PositionX);
                break;
            case CameraFilterPack_Blur_Tilt_Shift_V tilt:
                (shader, divisor, amount, a, b, c) = (tilt.SCShader, tilt.FastFilter, tilt.Amount, tilt.Smooth, tilt.Size, tilt.Position);
                break;
            default: return true;
        }
        if (shader == null || divisor == 1 && sourceTexture != destTexture) return true;
        if (___SCMaterial && ___SCMaterial.shader != shader) return true;
        if (___SCMaterial == null) ___SCMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        FilterReflectionAndBlitFixModule.Blit(__instance, sourceTexture, destTexture, ___SCMaterial, ref ___TimeX,
            divisor, amount, a, b, c, __instance is CameraFilterPack_Glow_Glow_Color);
        return false;
    }

    private static bool UseIds() => Main.Settings.FilterPropertyIds && RenderGuard.Gameplay();

    private static IEnumerable<CodeInstruction> PropertyIds(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator, MethodBase original)
    {
        Fused.Remove(original);
        var code = instructions.ToList();
        if (!signatures.TryGetValue(original.DeclaringType, out var names) ||
            code.Any(i => i.blocks.Count != 0) || !RenderGuard.Exclusive(original)) return code;
        var sites = new List<(int start, int end, FieldInfo id, MethodInfo setter)>();
        var getter = AccessTools.PropertyGetter(original.DeclaringType, "material");
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Ldstr) continue;
            if (i < 2 || code[i - 2].opcode != OpCodes.Ldarg_0 || !code[i - 1].Calls(getter) ||
                sites.Count >= names.Length || code[i].operand is not string name || name != names[sites.Count]) return code;
            var id = AccessTools.Field(typeof(ShaderPropertyIds), name.Substring(1));
            bool vector = name == "_ScreenResolution" || name == "_BlurDirection";
            string setterName = vector ? "SetVector" : "SetFloat";
            Type value = vector ? typeof(Vector4) : typeof(float);
            var literal = AccessTools.DeclaredMethod(typeof(Material), setterName, new[] { typeof(string), value });
            var setter = AccessTools.DeclaredMethod(typeof(Material), setterName, new[] { typeof(int), value });
            if (id == null || id.FieldType != typeof(int) || !id.IsStatic || setter == null || literal == null) return code;
            // Only the original straight-line, single-value producer may sit between the name and setter.
            int end = i + 1;
            while (end < code.Count && !code[end].Calls(literal)) end++;
            if (end >= code.Count || code[end].opcode != OpCodes.Callvirt ||
                !Producer(code, i + 1, end, name, original.DeclaringType)) return code;
            for (int j = i; j <= end; j++)
                if (code[j].labels.Count != 0) return code;
            sites.Add((i, end, id, setter));
            i = end;
        }
        if (sites.Count != names.Length) return code;

        // Keep the original string branch for editor/unsupported scenes. Check eligibility once per invocation.
        var enabled = generator.DeclareLocal(typeof(bool));
        for (int n = sites.Count - 1; n >= 0; n--)
        {
            // Adjacent setters share one branch. Never clone a jump target or an intervening blit.
            int last = n;
            while (n > 0 && sites[n].start == sites[n - 1].end + 3 &&
                code[sites[n].start - 2].labels.Count == 0 && code[sites[n].start - 1].labels.Count == 0) n--;
            int start = sites[n].start, end = sites[last].end;
            var stock = generator.DefineLabel();
            var done = generator.DefineLabel();
            var fast = new List<CodeInstruction> { new(OpCodes.Ldloc, enabled), new(OpCodes.Brfalse, stock) };
            for (int i = start; i <= end; i++) fast.Add(code[i].Clone());
            for (int j = n; j <= last; j++)
            {
                var site = sites[j];
                fast[2 + site.start - start] = new CodeInstruction(OpCodes.Ldsfld, site.id);
                fast[2 + site.end - start].operand = site.setter;
            }
            fast.Add(new CodeInstruction(OpCodes.Br, done));
            code[start].labels.Add(stock);
            code.Insert(end + 1, new CodeInstruction(OpCodes.Nop).WithLabels(done));
            code.InsertRange(start, fast);
        }
        code.Insert(0, new CodeInstruction(OpCodes.Stloc, enabled));
        code.Insert(0, CodeInstruction.Call(typeof(FilterGpuPassModule), nameof(UseIds)));
        if (original.DeclaringType != typeof(CameraFilterPackLegacy_Color_GrayScale) &&
            original.DeclaringType != typeof(CameraFilterPackLegacy_Blur_GaussianBlur)) return code;
        var body = generator.DefineLabel();
        code[0].labels.Add(body);
        code.InsertRange(0, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), new(OpCodes.Ldarga_S, (byte)1), new(OpCodes.Ldarg_2),
            CodeInstruction.Call(typeof(FilterFusion), nameof(FilterFusion.Render)),
            new(OpCodes.Brtrue, body), new(OpCodes.Ret)
        });
        Fused.Add(original);
        return code;
    }

    private static bool Producer(List<CodeInstruction> code, int start, int end, string name, Type type)
    {
        if (name == "_BlurDirection")
            return end - start == 3 && code[start].opcode == OpCodes.Ldc_R4 && code[start + 1].opcode == OpCodes.Ldc_R4 &&
                code[start + 2].opcode == OpCodes.Newobj &&
                Equals(code[start + 2].operand, typeof(Vector4).GetConstructor(new[] { typeof(float), typeof(float) }));
        if (name != "_ScreenResolution")
            return end - start == 2 && code[start].opcode == OpCodes.Ldarg_0 && code[start + 1].opcode == OpCodes.Ldfld &&
                code[start + 1].operand is FieldInfo field && field.DeclaringType == type && field.FieldType == typeof(float) &&
                field.Name == (name == "_Distortion" ? "Size" : name == "_Fade" ? name : name.Substring(1));
        bool screen = type == typeof(CameraFilterPackLegacy_Blur_Blurry);
        bool v2 = screen || type == typeof(CameraFilterPackLegacy_Blur_GaussianBlur);
        int i = start;
        foreach (string dimension in new[] { "width", "height" })
        {
            if (i + 3 >= end || (!screen && code[i++].opcode != OpCodes.Ldarg_1) ||
                !code[i++].Calls(AccessTools.PropertyGetter(screen ? typeof(Screen) : typeof(Texture), dimension)) ||
                (screen && (code[i++].opcode != OpCodes.Ldloc_0 || code[i++].opcode != OpCodes.Div)) ||
                code[i++].opcode != OpCodes.Conv_R4) return false;
        }
        if (v2) return i + 2 == end && code[i].opcode == OpCodes.Newobj &&
            Equals(code[i].operand, typeof(Vector2).GetConstructor(new[] { typeof(float), typeof(float) })) &&
            code[i + 1].Calls(AccessTools.DeclaredMethod(typeof(Vector4), "op_Implicit", new[] { typeof(Vector2) }));
        return i + 3 == end && code[i].opcode == OpCodes.Ldc_R4 && code[i + 1].opcode == OpCodes.Ldc_R4 &&
            code[i + 2].opcode == OpCodes.Newobj && Equals(code[i + 2].operand,
                typeof(Vector4).GetConstructor(new[] { typeof(float), typeof(float), typeof(float), typeof(float) }));
    }
}
