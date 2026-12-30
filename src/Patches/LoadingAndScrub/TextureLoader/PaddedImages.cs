using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// BC3 takes whole 4x4 blocks only. An image with other sides lies at the lower left of a slightly larger texture, and its
// sprite shows no more than the image. Size, pivot and hitbox come from the sprite, or from the sides kept here. A repeated
// decoration, a particle and a background would show the extra texels, so these get a copy in the file's own size.
internal static class PaddedImages
{
    private sealed class Padded
    {
        internal int Width, Height;
        internal string Path;
        internal TextureManager.CustomSprite Exact;
    }

    // By instance ID, because a reference from here would keep textures that the game has dropped.
    private static readonly Dictionary<int, Padded> images = new();

    // The side of the texture. A repeating image needs at least two more texels: the first one again behind the last, and
    // the last one again in front of the first.
    internal static int Side(int side, bool repeats)
    {
        int whole = side + 3 & ~3;
        return repeats && whole - side == 1 ? whole + 4 : whole;
    }

    // pixels holds width x height texels of step bytes without gaps and has room for wide x high. The new texels hold what a
    // bilinear sample reads beside the edge: the edge again, or the opposite side where the texture repeats.
    internal static unsafe void Spread(IntPtr pixels, int width, int height, int wide, int high, int step, bool repeats)
    {
        int from = width * step, to = wide * step;
        byte* start = (byte*)pixels;
        // The last row first, because every row moves up.
        for (int y = height - 1; y >= 0; y--)
        {
            byte* row = start + (long)y * to;
            if (y != 0 && to != from) Copy(start + (long)y * from, row, from);
            for (int x = width; x < wide; x++) Copy(row + Source(x, width, wide) * step, row + x * step, step);
        }
        for (int y = height; y < high; y++) Copy(start + (long)Source(y, height, high) * to, start + (long)y * to, to);

        int Source(int i, int side, int full) => !repeats || i >= (side + full + 1) / 2 ? side - 1 : 0;
        static void Copy(byte* source, byte* target, int size) => new Span<byte>(source, size).CopyTo(new Span<byte>(target, size));
    }

    internal static void Add(Texture2D texture, int width, int height, string path) =>
        images[texture.GetInstanceID()] = new Padded { Width = width, Height = height, Path = path };

    // Textures that went away without their CustomSprite.
    internal static void Trim()
    {
        if (images.Count == 0) return;
        List<int> gone = null;
        foreach (var pair in images)
            if (!Resources.InstanceIDIsValid(pair.Key)) (gone ??= new()).Add(pair.Key);
        if (gone == null) return;
        foreach (int id in gone) Remove(id);
    }

    private static void Remove(int id)
    {
        if (images.Remove(id, out var padded)) padded.Exact?.Dispose();
    }

    // The sides of the image in the file.
    internal static int Width(Texture texture) =>
        images.Count != 0 && images.TryGetValue(texture.GetInstanceID(), out var padded) ? padded.Width : texture.width;
    internal static int Height(Texture texture) =>
        images.Count != 0 && images.TryGetValue(texture.GetInstanceID(), out var padded) ? padded.Height : texture.height;

    // The image in a texture of its own size. Charts rarely need it: images they show repeated are not padded at all.
    internal static TextureManager.CustomSprite Exact(TextureManager.CustomSprite image)
    {
        if (images.Count == 0 || image?.texture is not { } texture || !texture || !images.TryGetValue(texture.GetInstanceID(), out var padded)) return image;
        if (padded.Exact == null)
        {
            var copy = TexturePrefetch.LoadExact(padded.Path);
            // The file is gone. A thin line at the edge is better than no image.
            if (!copy) return image;
            padded.Exact = new TextureManager.CustomSprite(copy, image.fileLastModified, false, false);
        }
        return padded.Exact;
    }

    internal static void Patch(Harmony harmony)
    {
        static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(PaddedImages), name));
        Type asset = typeof(TextureManager.CustomSprite), image = typeof(scrVisualDecoration);
        harmony.Patch(AccessTools.GetDeclaredConstructors(asset, false)[0], transpiler: Hook(nameof(Sides)));
        harmony.Patch(AccessTools.DeclaredMethod(asset, "Dispose"), prefix: Hook(nameof(Release)), postfix: Hook(nameof(DestroySprite)));
        harmony.Patch(AccessTools.DeclaredMethod(image, "SetTextureScaleMultiplier"), transpiler: Hook(nameof(Sides)));
        harmony.Patch(AccessTools.DeclaredMethod(image, "GetDecorationPixelsSizeInUnits"), transpiler: Hook(nameof(Sides)));
        harmony.Patch(AccessTools.DeclaredMethod(image, "SetSprite", new[] { asset, typeof(bool) }), prefix: Hook(nameof(Show)));
        harmony.Patch(AccessTools.DeclaredMethod(image, "SetTile"), postfix: Hook(nameof(Repeat)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrParticleDecoration), "SetSprite"), prefix: Hook(nameof(Whole)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCustomBackgroundSprite), "SetCustomBG"), prefix: Hook(nameof(Whole)));
    }

    private static IEnumerable<CodeInstruction> Sides(IEnumerable<CodeInstruction> instructions) => instructions
        .MethodReplacer(AccessTools.PropertyGetter(typeof(Texture), "width"), AccessTools.DeclaredMethod(typeof(PaddedImages), nameof(Width)))
        .MethodReplacer(AccessTools.PropertyGetter(typeof(Texture), "height"), AccessTools.DeclaredMethod(typeof(PaddedImages), nameof(Height)));

    private static void Release(TextureManager.CustomSprite __instance)
    {
        if (images.Count != 0 && __instance.texture is { } texture) Remove(texture.GetInstanceID());
    }

    // CustomSprite.Dispose destroys texture but leaves the Sprite.Create asset orphaned until UnloadUnusedAssets.
    private static void DestroySprite(TextureManager.CustomSprite __instance)
    {
        if (__instance.sprite) UnityEngine.Object.Destroy(__instance.sprite);
    }

    private static void Whole(ref TextureManager.CustomSprite __0) => __0 = Exact(__0);

    private static void Show(scrVisualDecoration __instance, ref TextureManager.CustomSprite __0)
    {
        // The mesh of a V15 image shows the whole texture.
        if (__instance.repeatX != 1 || __instance.repeatY != 1 || ADOBase.controller is { disableV15Features: false }) __0 = Exact(__0);
    }

    private static void Repeat(scrVisualDecoration __instance, TextureManager.CustomSprite ____sprite)
    {
        if (__instance.repeatX == 1 && __instance.repeatY == 1) return;
        var exact = Exact(____sprite);
        if (exact != ____sprite) __instance.SetSprite(exact);
    }
}
