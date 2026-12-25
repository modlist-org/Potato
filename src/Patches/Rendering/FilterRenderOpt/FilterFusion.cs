using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityStandardAssets.ImageEffects;

namespace Potato;

// Draws runs of adjacent pixel-local filters on the main camera in one pass. Only the first filter of a run
// may read other pixels, because its source is a finished image. Each program is used only after its output
// matched the game's own shaders in every channel on this GPU.
internal static class FilterFusion
{
    // Steps 1 to 5 match Step in FilterFuse.glsl. Aberration at offset 0 copies its source and needs no step.
    private const int Sepia = 1, Gray = 2, Contrast = 3, Grain = 4, Gaussian = 5, Aberration = 6;
    // First filters. The program index is the kind minus Tv plus 1.
    private const int Tv = 11, Sharpen = 12, Bloom = 13;
    private const int Plain = 0, Foreign = -1;
    private const int Limit = 8, Programs = 4;

    private static readonly Dictionary<Type, int> supported = new()
    {
        [typeof(CameraFilterPackLegacy_Color_Sepia)] = Sepia, [typeof(CameraFilterPackLegacy_Color_GrayScale)] = Gray,
        [typeof(CameraFilterPackLegacy_Color_Contrast)] = Contrast, [typeof(CameraFilterPackLegacy_Film_Grain)] = Grain,
        [typeof(CameraFilterPackLegacy_Blur_GaussianBlur)] = Gaussian,
        [typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration)] = Aberration,
        [typeof(CameraFilterPackLegacy_TV_80)] = Tv,
        [typeof(CameraFilterPackLegacy_Sharpen_Sharpen)] = Sharpen, [typeof(VideoBloom)] = Bloom
    };
    private static readonly string[] shaderNames =
    {
        null, "Color_Sepia", "Color_GrayScale", "Color_Contrast", "Film_Grain", "Blur_GaussianBlur",
        "Color_Chromatic_Aberration", null, null, null, null, "TV_80", "Sharpen_Sharpen"
    };

    private enum Role : byte { Stock, Draw, Skip, Defer, Finish }

    private struct Slot
    {
        internal MonoBehaviour Effect;
        internal int Kind;
        internal AccessTools.FieldRef<MonoBehaviour, float> Time;
    }

    private struct Pass
    {
        internal int Slot, End;
        internal Role Role;
        // Source and output images. -1 keeps the one that Unity passed.
        internal sbyte From, To;
    }

    private static readonly HashSet<MethodBase> hooked = new();
    private static readonly Dictionary<Type, (int kind, AccessTools.FieldRef<MonoBehaviour, float> time)> types = new();
    private static readonly List<MonoBehaviour> scan = new(64);
    private static readonly Shader[] originals = new Shader[Bloom + 1];
    private static readonly Material[] programs = new Material[Programs];
    private static readonly RenderTexture[] images = new RenderTexture[2];
    private static readonly Vector4[] head = new Vector4[2], steps = new Vector4[Limit];
    private static readonly int headId = Shader.PropertyToID("_Head"), stepsId = Shader.PropertyToID("_Steps"),
        countId = Shader.PropertyToID("_Count"), medium = Shader.PropertyToID("_MediumBloom"), large = Shader.PropertyToID("_LargeBloom");
    private static Slot[] slots = new Slot[64];
    private static Pass[] passes = new Pass[64];
    private static int slotCount, passCount, cursor, frame, components;
    private static GameObject owner;
    private static Camera camera;
    private static RenderTexture deferred;
    private static bool tested;
    internal static bool Ready { get; private set; }

    internal static void Apply(Harmony harmony, IEnumerable<Type> effects)
    {
        hooked.Clear();
        types.Clear();
        // Only joinable filters can be skipped, by the module that rewrites them. GrayScale, GaussianBlur and VideoBloom check
        // inside their rewritten body instead, so the pass counter still sees every call.
        var fuse = new HarmonyMethod(typeof(FilterRenderOptModule), nameof(FilterRenderOptModule.Fuse)) { priority = Priority.First };
        var redirect = new HarmonyMethod(typeof(FilterFusion), nameof(Redirect)) { priority = Priority.First };
        foreach (var type in effects)
        {
            var method = FilterGpuPassModule.Render(type);
            if (method != null && hooked.Add(method) && type != typeof(VideoBloom)) harmony.Patch(method, prefix: supported.ContainsKey(type) ? fuse : redirect);
        }
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCamera), "Start", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(FilterFusion), nameof(Prepare)));
    }

    // Runs while a scene loads, never during play.
    private static void Prepare()
    {
        Forget();
        if (tested) return;
        tested = true;
        try { Load(); }
        catch (Exception ex) { Main.Warn($"Filters stay separate: {ex.Message}"); }
    }

    private static void Load()
    {
        // FilterFusionTest checks these far more strictly than a small self-test would.
        var shaders = GpuPrograms.Load(FilterFuseProgram.Bundle, _ => true,
            "filterfuse0", "filterfuse1", "filterfuse2", "filterfuse3");
        if (shaders == null) return;
        for (int i = 0; i < shaderNames.Length; i++)
            if (shaderNames[i] != null) originals[i] = Shader.Find("CameraFilterPackLegacy/" + shaderNames[i]);
        // No name finds this one. Without the component, the program fails its test and stays unused.
        originals[Bloom] = scrCamera.instance && scrCamera.instance.TryGetComponent(out VideoBloom bloom) && bloom.videoBloomShader ? bloom.videoBloomShader : null;
        for (int i = 0; i < Programs; i++)
            programs[i] = new Material(shaders[i]) { hideFlags = HideFlags.HideAndDontSave };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // The portable programs know two ways to round to 8 bits: 1 is NVIDIA's, 0 the plain one. The GLCore ones ignore this.
        int exact = FilterFusionTest.Run(programs, originals, SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore ? 0 : 1);
        for (int i = 0; i < Programs; i++)
            if ((exact & (1 << i)) == 0)
            {
                UnityEngine.Object.DestroyImmediate(programs[i]);
                programs[i] = null;
            }
        // Program 0 proves the steps that all others share.
        Ready = programs[0];
        if (!Ready) Main.Warn($"Filters stay separate: the self-test failed on {SystemInfo.graphicsDeviceType}.");
        Main.Log($"Filter fusion self-test: {FilterFusionTest.Differing} differing channels of {FilterFusionTest.Compared}, " +
            $"exact programs {Convert.ToString(exact, 2).PadLeft(Programs, '0')}, {clock.ElapsedMilliseconds} ms");
    }

    internal static void Forget()
    {
        owner = null;
        camera = null;
        deferred = null;
        slotCount = passCount = cursor = 0;
        Array.Clear(slots, 0, slots.Length);
        for (int i = 0; i < images.Length; i++) Release(ref images[i]);
    }

    internal static void Shutdown()
    {
        Ready = tested = false;
        Forget();
        for (int i = 0; i < Programs; i++)
        {
            if (programs[i]) UnityEngine.Object.DestroyImmediate(programs[i]);
            programs[i] = null;
        }
    }

    private static void Release(ref RenderTexture image)
    {
        if (image)
        {
            image.Release();
            UnityEngine.Object.Destroy(image);
        }
        image = null;
    }

    private static void Redirect(MonoBehaviour __instance, ref RenderTexture __0, RenderTexture __1) =>
        Render(__instance, ref __0, __1);

    // False when the filter's own pass is not needed.
    internal static bool Render(MonoBehaviour __instance, ref RenderTexture __0, RenderTexture __1)
    {
        if (!Ready) return true;
        while (cursor < passCount && slots[passes[cursor].Slot].Kind == Foreign) cursor++;
        if (cursor >= passCount || !ReferenceEquals(slots[passes[cursor].Slot].Effect, __instance) || frame != Time.frameCount)
            if (!Plan(__instance)) return true;
        int index = cursor++;
        ref var pass = ref passes[index];
        if (pass.From >= 0) __0 = images[pass.From];
        switch (pass.Role)
        {
            case Role.Draw:
                var target = pass.To < 0 ? __1 : Image(pass.To, __0, __1);
                if (!Glows(__instance, __0) || (pass.To < 0 ? !Stores(__0) || !Fits(__0, __1) : !target))
                {
                    Cancel(index);
                    return true;
                }
                Submit(index, __0, target);
                break;
            case Role.Defer:
                if (!Glows(__instance, __0) || !Stores(__1) || !SameSize(__0, __1) || !Fits(__0, null))
                {
                    Cancel(index);
                    return true;
                }
                deferred = __0;
                break;
            case Role.Finish:
                var source = deferred;
                deferred = null;
                // With no other effects, Unity can pass the first source as the last output. A pass must not read the image
                // it draws to, so draw only the first filter, into its own output, and leave this one to the game.
                // A null output is the camera's own target.
                if (ReferenceEquals(source, __1 ? __1 : camera.targetTexture))
                {
                    passes[index - 1].End = index;
                    Submit(index - 1, source, __0);
                    return true;
                }
                Submit(index - 1, source, __1);
                break;
            case Role.Skip: break;
            default: return true;
        }
        ref var slot = ref slots[pass.Slot];
        if (slot.Time != null) slot.Time(__instance) = Next(slot.Time(__instance));
        // Unity expects the output to be bound, even when a later pass replaces it.
        if (pass.Role is Role.Skip or Role.Defer || pass.To >= 0) RenderTexture.active = __1;
        return false;
    }

    private static float Next(float time)
    {
        time += Time.deltaTime;
        return time > 100f ? 0f : time;
    }

    private static bool Stores(RenderTexture image) => image && image.antiAliasing == 1 &&
        image.graphicsFormat is GraphicsFormat.R8G8B8A8_UNorm or GraphicsFormat.B8G8R8A8_UNorm;

    private static bool SameSize(RenderTexture a, RenderTexture b) => a.width == b.width && a.height == b.height;

    // A chain that ends on another size samples between pixels. A null output is the camera's own target.
    private static bool Fits(RenderTexture source, RenderTexture output)
    {
        if (output) return SameSize(source, output);
        if (camera.pixelWidth != source.width || camera.pixelHeight != source.height) return false;
        var target = camera.targetTexture;
        return target ? SameSize(source, target) : Screen.width == source.width && Screen.height == source.height;
    }

    private static RenderTexture Image(int index, RenderTexture source, RenderTexture output)
    {
        if (!Stores(output) || !SameSize(source, output)) return null;
        ref var image = ref images[index];
        if (image && image.IsCreated() && SameSize(image, output) && image.graphicsFormat == output.graphicsFormat)
        {
            // A later effect may have changed the sampling of its source.
            if (image.filterMode != output.filterMode) image.filterMode = output.filterMode;
            if (image.wrapMode != output.wrapMode) image.wrapMode = output.wrapMode;
            return image;
        }
        Release(ref image);
        var desc = output.descriptor;
        desc.depthBufferBits = 0;
        image = new RenderTexture(desc)
        {
            hideFlags = HideFlags.HideAndDontSave, filterMode = output.filterMode, wrapMode = output.wrapMode
        };
        if (image.Create()) return image;
        Release(ref image);
        return null;
    }

    // The run falls back to the original passes, starting with the one at index.
    private static void Cancel(int index)
    {
        int end = passes[index].End;
        if (passes[index].To >= 0) passes[end].From = -1;
        for (int i = index; i < end; i++) passes[i].Role = Role.Stock;
    }

    private static void Submit(int index, RenderTexture source, RenderTexture output)
    {
        int count = 0, program = 0;
        RenderTexture blurred = null, other = null;
        for (int i = index, end = passes[index].End; i < end; i++)
        {
            ref var slot = ref slots[passes[i].Slot];
            // The deferred first pass has already advanced its own time.
            float time = slot.Time == null ? 0 : slot.Time(slot.Effect);
            if (passes[i].Role != Role.Defer) time = Next(time);
            if (slot.Kind >= Tv)
            {
                program = slot.Kind - Tv + 1;
                Head(slot.Effect, time, source);
                if (slot.Effect is VideoBloom bloom)
                {
                    FilterChain.Glow(bloom, source, out blurred, out other);
                    programs[program].SetTexture(medium, blurred);
                    programs[program].SetTexture(large, other);
                }
                continue;
            }
            if (slot.Kind == Aberration) continue;
            var step = new Vector4(slot.Kind, Value(slot.Effect, slot.Kind), time);
            steps[count++] = step;
            if (slot.Kind == Gaussian) steps[count++] = step;
        }
        Draw(programs[program], source, output, count, head, steps);
        if (blurred) RenderTexture.ReleaseTemporary(blurred);
        if (other) RenderTexture.ReleaseTemporary(other);
    }

    private static bool Glows(MonoBehaviour effect, RenderTexture source) => effect is not VideoBloom bloom || FilterChain.Glows(bloom, source);

    internal static void Draw(Material material, Texture source, RenderTexture output, int count,
        Vector4[] first, Vector4[] list)
    {
        material.SetVectorArray(headId, first);
        material.SetVectorArray(stepsId, list);
        material.SetFloat(countId, count);
        Graphics.Blit(source, output, material);
    }

    private static void Head(MonoBehaviour effect, float time, RenderTexture source)
    {
        head[0] = new Vector4(time, 0);
        head[1] = new Vector4(source.width, source.height);
        if (effect is CameraFilterPackLegacy_Sharpen_Sharpen s) head[0] = new Vector4(time, s.Value, s.Value2);
        if (effect is not VideoBloom bloom) return;
        head[0] = FilterChain.Amounts(bloom);
        head[0].z = bloom.BlendMode == VideoBloom.BlendingMode.Screen ? 1 : 0;
        head[1] = FilterChain.Tint(bloom);
    }

    private static float Value(MonoBehaviour effect, int kind) => kind switch
    {
        Sepia => ((CameraFilterPackLegacy_Color_Sepia)effect).Intensity,
        Gray => ((CameraFilterPackLegacy_Color_GrayScale)effect).Intensity,
        Contrast => ((CameraFilterPackLegacy_Color_Contrast)effect).Contrast,
        Grain => ((CameraFilterPackLegacy_Film_Grain)effect).Value,
        Gaussian => ((CameraFilterPackLegacy_Blur_GaussianBlur)effect).Size,
        _ => ((CameraFilterPackLegacy_Color_Chromatic_Aberration)effect).Offset
    };

    private static Shader ShaderOf(MonoBehaviour effect) => effect switch
    {
        CameraFilterPackLegacy_Color_Sepia e => e.SCShader,
        CameraFilterPackLegacy_Color_GrayScale e => e.SCShader,
        CameraFilterPackLegacy_Color_Contrast e => e.SCShader,
        CameraFilterPackLegacy_Film_Grain e => e.SCShader,
        CameraFilterPackLegacy_Blur_GaussianBlur e => e.SCShader,
        CameraFilterPackLegacy_Color_Chromatic_Aberration e => e.SCShader,
        CameraFilterPackLegacy_TV_80 e => e.SCShader,
        CameraFilterPackLegacy_Sharpen_Sharpen e => e.SCShader,
        VideoBloom e => e.videoBloomShader,
        _ => null
    };

    private static bool Local(int index)
    {
        ref var slot = ref slots[passes[index].Slot];
        if (slot.Kind is < Sepia or > Aberration || !ReferenceEquals(ShaderOf(slot.Effect), originals[slot.Kind])) return false;
        float value = Value(slot.Effect, slot.Kind);
        return slot.Kind >= Gaussian ? value == 0 : float.IsFinite(value);
    }

    private static bool First(int index)
    {
        ref var slot = ref slots[passes[index].Slot];
        if (slot.Kind < Tv) return Local(index);
        // Other offsets sample between pixels, where a few of them round differently on NVIDIA.
        if (slot.Effect is CameraFilterPackLegacy_Sharpen_Sharpen { Value2: not (0f or 1f) }) return false;
        return programs[slot.Kind - Tv + 1] is not null && ReferenceEquals(ShaderOf(slot.Effect), originals[slot.Kind]);
    }

    private static int Steps(int index) => slots[passes[index].Slot].Kind switch
    {
        Gaussian => 2,
        >= Sepia and <= Grain => 1,
        _ => 0
    };

    private static bool Refresh(GameObject host)
    {
        owner = host;
        camera = host.GetComponent<Camera>();
        components = host.GetComponentCount();
        host.GetComponents(scan);
        if (slots.Length < scan.Count)
        {
            slots = new Slot[scan.Count];
            passes = new Pass[scan.Count];
        }
        slotCount = 0;
        foreach (var effect in scan)
        {
            if (!effect) continue;
            var type = effect.GetType();
            if (!types.TryGetValue(type, out var info)) types.Add(type, info = Describe(type));
            if (info.kind == int.MinValue) continue;
            slots[slotCount++] = new Slot { Effect = effect, Kind = info.kind, Time = info.time };
        }
        scan.Clear();
        return camera;
    }

    private static (int, AccessTools.FieldRef<MonoBehaviour, float>) Describe(Type type)
    {
        MethodInfo method = null;
        for (var t = type; t != null && t != typeof(MonoBehaviour) && method == null; t = t.BaseType)
            method = FilterGpuPassModule.Render(t);
        if (method == null) return (int.MinValue, null);
        if (!hooked.Contains(method) && !FilterGpuPassModule.Fused.Contains(method) || !RenderGuard.Exclusive(method) || method.IsDefined(typeof(ImageEffectOpaque), true))
            return (Foreign, null);
        return supported.TryGetValue(type, out int kind)
            ? (kind, AccessTools.DeclaredField(type, "TimeX") is { } time ? AccessTools.FieldRefAccess<MonoBehaviour, float>(time) : null) : (Plain, null);
    }

    // Unity runs the enabled effects in component order. This is the first one it called for this image.
    private static bool Plan(MonoBehaviour first)
    {
        passCount = cursor = 0;
        deferred = null;
        var rig = scrCamera.instance;
        if (!rig || !rig.camobj) return false;
        var host = first.gameObject;
        if (host != rig.camobj.gameObject) return false;
        if (!ReferenceEquals(host, owner) || host.GetComponentCount() != components)
        {
            types.Clear();
            if (!Refresh(host)) return false;
        }
        int start = 0;
        while (start < slotCount && !ReferenceEquals(slots[start].Effect, first)) start++;
        if (start == slotCount)
        {
            owner = null;
            return false;
        }
        for (int i = start; i < slotCount; i++)
        {
            if (!slots[i].Effect)
            {
                // Replaced components are found on the next frame.
                owner = null;
                passCount = 0;
                return false;
            }
            if (i == start || slots[i].Effect.isActiveAndEnabled)
                passes[passCount++] = new Pass { Slot = i, From = -1, To = -1 };
        }
        frame = Time.frameCount;
        Group();
        return true;
    }

    private static void Group()
    {
        sbyte next = 0;
        for (int i = 0; i < passCount;)
        {
            if (!First(i))
            {
                i++;
                continue;
            }
            int end = i + 1, count = Steps(i);
            while (end < passCount && Local(end) && count + Steps(end) <= Limit) count += Steps(end++);
            // Only a chain of two can end on the camera's target: Unity may reuse the first source for a third pass.
            bool last = end == passCount && end - i == 2;
            if (!last && end - i > 1 && (end == passCount || slots[passes[end].Slot].Kind == Foreign)) end--;
            if (end - i == 1)
            {
                // Both directions of the blur in one draw.
                if (slots[passes[i].Slot].Kind == Gaussian)
                {
                    passes[i].Role = Role.Draw;
                    passes[i].End = end;
                }
                i++;
                continue;
            }
            for (int j = i; j < end; j++)
            {
                passes[j].Role = j == i ? last ? Role.Defer : Role.Draw : last ? Role.Finish : Role.Skip;
                passes[j].End = end;
            }
            if (!last)
            {
                passes[i].To = next;
                passes[end].From = next;
                next ^= 1;
            }
            i = end;
        }
    }
}
