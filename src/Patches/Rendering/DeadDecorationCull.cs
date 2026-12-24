using System;
using System.Collections.Generic;
using UnityEngine;

namespace Potato;

// Charts without V15 features keep drawing native sprites at zero opacity or size, and each blended one grabs the screen.
// Both stock shaders output premultiplied color with One OneMinusSrcAlpha, so these draws never change a pixel.
internal static class DeadDecorationCull
{
    // Holds only the flags set here. A renderer already forced off belongs to another system.
    private static readonly List<scrVisualDecoration> hidden = new();
    private static readonly Dictionary<Shader, bool> premultiplied = new();
    private static bool failed;

    // Runs after the manager's LateUpdate, so every tween and event of this frame is already applied.
    internal static void Update(scrDecorationManager manager)
    {
        try
        {
            if (!Ready(manager)) { Restore(); return; }
            for (int i = hidden.Count - 1; i >= 0; i--)
            {
                var image = hidden[i];
                if (image && Dead(image)) continue;
                Show(image);
                hidden[i] = hidden[hidden.Count - 1];
                hidden.RemoveAt(hidden.Count - 1);
            }
            var all = manager.allDecorations;
            if (hidden.Capacity < all.Count) hidden.Capacity = all.Count;
            for (int i = 0; i < all.Count; i++)
            {
                // Managed fields rule out most rows before any native read.
                if (all[i] is not scrVisualDecoration image || image.GetAlpha() != 0f && image.scaleVec.x != 0f &&
                    image.scaleVec.y != 0f && !image.stickToFloor || !image) continue;
                var renderer = image.spriteRenderer;
                if (renderer.forceRenderingOff || !Dead(image)) continue;
                hidden.Add(image);
                renderer.forceRenderingOff = true;
            }
        }
        catch (Exception ex)
        {
            failed = true;
            Restore();
            Main.Warn($"Invisible decoration culling disabled for this level: {ex}");
        }
    }

    // RenderGuard.Gameplay excludes the editor, but its Play mode draws the same sprites.
    private static bool Ready(scrDecorationManager manager)
    {
        if (failed || !Main.Settings.RenderCulling || !RenderGuard.Active<RenderCullingModule>()) return false;
        var game = ADOBase.customLevel;
        var c = ADOBase.controller;
        // A custom frame rate renders inside LateUpdate, before these flags are refreshed.
        return game && !game.isLoading && c && c.gameworld && !c.paused && c.disableV15Features &&
            ReferenceEquals(c.decorationManager, manager) && c.camy && !c.camy.enableCustomFPS;
    }

    private static bool Dead(scrVisualDecoration image)
    {
        var scale = image.pivotTrans.localScale;
        return scale.x == 0f || scale.y == 0f ||
            image.spriteRenderer.color.a == 0f && Premultiplied(image.spriteRenderer.sharedMaterial);
    }

    private static bool Premultiplied(Material material)
    {
        if (!material) return false;
        var shader = material.shader;
        if (!premultiplied.TryGetValue(shader, out bool known))
            premultiplied[shader] = known = shader == scrDecorationManager.tileShader ||
                shader.name == "Hidden/BlendModes/SpritesDefault/Grab";
        return known;
    }

    private static void Show(scrVisualDecoration image)
    {
        if (image && image.spriteRenderer) image.spriteRenderer.forceRenderingOff = false;
    }

    internal static void Restore()
    {
        foreach (var image in hidden) Show(image);
        hidden.Clear();
    }

    internal static void Reset()
    {
        Restore();
        failed = false;
    }
}
