using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityStandardAssets.ImageEffects;

namespace Potato;

// Runs the main camera's filters with fewer passes while EngineLoop is active. Only passes that cannot change a pixel
// are dropped: copies between images of one size, filters at a neutral value, and a depth pass that nothing reads.
// No shader is added, so every graphics API takes the same path. FilterFusion joins the last bloom pass with the next filters.
internal static class FilterChain
{
    private static readonly int invViewProj = Shader.PropertyToID("_InvViewProj"), prevViewProj = Shader.PropertyToID("_PrevViewProj"),
        toPrev = Shader.PropertyToID("_ToPrevViewProjCombined"), maxVelocityId = Shader.PropertyToID("_MaxVelocity"),
        maxRadius = Shader.PropertyToID("_MaxRadiusOrKInPaper"), minVelocityId = Shader.PropertyToID("_MinVelocity"),
        velocityScaleId = Shader.PropertyToID("_VelocityScale"), jitterId = Shader.PropertyToID("_Jitter"),
        noise = Shader.PropertyToID("_NoiseTex"), velocity = Shader.PropertyToID("_VelTex"),
        neighbours = Shader.PropertyToID("_NeighbourMaxTex"), tiles = Shader.PropertyToID("_TileTexDebug"),
        softZ = Shader.PropertyToID("_SoftZDistance"),
        medium = Shader.PropertyToID("_MediumBloom"), large = Shader.PropertyToID("_LargeBloom"), param1 = Shader.PropertyToID("_Param1");

    private static readonly AccessTools.FieldRef<CameraMotionBlur, Material> motionMaterial =
        AccessTools.FieldRefAccess<CameraMotionBlur, Material>("motionBlurMaterial");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, Camera> motionCamera =
        AccessTools.FieldRefAccess<CameraMotionBlur, Camera>("_camera");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, Matrix4x4> previous =
        AccessTools.FieldRefAccess<CameraMotionBlur, Matrix4x4>("prevViewProjMat"), current =
        AccessTools.FieldRefAccess<CameraMotionBlur, Matrix4x4>("currentViewProjMat");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, int> lastFrame =
        AccessTools.FieldRefAccess<CameraMotionBlur, int>("prevFrameCount");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, bool> wasActive =
        AccessTools.FieldRefAccess<CameraMotionBlur, bool>("wasActive");
    private static readonly Action<CameraMotionBlur> project = Call<CameraMotionBlur>("CalculateViewProjection"),
        remember = Call<CameraMotionBlur>("Remember");
    private static readonly AccessTools.FieldRef<VideoBloom, Material> bloomMaterial =
        AccessTools.FieldRefAccess<VideoBloom, Material>("videoBloomMaterial");
    private static readonly Func<VideoBloom, float, float> blurScale = (Func<VideoBloom, float, float>)Delegate.CreateDelegate(
        typeof(Func<VideoBloom, float, float>), AccessTools.DeclaredMethod(typeof(VideoBloom), "videoBlurGetMaxScaleFor"));
    private static readonly AccessTools.FieldRef<CameraFilterPackLegacy_Light_Water2, float> waterTime =
        AccessTools.FieldRefAccess<CameraFilterPackLegacy_Light_Water2, float>("TimeX");
    private static readonly AccessTools.FieldRef<CameraFilterPackLegacy_Color_Chromatic_Aberration, float> aberrationTime =
        AccessTools.FieldRefAccess<CameraFilterPackLegacy_Color_Chromatic_Aberration, float>("TimeX");

    private static Shader waterShader, aberrationShader;
    private static bool motion, bloom, water, aberration;
    private static Camera shallow, main;
    private static bool noDepth, shallowable;
    private static int components;
    private static GraphicsFormat pair, hdr;
    private static readonly List<MonoBehaviour> readers = new();

