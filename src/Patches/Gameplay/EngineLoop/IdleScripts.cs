using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using ADOFAI.Editor;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using UnityEngine;
using static Potato.GameplayIL;

namespace Potato;

// Switches off callbacks and particles that nothing can see while a chart plays. Only acts while EngineLoop is active.
internal static class IdleScripts
{
    private static readonly List<MonoBehaviour> scripts = new();
    private static readonly List<ParticleSystem> particles = new();
    private static readonly HashSet<PlanetSprite> planets = new();

    // Editor panel scripts that only restyle their own hidden controls, or return at once during play. None has
    // OnEnable or OnDisable, so switching them off has no other effect.
    private static readonly Type[] panel =
    {
        typeof(PropertyControl_Text), typeof(PropertyControl_File), typeof(PropertyControl_Toggle), typeof(BrowseButton),
        typeof(InspectorPanel), typeof(PropertiesPanel), typeof(PanelTransformGizmoHolder), typeof(DecoTransformGizmoHolder),
        typeof(ScrollBarSetSize)
    };

    internal static void Install(Harmony harmony) =>
        harmony.Patch(AccessTools.PropertySetter(typeof(PlanetSprite), nameof(PlanetSprite.visible)),
            postfix: new HarmonyMethod(typeof(IdleScripts), nameof(Shown)));

    internal static void Pause()
    {
        if (ADOBase.isLevelEditor && ADOBase.editor.levelEditorCanvas is var canvas && canvas && !canvas.enabled)
            foreach (var type in panel)
                if (Stock(type))
                    foreach (var item in canvas.GetComponentsInChildren(type, false))
                        if (item is MonoBehaviour { enabled: true } script && item.GetType() == type) Stop(script);
        // Its only callback animates the texture of a sprite that is not drawn.
        if (Stock(typeof(PlanetSprite)))
            foreach (var sprite in UnityEngine.Object.FindObjectsByType<PlanetSprite>(FindObjectsSortMode.None))
                if (sprite.enabled && sprite.meshRenderer && !sprite.visible)
                {
                    Stop(sprite);
                    planets.Add(sprite);
                }
        int seen = 0;
        foreach (var camera in Camera.allCameras) seen |= camera.cullingMask;
        foreach (var system in UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
            if (system.isPlaying && (seen & (1 << system.gameObject.layer)) == 0)
            {
                system.Pause(false);
                particles.Add(system);
            }
    }

    private static void Stop(MonoBehaviour script)
    {
        script.enabled = false;
        scripts.Add(script);
    }

    private static bool Stock(Type type)
    {
        foreach (string name in new[] { "Update", "LateUpdate" })
            if (AccessTools.DeclaredMethod(type, name, Type.EmptyTypes) is MethodInfo method && !RenderGuard.Exclusive(method)) return false;
        return true;
    }

    private static void Shown(PlanetSprite __instance)
    {
        if (planets.Count != 0 && planets.Remove(__instance)) __instance.enabled = true;
    }

    internal static void Resume()
    {
        foreach (var script in scripts) if (script) script.enabled = true;
        foreach (var system in particles) if (system && system.isPaused) system.Play(false);
        scripts.Clear();
        particles.Clear();
        planets.Clear();
    }
}
