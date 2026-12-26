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
    private static readonly HashSet<PlanetRenderer> plain = new();

    // What the last Update of a particle row read. The row's script is off, so TickParticles repeats it when that changes.
    private struct Emitter
    {
        internal scrParticleDecoration Row;
        internal Vector2 Scale;
        internal float Speed;
    }
    private static Emitter[] emitters = Array.Empty<Emitter>();
    private static float pitch;

    // Editor panel scripts that only restyle their own hidden controls, or return at once during play. None has
    // OnEnable or OnDisable, so switching them off has no other effect.
    private static readonly Type[] panel =
    {
        typeof(PropertyControl_Text), typeof(PropertyControl_File), typeof(PropertyControl_Toggle), typeof(BrowseButton),
        typeof(InspectorPanel), typeof(PropertiesPanel), typeof(PanelTransformGizmoHolder), typeof(DecoTransformGizmoHolder),
        typeof(ScrollBarSetSize)
    };

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.PropertySetter(typeof(PlanetSprite), nameof(PlanetSprite.visible)),
            postfix: new HarmonyMethod(typeof(IdleScripts), nameof(Shown)));
        foreach (string name in new[] { nameof(PlanetRenderer.SetRainbow), nameof(PlanetRenderer.SetEmojiMode) })
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PlanetRenderer), name), prefix: new HarmonyMethod(typeof(IdleScripts), nameof(Animated)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrParticleDecoration), nameof(scrParticleDecoration.ResetParticle)),
            postfix: new HarmonyMethod(typeof(IdleScripts), nameof(Emitted)));
    }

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
        // A planet object never plays: its scripts return at once unless it is a rainbow or has a face.
        if (Stock(typeof(PlanetRenderer)) && Stock(typeof(scrPlanet)))
            foreach (var body in UnityEngine.Object.FindObjectsByType<PlanetRenderer>(FindObjectsSortMode.None))
            {
                if (!body.objectDecoration) continue;
                if (body.enabled && !body.rainbow && !body.emojiMode)
                {
                    Stop(body);
                    plain.Add(body);
                }
                if (body.TryGetComponent<scrPlanet>(out var planet) && planet.enabled && planet.dummyPlanets &&
                    !planet.currfloor && !planet.planetarySystem) Stop(planet);
            }
        // That module calls TickParticles.
        if (RenderGuard.Active<DecorationRuntimeFastPathModule>() && Stock(typeof(scrParticleDecoration)))
        {
            var rows = new List<Emitter>();
            foreach (var row in UnityEngine.Object.FindObjectsByType<scrParticleDecoration>(FindObjectsSortMode.None))
                if (row.enabled && !row.isPreview && row.GetType() == typeof(scrParticleDecoration))
                {
                    Stop(row);
                    rows.Add(new Emitter { Row = row, Speed = float.NaN });
                }
            emitters = rows.ToArray();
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

    // Call at the time of the scripts' own Update.
    internal static void TickParticles()
    {
        if (emitters.Length == 0) return;
        float now = ADOBase.conductor.song.pitch;
        bool all = now != pitch;
        pitch = now;
        foreach (ref var item in emitters.AsSpan())
        {
            var row = item.Row;
            if (!all && !row.autoPlay && item.Speed == row.simulationSpeed && item.Scale.Equals(row.scale) || !row) continue;
            DecorationRuntimeFastPathModule.Particle(row);
            item.Speed = row.simulationSpeed;
            item.Scale = row.scale;
        }
    }

    // It writes the shape's scale past the row.
    private static void Emitted(scrParticleDecoration __instance)
    {
        foreach (ref var item in emitters.AsSpan())
            if (ReferenceEquals(item.Row, __instance)) item.Speed = float.NaN;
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

    private static void Animated(PlanetRenderer __instance)
    {
        if (plain.Count != 0 && plain.Remove(__instance)) __instance.enabled = true;
    }

    internal static void Resume()
    {
        foreach (var script in scripts) if (script) script.enabled = true;
        foreach (var system in particles) if (system && system.isPaused) system.Play(false);
        scripts.Clear();
        particles.Clear();
        planets.Clear();
        plain.Clear();
        emitters = Array.Empty<Emitter>();
    }
}
