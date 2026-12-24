using System;
using System.Collections.Generic;
using ADOFAI;
using CrazyMinnow.AmplitudeWebGL;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using static Potato.GameplayIL;

namespace Potato;

// Fixed per-frame work whose result is unchanged or unread. Installed by DOTweenBatchAndHudHandlesModule.
internal static class FixedFrameOverhead
{
    private static readonly AccessTools.FieldRef<scrBgbar, Amplitude> BarSource =
        AccessTools.FieldRefAccess<scrBgbar, Amplitude>("amplitude");

    // Weak, so a closed chart can be collected. Retries keep the same objects and skip the scan.
    private static readonly WeakReference level = new(null), track = new(null), events = new(null), decorations = new(null);
    private static int eventCount, decorationCount;
    private static bool volume;

    private static scrFlash finished;
    private static Color finishedStart, finishedEnd;

    private static Amplitude source;
    private static bool bars;

    internal static void Apply(Harmony harmony)
    {
        level.Target = null;
        finished = null;
        source = null;
        static HarmonyMethod Patch(string name) => new(typeof(FixedFrameOverhead), name);
        harmony.Patch(Method<scrHUDText>("Update"), transpiler: Patch(nameof(Shadows)));
        harmony.Patch(Method<scnGame>("Update"), transpiler: Patch(nameof(Scales)));
        harmony.Patch(Method<scrVolumeTrackerFloat>("Update"), prefix: Patch(nameof(Spectrum)));
        harmony.Patch(Method<scrFlash>("Update"), prefix: Patch(nameof(BeginFlash)), postfix: Patch(nameof(EndFlash)));
        harmony.Patch(Method<scrBgbar>("Awake"), postfix: Patch(nameof(BarAwake)));
        harmony.Patch(Method<Amplitude>("LateUpdate"), prefix: Patch(nameof(Sample)));
    }

    private static IEnumerable<CodeInstruction> Shadows(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.PropertySetter(typeof(Shadow), nameof(Shadow.effectColor)),
            Method(nameof(SetShadow)));

    private static IEnumerable<CodeInstruction> Scales(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.Method(typeof(RDExtensions), nameof(RDExtensions.ScaleXY),
            new[] { typeof(Transform), typeof(float), typeof(float) }), Method(nameof(SetScale)));

    private static System.Reflection.MethodInfo Method(string name) => AccessTools.Method(typeof(FixedFrameOverhead), name);

    // Unlike Graphic.color, this setter rebuilds the mesh and its canvas even for the same colour.
    private static void SetShadow(Shadow shadow, Color color)
    {
        if (!shadow.effectColor.Equals(color)) shadow.effectColor = color;
    }

    private static void SetScale(Transform transform, float x, float y)
    {
        var scale = transform.localScale;
        if (scale.x != x || scale.y != y) transform.localScale = new Vector3(x, y, scale.z);
    }

    // The editor can change a chart in place between playtests, so its cached scan ends with each one.
    private static bool Playtest => ADOBase.isLevelEditor && ADOBase.editor.playMode && !ADOBase.controller.paused;

    private static bool Spectrum()
    {
        if (!ADOBase.isCLSLevel && !Playtest)
        {
            level.Target = null;
            return true;
        }
        var game = scnGame.instance;
        var data = game.levelData;
        if (game.isLoading || data?.levelEvents == null || data.decorations == null || data.trackSettings == null) return true;
        if (!ReferenceEquals(level.Target, data) || !ReferenceEquals(track.Target, data.trackSettings) ||
            !ReferenceEquals(events.Target, data.levelEvents) || !ReferenceEquals(decorations.Target, data.decorations) ||
            eventCount != data.levelEvents.Count || decorationCount != data.decorations.Count)
        {
            level.Target = data;
            track.Target = data.trackSettings;
            events.Target = data.levelEvents;
            decorations.Target = data.decorations;
            eventCount = data.levelEvents.Count;
            decorationCount = data.decorations.Count;
            volume = MayUseVolume(data);
        }
        return volume;
    }

    // The virtual binder keeps every colour event here, so this covers both virtual and physical floors.
    internal static bool MayUseVolume(LevelData data)
    {
        if (Volume(data.trackSettings) || data.miscSettings == null ||
            !string.IsNullOrEmpty(data.miscSettings.GetString("customClass"))) return true;
        foreach (var e in data.levelEvents)
            if (e == null || e.eventType is LevelEventType.AddComponent or LevelEventType.CallMethod || Volume(e)) return true;
        var safe = new HashSet<string>();
        foreach (var e in data.decorations)
        {
            if (e == null || Volume(e)) return true;
            var text = e.GetString("components");
            if (string.IsNullOrEmpty(text) || safe.Contains(text)) continue;
            // A custom component can recolour floors. A camera lock cannot.
            if (GDMiniJSON.Json.Deserialize("{" + text + "}") is not Dictionary<string, object> root) return true;
            foreach (var name in root.Keys) if (name != nameof(scrLockToCamera)) return true;
            safe.Add(text);
        }
        return false;
    }

    private static bool Volume(LevelEvent e) => e.GetData().TryGetValue("trackColorType", out var value) && value switch
    {
        TrackColorType type => type == TrackColorType.Volume,
        FloorDecorationColorType type => type == FloorDecorationColorType.Volume,
        _ => true
    };

    private static bool BeginFlash(scrFlash __instance)
    {
        if (!ReferenceEquals(finished, __instance) || !finishedStart.Equals(scrFlash.colorStart) ||
            !finishedEnd.Equals(scrFlash.colorEnd)) return true;
        float time = scrFlash.colortimer + Time.deltaTime;
        if (!(time / scrFlash.colorduration >= 1f)) return true;
        scrFlash.colortimer = time;
        return false;
    }

    private static void EndFlash(scrFlash __instance)
    {
        finished = scrFlash.colortimer / scrFlash.colorduration >= 1f ? __instance : null;
        finishedStart = scrFlash.colorStart;
        finishedEnd = scrFlash.colorEnd;
    }

    private static void BarAwake() => bars = true;

    // Background bars are the only readers. Those that never woke cannot read a sample.
    private static bool Sample(Amplitude __instance)
    {
        if (!ADOBase.isCLSLevel && !Playtest) return true;
        if (!ReferenceEquals(source, __instance))
        {
            source = __instance;
            bars = false;
            foreach (var bar in Resources.FindObjectsOfTypeAll<scrBgbar>()) bars |= BarSource(bar) is not null;
        }
        return bars;
    }
}