    private static Action<T> Call<T>(string name) =>
        (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), AccessTools.DeclaredMethod(typeof(T), name, Type.EmptyTypes));

    private static readonly Dictionary<Type, string> guards = new()
    {
        [typeof(CameraMotionBlur)] = nameof(Motion), [typeof(VideoBloom)] = nameof(Bloom),
        [typeof(CameraFilterPackLegacy_Light_Water2)] = nameof(Water),
        [typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration)] = nameof(Aberration)
    };

    internal static void Apply(Harmony harmony)
    {
        // FilterRenderOptModule already rewrites the other two and adds their guard itself.
        static HarmonyMethod Hook(string name) => new(typeof(FilterChain), name);
        harmony.Patch(FilterGpuPassModule.Render(typeof(CameraMotionBlur)), transpiler: Hook(nameof(PooledGuard)));
        harmony.Patch(FilterGpuPassModule.Render(typeof(VideoBloom)), transpiler: Hook(nameof(Guard)));
    }

    // One transpiler for both changes, so their order is fixed.
    private static IEnumerable<CodeInstruction> PooledGuard(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator) =>
        Guard(FilterRtPool.Motion(instructions), original, generator);

    // Asks inside the body, not in a prefix, so every other hook still sees each call. FilterFusion's prefix has already
    // replaced the source image by then.
    internal static IEnumerable<CodeInstruction> Guard(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!guards.TryGetValue(original.DeclaringType, out var ask)) return code;
        var stock = generator.DefineLabel();
        code[0].labels.Add(stock);
        code.InsertRange(0, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), original.DeclaringType == typeof(VideoBloom) ? new(OpCodes.Ldarga_S, (byte)1) : new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2),
            CodeInstruction.Call(typeof(FilterChain), ask),
            new(OpCodes.Brtrue, stock), new(OpCodes.Ret)
        });
        return code;
    }

    // Once for each Play, before the first beat.
    internal static void Prepare()
    {
        End();
        static bool Own(Type type) => RenderGuard.Exclusive(FilterGpuPassModule.Render(type));
        bool on = FilterRenderOptModule.Installed;
        motion = on && Own(typeof(CameraMotionBlur));
        bloom = on && Own(typeof(VideoBloom)) && RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(VideoBloom), "BloomBlit"));
        water = on && Own(typeof(CameraFilterPackLegacy_Light_Water2));
        aberration = on && Own(typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration));
        pair = GraphicsFormatUtility.GetGraphicsFormat(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf)
            ? RenderTextureFormat.RGHalf : RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Default);
        hdr = GraphicsFormatUtility.GetGraphicsFormat(RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Default);
        waterShader = Shader.Find("CameraFilterPackLegacy/Light_Water2");
        aberrationShader = Shader.Find("CameraFilterPackLegacy/Color_Chromatic_Aberration");
        main = scrCamera.instance ? scrCamera.instance.camobj : null;
        shallowable = on && main && !QualitySettings.softParticles;
        readers.Clear();
        if (!shallowable) return;
        components = main.gameObject.GetComponentCount();
        // The legacy filters never read depth.
        foreach (var script in main.GetComponents<MonoBehaviour>())
        {
            if (!script || script is scrCamera or VideoBloom or ScreenTile or ScreenScroll ||
                script.GetType().Name.StartsWith("CameraFilterPackLegacy_", StringComparison.Ordinal)) continue;
            readers.Add(script);
        }
    }

    // The motion blur turns the depth texture on and never off again. Skip that pass while nothing reads it.
    // Keep it for the blur itself: a constant texture in its place samples slower than the pass costs.
    internal static void Begin()
    {
        if (!shallowable || !main || main.depthTextureMode != DepthTextureMode.Depth ||
            main.gameObject.GetComponentCount() != components) return;
        foreach (var script in readers)
            if (script && script.enabled) return;
        main.depthTextureMode = DepthTextureMode.None;
        shallow = main;
        noDepth = true;
    }

    internal static void End()
    {
        if (!noDepth) return;
        noDepth = false;
        if (shallow) shallow.depthTextureMode |= DepthTextureMode.Depth;
        shallow = null;
    }

    private static bool Motion(CameraMotionBlur fx, RenderTexture source, RenderTexture output)
    {
        if (!EngineLoop.Active || !motion || !source || !motionCamera(fx)) return true;
        var material = motionMaterial(fx);
        if (fx.filterType != CameraMotionBlur.MotionBlurFilter.Reconstruction || fx.preview || fx.showVelocity ||
            fx.excludeLayers.value != 0 || !material || !ReferenceEquals(material.shader, fx.shader)) return true;

        int down = fx.velocityDownsample, width = Divide(source.width, down), height = Divide(source.height, down);
        fx.maxVelocity = Mathf.Min(Mathf.Max(2f, fx.maxVelocity), 10f);
        int columns = Divide(width, (int)fx.maxVelocity), rows = Divide(height, (int)fx.maxVelocity);
        float radius = width / columns;
        RenderTexture speed = Rent(width, height, pair), tile = Rent(columns, rows, pair), near = Rent(columns, rows, pair);
        if (fx.noiseTexture && fx.noiseTexture.filterMode != FilterMode.Point) fx.noiseTexture.filterMode = FilterMode.Point;
        if (source.wrapMode != TextureWrapMode.Clamp) source.wrapMode = TextureWrapMode.Clamp;

        project(fx);
        bool active = fx.gameObject.activeInHierarchy;
        if (active && !wasActive(fx)) remember(fx);
        wasActive(fx) = active;
        var inverse = Matrix4x4.Inverse(current(fx));
        ref var before = ref previous(fx);
        material.SetMatrix(invViewProj, inverse);
        material.SetMatrix(prevViewProj, before);
        material.SetMatrix(toPrev, before * inverse);
        material.SetFloat(maxVelocityId, radius);
        material.SetFloat(maxRadius, radius);
        material.SetFloat(minVelocityId, fx.minVelocity);
        material.SetFloat(velocityScaleId, fx.velocityScale);
        material.SetFloat(jitterId, fx.jitter);
        material.SetFloat(softZ, Mathf.Max(0.00025f, fx.softZDistance));
        material.SetTexture(noise, fx.noiseTexture);
        material.SetTexture(velocity, speed);
        material.SetTexture(neighbours, near);
        material.SetTexture(tiles, tile);
        Graphics.Blit(source, speed, material, 0);
        if (Time.frameCount != lastFrame(fx))
        {
            lastFrame(fx) = Time.frameCount;
            remember(fx);
        }
        if (source.filterMode != FilterMode.Bilinear) source.filterMode = FilterMode.Bilinear;
        Graphics.Blit(speed, tile, material, 2);
        Graphics.Blit(tile, near, material, 3);
        Graphics.Blit(source, output, material, 4);
        RenderTexture.ReleaseTemporary(speed);
        RenderTexture.ReleaseTemporary(tile);
        RenderTexture.ReleaseTemporary(near);
        return false;
    }

    private static int Divide(int x, int by) => (x + by - 1) / by;

    private static RenderTexture Rent(int width, int height, GraphicsFormat format, FilterMode filter = FilterMode.Point)
    {
        var image = RenderTexture.GetTemporary(width, height, 0, format);
        if (image.filterMode != filter) image.filterMode = filter;
        if (image.wrapMode != TextureWrapMode.Clamp) image.wrapMode = TextureWrapMode.Clamp;
        return image;
    }

    // Joins the last pass with the next filters where it can.
    private static bool Bloom(VideoBloom fx, ref RenderTexture source, RenderTexture output)
    {
        if (!FilterFusion.Render(fx, ref source, output)) return false;
        if (!Glows(fx, source)) return true;
        Glow(fx, source, out var blurred, out var other);
        var material = bloomMaterial(fx);
        material.SetTexture(ShaderPropertyIds.MainTex, source);
        material.SetTexture(medium, blurred);
        material.SetTexture(large, other);
        material.SetVector(ShaderPropertyIds.Param0, Amounts(fx));
        material.SetVector(param1, Tint(fx));
        Graphics.Blit(source, output, material, fx.BlendMode == VideoBloom.BlendingMode.Screen ? 4 : 3);
        RenderTexture.ReleaseTemporary(blurred);
        if (other) RenderTexture.ReleaseTemporary(other);
        return false;
    }

    internal static Vector4 Amounts(VideoBloom fx) => new(0.5f * fx.MasterAmount * fx.MediumAmount, 0.5f * fx.MasterAmount * fx.LargeAmount);

    internal static Vector4 Tint(VideoBloom fx) => new(fx.Tint.r, fx.Tint.g, fx.Tint.b, 1f);

    // False when the stock method must run.
    internal static bool Glows(VideoBloom fx, RenderTexture source)
    {
        if (!EngineLoop.Active || !bloom || !source || fx.MediumAmount == 0f && fx.LargeAmount == 0f || fx.MasterAmount == 0f) return false;
        float scale = 198f / source.height;
        return bloomMaterial(fx) && scale <= 0.99f && fx.KernelSize * fx.MediumKernelScale * scale != 0f &&
            (int)(scale * source.width) != 0 && (int)(scale * source.height) != 0;
    }

    // The stock passes up to the last one, without the copy of the bright parts before the blur. The caller releases both images.
    internal static void Glow(VideoBloom fx, RenderTexture source, out RenderTexture blurred, out RenderTexture other)
    {
        var material = bloomMaterial(fx);
        float scale = 198f / source.height;
        int width = (int)(scale * source.width), height = (int)(scale * source.height);
        float small = fx.KernelSize * fx.MediumKernelScale * scale, wide = fx.KernelSize * fx.LargeKernelScale * scale;

        static RenderTexture Get(int w, int h) => Rent(w, h, hdr, FilterMode.Bilinear);
        var shrunk = Get(2 * width, 2 * height);
        Graphics.Blit(source, shrunk);
        var image = Get(width, height);
        blurred = Get(width, height);
        other = fx.LargeAmount != 0f ? Get(width, height) : null;
        material.SetFloat(ShaderPropertyIds.Param2, fx.Threshold);
        Graphics.Blit(shrunk, image, material, 2);
        RenderTexture.ReleaseTemporary(shrunk);

        float reach = blurScale(fx, small), step = 1f, sign = (int)reach != 0 ? 1f : -1f;
        int i = 0;
        for (int pass = 0; pass < (other ? 2 : 1); pass++)
        {
            if (pass == 1) reach = blurScale(fx, wide >= small ? wide : small);
            for (; i < (int)reach; i++)
            {
                sign = i % 2 == 0 ? 1f : -1f;
                material.SetVector(ShaderPropertyIds.Param0, Kernel(sign, step));
                material.SetTexture(ShaderPropertyIds.MainTex, image);
                var next = Get(width, height);
                Graphics.Blit(image, next, material, 0);
                RenderTexture.ReleaseTemporary(image);
                image = next;
                step *= 1.4142135f;
            }
            material.SetVector(ShaderPropertyIds.Param0, Kernel(-sign, step));
            material.SetFloat(ShaderPropertyIds.Param2, reach - (int)reach);
            material.SetTexture(ShaderPropertyIds.MainTex, image);
            Graphics.Blit(image, pass == 0 ? blurred : other, material, 1);
        }
        RenderTexture.ReleaseTemporary(image);
    }

    private static Vector4 Kernel(float sign, float scale) =>
        new(sign * scale * 1.3333334f, scale * (1f / 3f), sign * scale * (1f / 3f), -scale * 1.3333334f);

    // Without intensity the waves cancel out and every pixel reads itself.
    private static bool Water(CameraFilterPackLegacy_Light_Water2 fx, RenderTexture source, RenderTexture output)
    {
        if (fx.Intensity != 0f || !EngineLoop.Active || !water ||
            !ReferenceEquals(fx.SCShader, waterShader) || !Copy(source, output)) return true;
        Advance(ref waterTime(fx));
        return false;
    }

    private static bool Aberration(CameraFilterPackLegacy_Color_Chromatic_Aberration fx, RenderTexture source, RenderTexture output)
    {
        if (fx.Offset != 0f || !EngineLoop.Active || !aberration ||
            !ReferenceEquals(fx.SCShader, aberrationShader) || !Copy(source, output)) return true;
        Advance(ref aberrationTime(fx));
        return false;
    }

    private static void Advance(ref float time)
    {
        time += Time.deltaTime;
        if (time > 100f) time = 0f;
    }

    private static bool Copy(RenderTexture source, RenderTexture output)
    {
        if (!source || !output || source.width != output.width || source.height != output.height ||
            source.graphicsFormat != output.graphicsFormat || source.antiAliasing != 1 || output.antiAliasing != 1 ||
            (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0) return false;
        Graphics.CopyTexture(source, 0, 0, output, 0, 0);
        // Unity expects a filter to leave its output bound.
        RenderTexture.active = output;
        return true;
    }
}
