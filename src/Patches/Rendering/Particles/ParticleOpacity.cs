using System;
using System.Collections.Generic;
using System.Linq;
using ADOFAI.FloorFX;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// Unity still fills the whole quad of a particle whose opacity over its lifetime is zero. Charts use that to delay or
// blink huge glows, which can cover the screen a hundred times over. Such a particle gets size zero for exactly that part
// of its life. It stays alive, so emission, the particle limit and the draw order do not change.
internal static class ParticleOpacity
{
    private struct Stock
    {
        internal bool Enabled;
        internal ParticleSystem.MinMaxCurve Size;
        internal ParticleSystemCullingMode Culling;
    }

    // Part of a lifetime kept at full size next to each visible moment, against rounding of the key times.
    internal const float Margin = .002f;
    private static readonly Dictionary<ParticleSystem, Stock> changed = new();

    internal static void Install(Harmony harmony)
    {
        ParticleMips.Install(harmony);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrParticleDecoration), nameof(scrParticleDecoration.ResetParticle)),
            postfix: new HarmonyMethod(typeof(ParticleOpacity), nameof(Created)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ffxSetParticlePlus), nameof(ffxSetParticlePlus.StartEffect)),
            postfix: new HarmonyMethod(typeof(ParticleOpacity), nameof(Edited)));
        Main.RenderRestoreHook -= Restore;
        Main.RenderRestoreHook += Restore;
    }

    private static void Created(scrParticleDecoration __instance)
    {
        if (!__instance.isPreview) Update(__instance.particleSystem, true);
    }

    private static void Edited(ffxSetParticlePlus __instance)
    {
        if (!__instance.useColorOverLifetime && !__instance.useSizeOverLifetime && !__instance.useLimitVelocityOverLifetime) return;
        foreach (var row in __instance.decManager.GetTaggedDecorations<scrParticleDecoration>(__instance.targetTags))
            Update(row.particleSystem, __instance.useSizeOverLifetime);
    }

    // resized: the game has just written its own size curve over the one set here.
    private static void Update(ParticleSystem system, bool resized)
    {
        var size = system.sizeOverLifetime;
        var main = system.main;
        bool known = changed.TryGetValue(system, out var stock);
        if (!known) stock.Culling = main.cullingMode;
        if (!known || resized)
        {
            stock.Enabled = size.enabled;
            stock.Size = Copy(size.size);
        }
        var keys = Keys(system, stock);
        if (keys == null)
        {
            if (known) Reset(system, stock);
            changed.Remove(system);
            return;
        }
        changed[system] = stock;
        size.size = new ParticleSystem.MinMaxCurve(stock.Enabled ? stock.Size.curveMultiplier : 1f, new AnimationCurve(keys));
        size.enabled = true;
        // Hidden particles no longer widen the bounds. A system that Unity pauses while it is out of view must still age them.
        main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
    }

    // Setting a new curve also changes one that was read from the module earlier.
    private static ParticleSystem.MinMaxCurve Copy(ParticleSystem.MinMaxCurve size) =>
        size.mode == ParticleSystemCurveMode.Curve ? new(size.curveMultiplier, new AnimationCurve(size.curve.keys)) : size;

    // Drag can depend on the size. A particle that is still going to appear would then fly somewhere else.
    private static bool SizeMovesParticles(ParticleSystem system)
    {
        var limit = system.limitVelocityOverLifetime;
        if (!limit.enabled || !limit.multiplyDragByParticleSize) return false;
        var drag = limit.drag;
        return drag.mode switch
        {
            ParticleSystemCurveMode.Constant => drag.constant != 0f,
            ParticleSystemCurveMode.Curve => drag.curveMultiplier != 0f && drag.curve.keys.Any(k => k.value != 0f || k.inTangent != 0f || k.outTangent != 0f),
            _ => true
        };
    }

    private static Keyframe[] Keys(ParticleSystem system, in Stock stock)
    {
        var color = system.colorOverLifetime;
        if (!color.enabled) return null;
        var over = color.color;
        List<Vector2> spans;
        if (over.mode == ParticleSystemGradientMode.Gradient) spans = Clear(over.gradient);
        else if (over.mode == ParticleSystemGradientMode.TwoGradients) spans = Overlap(Clear(over.gradientMin), Clear(over.gradientMax));
        else return null;
        if (SizeMovesParticles(system)) spans.RemoveAll(s => s.y < 1f);
        if (spans.Count == 0) return null;
        float from = 1f, to = 1f;
        if (stock.Enabled)
        {
            // Charts can only set a straight line from birth to death.
            if (stock.Size.mode != ParticleSystemCurveMode.Curve || stock.Size.curve is not { length: 2 } line) return null;
            Keyframe a = line[0], b = line[1];
            float slope = b.value - a.value;
            if (a.time != 0f || b.time != 1f || a.outTangent != slope || b.inTangent != slope) return null;
            from = a.value;
            to = b.value;
        }
        return Keys(spans, from, to);
    }

    private static List<Vector2> Clear(Gradient gradient) =>
        gradient.mode == GradientMode.Fixed ? new List<Vector2>() : Clear(gradient.alphaKeys);

    // Parts of the lifetime in which the opacity is exactly zero.
    internal static List<Vector2> Clear(GradientAlphaKey[] keys)
    {
        var spans = new List<Vector2>();
        float start = 0f;
        bool clear = keys.Length != 0 && keys[0].alpha == 0f;
        for (int i = 1; i <= keys.Length && keys.Length != 0; i++)
        {
            bool next = i < keys.Length && keys[i].alpha == 0f;
            if (clear && !next)
            {
                float end = i == keys.Length ? 1f : keys[i - 1].time;
                if (end - start > 4f * Margin) spans.Add(new Vector2(start, end));
            }
            if (!clear && next) start = keys[i].time;
            clear = next;
        }
        return spans;
    }

    internal static List<Vector2> Overlap(List<Vector2> a, List<Vector2> b) =>
        (from x in a from y in b
         let s = new Vector2(Math.Max(x.x, y.x), Math.Min(x.y, y.y))
         where s.y - s.x > 4f * Margin orderby s.x select s).ToList();

    // The line from birth to death, dropped to zero inside each span. Every piece is straight.
    internal static Keyframe[] Keys(List<Vector2> spans, float from, float to)
    {
        var points = new List<Vector2>();
        float At(float time) => from + (to - from) * time;
        if (spans[0].x > 0f) points.Add(new Vector2(0f, from));
        foreach (var span in spans)
        {
            if (span.x > 0f)
            {
                float edge = span.x + Margin;
                points.Add(new Vector2(edge, At(edge)));
                points.Add(new Vector2(edge + Margin * .5f, 0f));
            }
            else points.Add(Vector2.zero);
            if (span.y < 1f)
            {
                float edge = span.y - Margin;
                points.Add(new Vector2(edge - Margin * .5f, 0f));
                points.Add(new Vector2(edge, At(edge)));
            }
            else points.Add(new Vector2(1f, 0f));
        }
        if (spans[spans.Count - 1].y < 1f) points.Add(new Vector2(1f, to));
        var keys = new Keyframe[points.Count];
        float before = 0f;
        for (int i = 0; i < keys.Length; i++)
        {
            float after = i + 1 == keys.Length ? before : (points[i + 1].y - points[i].y) / (points[i + 1].x - points[i].x);
            keys[i] = new Keyframe(points[i].x, points[i].y, i == 0 ? after : before, after);
            before = after;
        }
        return keys;
    }

    private static void Reset(ParticleSystem system, in Stock stock)
    {
        var size = system.sizeOverLifetime;
        size.size = Copy(stock.Size);
        size.enabled = stock.Enabled;
        var main = system.main;
        main.cullingMode = stock.Culling;
    }

    private static void Restore()
    {
        foreach (var row in changed) if (row.Key) Reset(row.Key, row.Value);
        changed.Clear();
    }

    internal static void Prune()
    {
        ParticleMips.Prune();
        foreach (var system in changed.Keys.Where(s => !s).ToArray()) changed.Remove(system);
    }
}
