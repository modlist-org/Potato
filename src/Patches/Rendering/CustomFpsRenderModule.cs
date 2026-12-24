using System;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class CustomFpsRenderModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.TraceCameraPasses);
    public string DisplayName => "Custom FPS camera passes";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings s) => s.TraceCameraPasses || s.SuppressDuplicateCameraPasses ||
        (s.EnableTelemetry && s.RenderTelemetry);

    private static bool listening;
    private static int manualDepth;
    private static int dueFrame = -1;
    private static long filtersBefore;
    private static readonly Pass[] manual = new Pass[3], outside = new Pass[3];

    private struct Pass
    {
        internal int Frame, CameraId, TargetId, Width, Height, Count;
        internal CameraClearFlags Clear;
        internal bool Enabled;
        internal Matrix4x4 View, Projection;

        internal void Capture(Camera camera)
        {
            int frame = Time.frameCount;
            Count = frame == Frame ? Count + 1 : 1;
            Frame = frame;
            CameraId = camera.GetInstanceID();
            var target = camera.targetTexture;
            TargetId = target == null ? 0 : target.GetInstanceID();
            Width = camera.pixelWidth;
            Height = camera.pixelHeight;
            Clear = camera.clearFlags;
            Enabled = camera.enabled;
            View = camera.worldToCameraMatrix;
            Projection = camera.projectionMatrix;
        }

        internal bool Matches(in Pass other, int frame, int target) =>
            Frame == frame && other.Frame == frame && Count == 1 && other.Count == 1 &&
            CameraId == other.CameraId && TargetId == target && other.TargetId == target &&
            Width == other.Width && Height == other.Height && Clear == other.Clear && Enabled && other.Enabled &&
            View.Equals(other.View) && Projection.Equals(other.Projection);
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        RenderGuard.Install(harmony);
        var snapshot = AccessTools.DeclaredMethod(typeof(scrCamera), "UpdateCustomFrameRateScreen", Type.EmptyTypes);
        HarmonyMethod Hook(string name) => new(typeof(CustomFpsRenderModule), name);
        harmony.Patch(snapshot, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
        if (!ctx.Settings.TraceCameraPasses && !ctx.Settings.SuppressDuplicateCameraPasses) return;
        foreach (var type in new[] { typeof(CameraFilterPackLegacy_Color_GrayScale), typeof(CameraFilterPackLegacy_Color_Invert),
            typeof(CameraFilterPackLegacy_Blur_Blurry), typeof(CameraFilterPackLegacy_Blur_GaussianBlur),
            typeof(CameraFilterPack_Color_GrayScale), typeof(CameraFilterPack_Color_Invert),
            typeof(CameraFilterPack_Glow_Glow), typeof(CameraFilterPack_Blur_Tilt_Shift),
            typeof(CameraFilterPack_Glow_Glow_Color), typeof(CameraFilterPack_Blur_Tilt_Shift_Hole),
            typeof(CameraFilterPack_Blur_Tilt_Shift_V), typeof(VideoBloom) })
        {
            // Existing skipping prefixes report their own calls. Do not stack another prefix there.
            if ((type == typeof(CameraFilterPack_Glow_Glow) || type == typeof(CameraFilterPack_Blur_Tilt_Shift)) &&
                RenderGuard.Active<FilterReflectionAndBlitFixModule>()) continue;
            if ((type == typeof(CameraFilterPack_Glow_Glow_Color) || type == typeof(CameraFilterPack_Blur_Tilt_Shift_Hole) ||
                type == typeof(CameraFilterPack_Blur_Tilt_Shift_V)) && ctx.Settings.ExtraFilterLifetimeFix &&
                RenderGuard.Active<FilterGpuPassModule>()) continue;
            var effect = FilterGpuPassModule.Render(type);
            if (RenderGuard.Exclusive(effect))
                harmony.Patch(effect, prefix: new HarmonyMethod(typeof(CustomFpsRenderModule), nameof(Effect)) { priority = Priority.First });
        }
        Subscribe();
    }

    private static void Subscribe()
    {
        if (listening) return;
        listening = true;
        Camera.onPreCull += PreCull;
        Camera.onPreRender += PreRender;
        Camera.onPostRender += PostRender;
    }

    public void OnResetCaches()
    {
        manualDepth = 0;
        dueFrame = -1;
        Array.Clear(manual, 0, manual.Length);
        Array.Clear(outside, 0, outside.Length);
        if (!listening) return;
        Camera.onPreCull -= PreCull;
        Camera.onPreRender -= PreRender;
        Camera.onPostRender -= PostRender;
        listening = false;
        if (RenderGuard.Active<CustomFpsRenderModule>()) Subscribe();
    }

    private static void Begin(scrCamera __instance, out bool __state)
    {
        __state = listening && RenderGuard.Gameplay() && __instance == ADOBase.controller.camy;
        if (__state && manualDepth++ == 0)
        {
            dueFrame = Time.frameCount;
            filtersBefore = PotatoStats.CameraFilterInvocations;
        }
    }

    private static void End(bool __state, Exception __exception)
    {
        if (!__state || manualDepth == 0 || --manualDepth != 0) return;
        if (__exception != null) dueFrame = -1;
        // Either LateUpdate can issue the snapshot. Neither is a final writer boundary: later
        // mesh flushes, effects, visibility callbacks and future HallOfMirrors can observe camRT.
        // Reject even a matching trace; never acquire enabled flags without that guarantee.
        if (Main.Settings.SuppressDuplicateCameraPasses) PotatoStats.CameraSuppressionRejected++;
    }

    private static int Index(Camera camera)
    {
        if (camera == null || !RenderGuard.Gameplay()) return -1;
        var rig = ADOBase.controller.camy;
        return camera == rig.Bgcamstatic ? 0 : camera == rig.BGcam ? 1 : camera == rig.camobj ? 2 : -1;
    }

    private static void PreCull(Camera camera)
    {
        if (Index(camera) >= 0) PotatoStats.CameraPreCulls++;
    }

    private static void PreRender(Camera camera)
    {
        int index = Index(camera);
        if (index < 0) return;
        PotatoStats.CameraPreRenders++;
        (manualDepth > 0 ? manual : outside)[index].Capture(camera);
    }

    private static void PostRender(Camera camera)
    {
        int index = Index(camera);
        if (index < 0) return;
        if (manualDepth > 0) PotatoStats.CameraManualPasses++;
        else
        {
            PotatoStats.CameraAutoPasses++; // Includes other manual callers outside the snapshot.
            if (index == 2 && dueFrame == Time.frameCount && MatchingChain()) PotatoStats.CameraMatchingChains++;
        }
    }

    // A diagnostic after completed renders, never permission to skip the next render.
    private static bool MatchingChain()
    {
        var rig = ADOBase.controller.camy;
        if (!rig.enableCustomFPS || rig.zoomSize == 0 || RenderGuard.CameraFeedback || scrController.coopMode ||
            rig.Bgcamstatic.clearFlags != CameraClearFlags.SolidColor || rig.camobj.targetTexture == null ||
            Camera.allCamerasCount != 4 || rig.Overlaycam == null || !rig.Overlaycam.isActiveAndEnabled ||
            (ADOBase.customLevel.videoBG != null && ADOBase.customLevel.videoBG.isPlaying) ||
            filtersBefore != PotatoStats.CameraFilterInvocations) return false;
        int target = rig.camobj.targetTexture.GetInstanceID();
        using var lease = ScratchList<MonoBehaviour>.Rent();
        for (int i = 0; i < 3; i++)
        {
            var camera = i == 0 ? rig.Bgcamstatic : i == 1 ? rig.BGcam : rig.camobj;
            if (camera.commandBufferCount != 0 || !manual[i].Matches(outside[i], dueFrame, target)) return false;
            camera.GetComponents(lease.Value);
            foreach (var behaviour in lease.Value)
                if (behaviour == null || (behaviour != rig && behaviour.isActiveAndEnabled)) return false;
        }
        return true;
    }

    internal static void Effect(MonoBehaviour __instance)
    {
        if (!listening || !RenderGuard.Gameplay()) return;
        var rig = ADOBase.controller.camy;
        var owner = __instance.gameObject;
        if (owner == rig.camobj.gameObject || owner == rig.BGcam.gameObject || owner == rig.Bgcamstatic.gameObject)
            PotatoStats.CameraFilterInvocations++;
    }
}
