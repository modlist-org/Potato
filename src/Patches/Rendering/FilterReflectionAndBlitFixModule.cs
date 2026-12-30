using System;
using System.Collections;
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
        if (types.TryGetValue(name, out var type)) return type;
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
    public bool IsEnabled(PotatoSettings settings) => settings.FilterReflectionAndBlitFix;
    public void OnResetCaches() { }
    private static int checkedGeneration = -1;
    private static bool exclusive;
    private static readonly Type[] gated = { typeof(CameraFilterPack_Glow_Glow), typeof(CameraFilterPack_Glow_Glow_Color),
        typeof(CameraFilterPack_Blur_Tilt_Shift), typeof(CameraFilterPack_Blur_Tilt_Shift_Hole), typeof(CameraFilterPack_Blur_Tilt_Shift_V) };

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
        harmony.Patch(AccessTools.DeclaredMethod(advanced, "ResetVariables"), postfix: Patch(nameof(PruneAdvancedFilterCaches)));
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
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VideoBloom), "BloomBlit"), prefix: Patch(nameof(Bloom)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CameraFilterPack_Glow_Glow), "OnRenderImage"), prefix: Patch(nameof(Glow)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CameraFilterPack_Blur_Tilt_Shift), "OnRenderImage"), prefix: Patch(nameof(Tilt)));
        foreach (var focus in new[] { typeof(CameraFilterPack_Blur_Focus), typeof(CameraFilterPackLegacy_Blur_Focus) })
            harmony.Patch(AccessTools.DeclaredMethod(focus, "OnRenderImage"), transpiler: Patch(nameof(Focus)));
    }

    private static readonly FieldInfo planeToCameraField = AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "planeToCamera");
    private static readonly FieldInfo[] advancedObjectMaps =
    {
        AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "usedFilters"),
        AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "modifiedFilters"),
        AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "filterOriginalValues"),
        AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "filterFieldTweens"),
        AccessTools.DeclaredField(typeof(ffxSetFilterAdvancedPlus), "initializedFilters")
    };

    // ResetVariables only clears addedFilters, leaving destroyed scene cameras/decorations in the other 6 static dictionaries.
    private static void PruneAdvancedFilterCaches()
    {
        foreach (var field in advancedObjectMaps)
            if (field?.GetValue(null) is IDictionary map && map.Count != 0)
            {
                List<object> dead = null;
                foreach (var key in map.Keys)
                    if (key is UnityEngine.Object obj && !obj) (dead ??= new()).Add(key);
                if (dead == null) continue;
                foreach (var key in dead) map.Remove(key);
            }
        if (planeToCameraField?.GetValue(null) is IDictionary planes && planes.Count != 0)
        {
            List<object> dead = null;
            foreach (DictionaryEntry entry in planes)
                if (entry.Value is UnityEngine.Object obj && !obj) (dead ??= new()).Add(entry.Key);
            if (dead == null) return;
            foreach (var key in dead) planes.Remove(key);
        }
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

    private static float seenSize, steadySize;

    // The focus shaders add samples in steps of 0.2 until they reach the size, which the game rounds to such a step.
    // A driver may hold a second compiled form that multiplies instead of adding and counts one sample more or less:
    // the picture then jumps between two brightnesses (4/3 at size 0.6). Move the size off the step, within 0.003 %.
    internal static float SteadySize(float size)
    {
        if (size == seenSize || !(size > 0f && size < 100f)) return size == seenSize ? steadySize : size;
        float sum = 0f, last = 0f;
        int samples = 0;
        for (; !(sum >= size); samples++)
        {
            last = sum;
            sum = (float)(sum + 0.2f);
        }
        float margin = size * 1e-5f;
        float high = Math.Min(sum, (float)(samples * (double)0.2f)) - margin;
        float low = Math.Max(last, (float)((samples - 1) * (double)0.2f)) + margin;
        seenSize = size;
        return steadySize = size > high ? high : size < low ? low : size;
    }

    private static IEnumerable<CodeInstruction> Focus(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var round = AccessTools.DeclaredMethod(typeof(Mathf), nameof(Mathf.Round));
        int i = code.FindIndex(c => c.Calls(round));
        if (i < 0 || i != code.FindLastIndex(c => c.Calls(round)) || i + 2 >= code.Count ||
            !code[i + 1].LoadsConstant((double)0.2f) || code[i + 2].opcode != OpCodes.Mul)
        {
            Main.Warn("Focus filter: unexpected size, using original IL");
            return code;
        }
        code.Insert(i + 3, CodeInstruction.Call(typeof(FilterReflectionAndBlitFixModule), nameof(SteadySize)));
        return code;
    }

    private static bool Glow(CameraFilterPack_Glow_Glow __instance, ref RenderTexture sourceTexture, ref RenderTexture destTexture, ref float ___TimeX)
    {
        if (FilterRenderOptModule.Installed) FilterFusion.Redirect(__instance, ref sourceTexture, ref destTexture);
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor || __instance.SCShader == null) return true;
        Blit(__instance, sourceTexture, destTexture, glowMaterial(__instance), ref ___TimeX, Mathf.Max(1, __instance.FastFilter),
            __instance.Amount, __instance.Threshold, __instance.Intensity, __instance.Precision, true);
        return false;
    }

    private static bool Tilt(CameraFilterPack_Blur_Tilt_Shift __instance, ref RenderTexture sourceTexture, ref RenderTexture destTexture, ref float ___TimeX)
    {
        if (FilterRenderOptModule.Installed) FilterFusion.Redirect(__instance, ref sourceTexture, ref destTexture);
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

    private static bool Bloom(VideoBloom __instance, RenderTexture source, RenderTexture blur1, RenderTexture blur2, float radius1, float radius2)
    {
        if (!ADOBase.isScnGame || ADOBase.isLevelEditor || radius1 == 0f) return true;
        FilterChain.BlurCopy(__instance, source, blur1, blur2, radius1, radius2);
        return false;
    }
}
