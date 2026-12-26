using System;
using System.Collections.Generic;
using UnityEngine;

namespace Potato;

// Charts without V15 features keep drawing native sprites at zero opacity or size, and each blended one grabs the screen.
// Both stock shaders output premultiplied color with One OneMinusSrcAlpha, so these draws never change a pixel.
internal static class DeadDecorationCull
{
    // Rows hidden here, by list index. A renderer already forced off belongs to another system.
    private struct Hidden
    {
        internal scrVisualDecoration Image;
        internal bool Clear;
    }
    private static Hidden[] hidden = Array.Empty<Hidden>();
    private static readonly Dictionary<Shader, bool> premultiplied = new();
    private static bool failed;

    // Runs after the manager's LateUpdate, so every tween and event of this frame is already applied.
    internal static void Update(scrDecorationManager manager)
    {
        try
        {
            if (!Ready(manager)) { Restore(); return; }
            var all = manager.allDecorations;
            var visited = DecorationRuntimeFastPathModule.Visited;
            if (hidden.Length != all.Count)
            {
                Restore();
                hidden = new Hidden[all.Count];
                visited = null;
            }
            // The other rows are as they were in the last frame.
            for (int n = 0, end = visited?.Count ?? hidden.Length; n < end; n++)
            {
                int i = visited == null ? n : visited[n];
                var image = all[i] as scrVisualDecoration;
                ref var old = ref hidden[i];
                if (old.Image is not null)
                {
                    if (ReferenceEquals(old.Image, image) && image && (Still(image, old.Clear) || Dead(image, out old.Clear))) continue;
                    Show(old.Image);
                    old = default;
                }
                // Managed fields rule out most rows before any native read.
                if (image is null || image.GetAlpha() != 0f && image.scaleVec.x != 0f &&
                    image.scaleVec.y != 0f && !image.stickToFloor || !image) continue;
                var renderer = image.spriteRenderer;
                if (renderer.forceRenderingOff || !Dead(image, out bool clear)) continue;
                old = new Hidden { Image = image, Clear = clear };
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

    private static bool Dead(scrVisualDecoration image, out bool clear)
    {
        clear = image.spriteRenderer.color.a == 0f && Premultiplied(image.spriteRenderer.sharedMaterial);
        if (clear) return true;
        var scale = image.pivotTrans.localScale;
        return scale.x == 0f || scale.y == 0f;
    }

    // The setters store the values they give Unity, and the shader is only chosen at setup.
    private static bool Still(scrVisualDecoration image, bool clear) => clear && image.GetAlpha() == 0f ||
        !image.stickToFloor && (image.scaleVec.x == 0f || image.scaleVec.y == 0f);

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
        foreach (var row in hidden) Show(row.Image);
        hidden = Array.Empty<Hidden>();
    }

    internal static void Reset()
    {
        Restore();
        failed = false;
    }
}
