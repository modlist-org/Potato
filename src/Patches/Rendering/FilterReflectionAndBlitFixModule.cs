using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class CompiledFilterFieldCache
{
    private static readonly Dictionary<string, Type> types = new();
    private static readonly Dictionary<Type, FieldInfo[]> fields = new();
    private sealed class Binding<T>
    {
        internal static readonly Dictionary<FieldInfo, Binding<T>> All = new();
        internal static Binding<T> Last;
        internal readonly FieldInfo Field;
        internal readonly Action<Component, T> Setter;

        internal Binding(FieldInfo field)
        {
            Field = field;
            Setter = Compile<T>(field);
        }
    }

    public static Type Resolve(string name)
    {
        if (name == null) return Type.GetType(name + ", Assembly-CSharp-firstpass");
        if (types.TryGetValue(name, out var type)) { PotatoStats.FilterHits++; return type; }
        type = Type.GetType(name + ", Assembly-CSharp-firstpass");
        if (type != null) types.Add(name, type);
        return type;
    }

    public static FieldInfo[] GetFields(Type type)
    {
        if (fields.TryGetValue(type, out var result)) return result;
        result = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
        // Compile while attaching filters, before the first timed effect fires.
        foreach (var field in result)
        {
            if (field.FieldType == typeof(float)) GetSetter<float>(field);
            else if (field.FieldType == typeof(int)) GetSetter<int>(field);
            else if (field.FieldType == typeof(Color)) GetSetter<Color>(field);
            else if (field.FieldType == typeof(Vector2)) GetSetter<Vector2>(field);
        }
        fields.Add(type, result);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Action<Component, T> GetSetter<T>(FieldInfo field)
    {
        var last = Binding<T>.Last;
        return last != null && ReferenceEquals(last.Field, field) ? last.Setter : Bind<T>(field);
    }

    private static Action<Component, T> Bind<T>(FieldInfo field)
    {
        var all = Binding<T>.All;
        if (all.TryGetValue(field, out var binding)) return (Binding<T>.Last = binding).Setter;
        if (field.FieldType != typeof(T)) return ReflectionSetter<T>(field);
        binding = new Binding<T>(field);
        all.Add(field, binding);
        Binding<T>.Last = binding;
        return binding.Setter;
    }

    private static Action<Component, T> ReflectionSetter<T>(FieldInfo field) =>
        (component, value) => field.SetValue(component, value);

    private static Action<Component, T> Compile<T>(FieldInfo field)
    {
        if (field.IsInitOnly || field.IsStatic ||
            (typeof(T) != typeof(float) && typeof(T) != typeof(int) && typeof(T) != typeof(Color) && typeof(T) != typeof(Vector2)))
            return ReflectionSetter<T>(field);
        try
        {
            var target = Expression.Parameter(typeof(Component));
            var value = Expression.Parameter(typeof(T));
            var member = Expression.Field(Expression.Convert(target, field.DeclaringType), field);
            return Expression.Lambda<Action<Component, T>>(Expression.Assign(member, value), target, value).Compile();
        }
        catch (Exception e) when (e is NotSupportedException || e is MemberAccessException || e is ArgumentException)
        {
            return ReflectionSetter<T>(field);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set<T>(FieldInfo field, Component target, T value) => GetSetter<T>(field)(target, value);
}

public sealed class FilterReflectionAndBlitFixModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.FilterReflectionAndBlitFix);
    public string DisplayName => "Filter bindings and temporary textures";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings settings) => settings.FilterReflectionAndBlitFix;
    private static ConditionalWeakTable<MonoBehaviour, Action<RenderTexture, RenderTexture>> renderers = new();
    public void OnResetCaches() => renderers = new();
    private static int checkedGeneration = -1;
    private static bool exclusive;
    private static readonly Type[] gated = { typeof(CameraFilterPack_Glow_Glow), typeof(CameraFilterPack_Glow_Glow_Color),
        typeof(CameraFilterPack_Blur_Tilt_Shift), typeof(CameraFilterPack_Blur_Tilt_Shift_Hole), typeof(CameraFilterPack_Blur_Tilt_Shift_V) };

    private static readonly Func<VideoBloom, float, float> blurScale = AccessTools.MethodDelegate<Func<VideoBloom, float, float>>(
        AccessTools.DeclaredMethod(typeof(VideoBloom), "videoBlurGetMaxScaleFor"));
    private static readonly Func<CameraFilterPack_Glow_Glow, Material> glowMaterial =
        AccessTools.MethodDelegate<Func<CameraFilterPack_Glow_Glow, Material>>(AccessTools.PropertyGetter(typeof(CameraFilterPack_Glow_Glow), "material"));
    private static readonly Func<CameraFilterPack_Blur_Tilt_Shift, Material> tiltMaterial =
        AccessTools.MethodDelegate<Func<CameraFilterPack_Blur_Tilt_Shift, Material>>(AccessTools.PropertyGetter(typeof(CameraFilterPack_Blur_Tilt_Shift), "material"));

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Patch(string name) => new(typeof(FilterReflectionAndBlitFixModule), name);
        var advanced = typeof(ffxSetFilterAdvancedPlus);
        harmony.Patch(AccessTools.DeclaredMethod(advanced, "Setup"), transpiler: Patch(nameof(Setup)));
        harmony.Patch(AccessTools.DeclaredMethod(advanced, "OnDestroy"), transpiler: Patch(nameof(Teardown)));
        if (ctx.Settings.CacheFilterResets)
            harmony.Patch(AccessTools.DeclaredMethod(advanced, "ResetFilters", new[] { typeof(GameObject), typeof(bool) }),
                transpiler: Patch(nameof(ResetTypes)));
        harmony.Patch(AccessTools.DeclaredMethod(advanced, "StartEffect", new[] { typeof(scrPlanet) }), transpiler: Patch(nameof(Setters)));
        int count = 0;
        foreach (var nested in advanced.GetNestedTypes(BindingFlags.NonPublic))
        foreach (var method in AccessTools.GetDeclaredMethods(nested))
        {
            if (!method.Name.StartsWith("<StartEffect>b__", StringComparison.Ordinal) ||
                method.ReturnType != typeof(void) || method.GetParameters().Length != 1) continue;
            harmony.Patch(method, transpiler: Patch(nameof(Setters)));
            count++;
        }
        if (count != 4) throw new InvalidOperationException("Unexpected advanced filter tween setters");
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "UpdateShader"), transpiler: Patch(nameof(Render)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VideoBloom), "BloomBlit"), prefix: Patch(nameof(Bloom)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CameraFilterPack_Glow_Glow), "OnRenderImage"), prefix: Patch(nameof(Glow)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CameraFilterPack_Blur_Tilt_Shift), "OnRenderImage"), prefix: Patch(nameof(Tilt)));
    }

    public ref struct Membership<T>
    {
        internal ScratchLease<HashSet<T>> lease;
        internal List<T> source;
        internal int version;

        public void Dispose()
        {
            lease.Dispose();
            this = default;
        }
    }

    public static bool ContainsAdded<T>(List<T> items, T target, ref Membership<T> index)
    {
        var version = ListFields<T>.Version;
        if (items.Count < 32 || version == null) return items.Contains(target);
        if (index.source == null)
        {
            index.source = items;
            if (typeof(T) == typeof(GameObject) &&
                !RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(ffxSetFilterAdvancedPlus), "OnDestroy")))
                return items.Contains(target);
            index.version = version(items);
            index.lease = ScratchHashSet<T>.Rent();
            index.lease.Value.UnionWith(items);
        }
        // DestroyImmediate and Kill(true) can re-enter Setup or destroy a second filter.
        return index.lease.Value != null && index.source == items && index.version == version(items)
            ? index.lease.Value.Contains(target) : items.Contains(target);
    }

    private static IEnumerable<CodeInstruction> Teardown(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator generator)
    {
        var code = instructions.ToList();
        if (!LoadingIL.Verified(original, code, 0x32F2EDF1)) return code;
        var state = generator.DeclareLocal(typeof(Membership<GameObject>));
        // Release inside the existing outer enumerator finally, including on exceptions.
        code.InsertRange(89, new[] { new CodeInstruction(OpCodes.Ldloca, state),
            CodeInstruction.Call(typeof(Membership<GameObject>), nameof(Membership<GameObject>.Dispose)) });
        var contains = AccessTools.DeclaredMethod(typeof(FilterReflectionAndBlitFixModule), nameof(ContainsAdded))
            .MakeGenericMethod(typeof(GameObject));
        GameplayIL.Replace(code, 15, 16, new(OpCodes.Ldloca, state), new(OpCodes.Call, contains));
        return code;
    }

    private static bool Ensure<T>(Dictionary<GameObject, T> map, GameObject key) where T : new()
    {
        if (map.ContainsKey(key)) return false;
        map.Add(key, new T());
        return true;
    }

    private static bool ResolveType(List<CodeInstruction> code)
    {
        var lookup = AccessTools.DeclaredMethod(typeof(Type), "GetType", new[] { typeof(string) });
        var concat = AccessTools.DeclaredMethod(typeof(string), "Concat", new[] { typeof(string), typeof(string) });
        int i = code.FindIndex(c => c.Calls(lookup));
        if (i < 2 || i != code.FindLastIndex(c => c.Calls(lookup)) ||
            !code[i - 1].Calls(concat) || code[i - 2].opcode != OpCodes.Ldstr ||
            code[i - 2].operand as string != ", Assembly-CSharp-firstpass" ||
            code.GetRange(i - 2, 3).Any(c => c.blocks.Count != 0 || c.labels.Count != 0)) return false;
        code[i - 2].opcode = code[i - 1].opcode = OpCodes.Nop;
        code[i - 2].operand = code[i - 1].operand = null;
        code[i].operand = AccessTools.Method(typeof(CompiledFilterFieldCache), nameof(CompiledFilterFieldCache.Resolve));
        return true;
    }

    private static IEnumerable<CodeInstruction> ResetTypes(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (!ResolveType(code)) Main.Warn("ResetFilters: unexpected type lookup, using original IL");
        return code;
    }

    private static IEnumerable<CodeInstruction> Setup(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int found = ResolveType(code) ? 1 : 0;
        for (int i = 2; i < code.Count; i++)
        {
            if (code[i].operand is not MethodInfo method) continue;
            if (method.DeclaringType == typeof(Type) && method.Name == "GetFields" && code[i - 1].LoadsConstant(20))
            {
                code[i - 1].opcode = OpCodes.Nop;
                code[i - 1].operand = null;
                code[i].opcode = OpCodes.Call;
                code[i].operand = AccessTools.Method(typeof(CompiledFilterFieldCache), nameof(CompiledFilterFieldCache.GetFields));
                found++;
            }
            if (method.Name == "TryAdd" && code[i - 1].opcode == OpCodes.Newobj &&
                code[i - 1].operand is ConstructorInfo ctor && method.DeclaringType == typeof(Dictionary<,>).MakeGenericType(typeof(GameObject), ctor.DeclaringType))
            {
                code[i - 1].opcode = OpCodes.Nop;
                code[i - 1].operand = null;
                code[i].opcode = OpCodes.Call;
                code[i].operand = AccessTools.Method(typeof(FilterReflectionAndBlitFixModule), nameof(Ensure)).MakeGenericMethod(ctor.DeclaringType);
                found++;
            }
        }
        if (found != 8) throw new InvalidOperationException("Unexpected filter setup IL");
        return code;
    }

    private static IEnumerable<CodeInstruction> Setters(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int found = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (code[i - 1].opcode != OpCodes.Box || code[i].operand is not MethodInfo method ||
                method.DeclaringType != typeof(FieldInfo) || method.Name != "SetValue" || method.GetParameters().Length != 2) continue;
            code[i].opcode = OpCodes.Call;
            code[i].operand = AccessTools.Method(typeof(CompiledFilterFieldCache), nameof(CompiledFilterFieldCache.Set))
                .MakeGenericMethod((Type)code[i - 1].operand);
            code[i - 1].opcode = OpCodes.Nop;
            code[i - 1].operand = null;
            found++;
        }
        if (found != 1 && found != 8) throw new InvalidOperationException("Unexpected filter assignment IL");
        return code;
    }

    private static IEnumerable<CodeInstruction> Render(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.opcode == OpCodes.Newarr && c.operand as Type == typeof(object));
        if (i < 1 || i + 11 >= code.Count || !code[i - 1].LoadsConstant(2) ||
            code[i + 1].opcode != OpCodes.Dup || !code[i + 2].LoadsConstant(0) || code[i + 4].opcode != OpCodes.Stelem_Ref ||
            code[i + 5].opcode != OpCodes.Dup || !code[i + 6].LoadsConstant(1) || code[i + 9].opcode != OpCodes.Stelem_Ref ||
            code[i + 10].operand is not MethodInfo { Name: "Invoke" } || code[i + 11].opcode != OpCodes.Pop)
            throw new InvalidOperationException("Unexpected decoration filter invocation IL");
        // Leave the original method, component, source and destination loads on the stack.
        foreach (int offset in new[] { -1, 0, 1, 2, 4, 5, 6, 9, 11 })
        {
            code[i + offset].opcode = OpCodes.Nop;
            code[i + offset].operand = null;
        }
        code[i + 10].opcode = OpCodes.Call;
        code[i + 10].operand = AccessTools.Method(typeof(FilterReflectionAndBlitFixModule), nameof(Invoke));
        return code;
    }

    internal static void Invoke(MethodInfo method, MonoBehaviour target, RenderTexture source, RenderTexture destination)
    {
        if (ADOBase.isScnGame && !ADOBase.isLevelEditor)
        {
            if (!renderers.TryGetValue(target, out var render))
            {
                render = Delegate.CreateDelegate(typeof(Action<RenderTexture, RenderTexture>), target, method, false)
                    as Action<RenderTexture, RenderTexture>;
                if (render != null) renderers.Add(target, render);
            }
            if (render != null)
            {
                render(source, destination);
                return;
            }
        }
        method.Invoke(target, new object[] { source, destination });
    }

    private static bool Glow(CameraFilterPack_Glow_Glow __instance, RenderTexture sourceTexture, RenderTexture destTexture, ref float ___TimeX)
    {
        CustomFpsRenderModule.Effect(__instance);
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor || __instance.SCShader == null) return true;
        Blit(__instance, sourceTexture, destTexture, glowMaterial(__instance), ref ___TimeX, Mathf.Max(1, __instance.FastFilter),
            __instance.Amount, __instance.Threshold, __instance.Intensity, __instance.Precision, true);
        return false;
    }

    private static bool Tilt(CameraFilterPack_Blur_Tilt_Shift __instance, RenderTexture sourceTexture, RenderTexture destTexture, ref float ___TimeX)
    {
        CustomFpsRenderModule.Effect(__instance);
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor || __instance.SCShader == null) return true;
        Blit(__instance, sourceTexture, destTexture, tiltMaterial(__instance), ref ___TimeX, __instance.FastFilter,
            __instance.Amount, __instance.Smooth, __instance.Size, __instance.Position, false);
        return false;
    }

    // FilterRenderOptModule owns the scrub hook that invalidates cached values. A
    // foreign patch on any effect may write the material behind the cache.
    private static bool Gated()
    {
        if (!FilterRenderOptModule.Installed) return false;
        if (checkedGeneration != FilterRenderOptModule.generation)
        {
            checkedGeneration = FilterRenderOptModule.generation;
            exclusive = true;
            foreach (var type in gated) exclusive &= RenderGuard.Exclusive(FilterGpuPassModule.Render(type));
        }
        return exclusive;
    }

    internal static void Upload(MonoBehaviour effect, Material material, FilterRenderOptModule.Uniforms state,
        float time, int divisor, float amount, float a, float b, float c)
    {
        material.SetFloat(ShaderPropertyIds.TimeX, time);
        FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Amount, amount, state, 0);
        FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Value1, a, state, 1);
        FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Value2, b, state, 2);
        FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Value3, c, state, 3);
        if (effect is CameraFilterPack_Glow_Glow_Color color)
            FilterRenderOptModule.SetColor(material, ShaderPropertyIds.GlowColor, color.GlowColor, state, 4);
        if (effect is CameraFilterPack_Blur_Tilt_Shift_Hole hole)
            FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Value4, hole.PositionY, state, 5);
        else if (effect is not CameraFilterPack_Blur_Tilt_Shift_V)
            FilterRenderOptModule.SetVector(material, ShaderPropertyIds.ScreenResolution,
                new Vector2(Math.Max(1, Screen.width / divisor), Math.Max(1, Screen.height / divisor)), state, 6);
    }

    internal static void Blit(MonoBehaviour effect, RenderTexture source, RenderTexture dest, Material material,
        ref float time, int divisor, float amount, float a, float b, float c, bool glow)
    {
        divisor = Math.Max(1, divisor);
        time += Time.deltaTime;
        if (time > 100f) time = 0f;
        var state = Gated() ? FilterRenderOptModule.Begin(material, effect, source) : null;
        Upload(effect, material, state, time, divisor, amount, a, b, c);
        if (divisor == 1 && source != dest)
        {
            Graphics.Blit(source, dest, material, 0);
            return;
        }
        int width = Math.Max(1, source.width / divisor), height = Math.Max(1, source.height / divisor);
        if (divisor > 1) FilterGpuPassModule.ScaleIntermediates(effect, ref width, ref height);
        var active = RenderTexture.active;
        RenderTexture copy = null, first = null;
        RenderTexture second = null;
        try
        {
            if (source == dest)
            {
                copy = RenderTexture.GetTemporary(source.descriptor);
                copy.filterMode = source.filterMode;
                copy.wrapMode = source.wrapMode;
                Graphics.Blit(source, copy);
                source = copy;
            }
            if (divisor == 1)
            {
                Graphics.Blit(source, dest, material, 0);
                return;
            }
            first = RenderTexture.GetTemporary(width, height, 0);
            second = RenderTexture.GetTemporary(width, height, 0);
            first.filterMode = FilterMode.Trilinear;
            second.filterMode = FilterMode.Bilinear;
            first.wrapMode = second.wrapMode = TextureWrapMode.Clamp;
            Graphics.Blit(source, first, material, glow ? 3 : 2);
            Graphics.Blit(first, second, material, glow ? 2 : 0);
            if (glow) Graphics.Blit(second, first, material, 0);
            FilterRenderOptModule.SetFloat(material, ShaderPropertyIds.Amount, amount * 2f, state, 0);
            var input = glow ? first : second;
            var scratch = glow ? second : first;
            Graphics.Blit(input, scratch, material, 2);
            Graphics.Blit(scratch, input, material, 0);
            material.SetTexture(ShaderPropertyIds.MainTex2, input);
            Graphics.Blit(source, dest, material, 1);
        }
        catch
        {
            RenderTexture.active = active;
            throw;
        }
        finally
        {
            if (RenderTexture.active && (RenderTexture.active == copy || RenderTexture.active == first ||
                RenderTexture.active == second)) RenderTexture.active = active;
            material.SetTexture(ShaderPropertyIds.MainTex2, null);
            if (copy != null) RenderTexture.ReleaseTemporary(copy);
            if (first != null) RenderTexture.ReleaseTemporary(first);
            if (second != null) RenderTexture.ReleaseTemporary(second);
        }
    }

    private static bool Bloom(VideoBloom __instance, RenderTexture source, RenderTexture blur1, RenderTexture blur2,
        float radius1, float radius2, Material ___videoBloomMaterial)
    {
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor || radius1 == 0f) return true;
        float small = blurScale(__instance, radius1), large = blurScale(__instance, radius2);
        if (FilterRtPool.TryBloom(__instance, source, blur1, blur2, small, large, ___videoBloomMaterial)) return false;
        float sign = (int)small != 0 ? 1f : -1f, scale = 1f;
        int iteration = 0;
        var material = ___videoBloomMaterial;
        var current = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGBHalf);
        RenderTexture next = null;
        try
        {
            current.filterMode = FilterMode.Bilinear;
            current.wrapMode = TextureWrapMode.Clamp;
            Graphics.Blit(source, current);
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1 && blur2 == null) break;
                float radius = pass == 0 ? small : large;
                for (; iteration < (int)radius; iteration++)
                {
                    sign = iteration % 2 == 0 ? 1f : -1f;
                    material.SetVector(ShaderPropertyIds.Param0, Kernel(sign, scale));
                    next = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGBHalf);
                    next.filterMode = FilterMode.Bilinear;
                    next.wrapMode = TextureWrapMode.Clamp;
                    material.SetTexture(ShaderPropertyIds.MainTex, current);
                    Graphics.Blit(current, next, material, 0);
                    RenderTexture.ReleaseTemporary(current);
                    current = next;
                    next = null;
                    scale *= 1.4142135f;
                }
                material.SetVector(ShaderPropertyIds.Param0, Kernel(-sign, scale));
                material.SetFloat(ShaderPropertyIds.Param2, radius - (int)radius);
                material.SetTexture(ShaderPropertyIds.MainTex, current);
                Graphics.Blit(current, pass == 0 ? blur1 : blur2, material, 1);
            }
        }
        finally
        {
            material.SetTexture(ShaderPropertyIds.MainTex, null);
            if (next != null) RenderTexture.ReleaseTemporary(next);
            RenderTexture.ReleaseTemporary(current);
        }
        return false;
    }

    private static Vector4 Kernel(float sign, float scale) =>
        new(sign * scale * 1.3333334f, scale * (1f / 3f), sign * scale * (1f / 3f), -scale * 1.3333334f);
}
