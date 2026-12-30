using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Potato;

// Chart images have no mipmaps, so a large image on many small particles misses the GPU texture cache on almost every
// pixel. Particles get a copy with mipmaps, but only of compressed images: "Compress chart images" already accepts a
// small loss there. Any other image stays exact.
internal static unsafe class ParticleMips
{
    private sealed class Mips
    {
        internal Texture2D Source, Result;
        internal int Width, Height, Levels;
        internal byte[][] Blocks;
        internal int Waiting;
        internal bool Failed, Bc7;
        internal volatile bool Dropped;
        internal Task Encoding;
        internal readonly HashSet<Material> Users = new();
    }

    private const int Smallest = 256;
    // Texels that a cell of a particle sheet keeps in the last mipmap, so that neighbours do not mix.
    private const int Cell = 16;
    private static readonly Dictionary<(Texture2D, int), Mips> made = new();
    private static readonly Queue<Mips> queue = new();
    private static Mips current;
    private static bool pumping, tested, works;

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrParticleDecoration), nameof(scrParticleDecoration.SetSprite)),
            postfix: new HarmonyMethod(typeof(ParticleMips), nameof(Assigned)));
        Main.RenderRestoreHook -= Restore;
        Main.RenderRestoreHook += Restore;
    }

    private static void Assigned(scrParticleDecoration __instance)
    {
        if (__instance.isPreview) return;
        var material = __instance.particleRenderer.sharedMaterial;
        if (!material || material.mainTexture is not Texture2D source || !source || source.mipmapCount != 1 ||
            source.graphicsFormat is not (GraphicsFormat.RGBA_DXT5_UNorm or GraphicsFormat.RGBA_BC7_UNorm)) return;
        var tiling = __instance.sourceLevelEvent.Get<Vector2>("randomTextureTiling");
        int cells = Math.Max(1, (int)Math.Max(tiling.x, tiling.y));
        int levels = Levels(source.width, source.height, cells);
        if (levels < 2 || !Supported()) return;
        if (!made.TryGetValue((source, levels), out var mips))
        {
            made[(source, levels)] = mips = new Mips { Source = source, Width = source.width, Height = source.height, Levels = levels,
                Bc7 = source.graphicsFormat == GraphicsFormat.RGBA_BC7_UNorm };
            queue.Enqueue(mips);
            if (!pumping) Camera.onPreCull += Pump;
            pumping = true;
        }
        mips.Users.Add(material);
        if (mips.Result) material.mainTexture = mips.Result;
    }

    internal static int Levels(int width, int height, int cells)
    {
        int side = Math.Min(width, height), levels = 1;
        if (side < Smallest) return 1;
        while ((side >> levels) / cells >= Cell) levels++;
        return levels;
    }

    private static bool Supported()
    {
        if (tested) return works;
        tested = true;
        try
        {
            works = SystemInfo.supportsAsyncGPUReadback && (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0 && Test();
        }
        catch (Exception ex) { Main.Warn($"Particle mipmaps: {ex.Message}"); }
        if (!works) Main.Warn("Particle mipmaps are off: this graphics device failed the self-test.");
        return works;
    }

    // Four flat quarters. The first mipmap has to hold the same quarters at the same places.
    private static bool Test()
    {
        var quarters = new[] { new Color32(255, 0, 0, 255), new Color32(0, 255, 0, 64), new Color32(0, 0, 255, 128), new Color32(255, 255, 0, 0) };
        var pixels = new Color32[64];
        for (int i = 0; i < 64; i++) pixels[i] = quarters[(i & 7) / 4 + i / 32 * 2];
        var source = new Texture2D(8, 8, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.None);
        RenderTexture chain = null;
        try
        {
            source.SetPixels32(pixels);
            source.Apply(false);
            chain = Chain(source, 2);
            var request = AsyncGPUReadback.Request(chain, 1, GraphicsFormat.R8G8B8A8_UNorm);
            request.WaitForCompletion();
            if (request.hasError) return false;
            var data = request.GetData<Color32>();
            if (data.Length != 16) return false;
            for (int i = 0; i < 16; i++)
            {
                Color32 a = data[i], b = quarters[(i & 3) / 2 + i / 8 * 2];
                if (Math.Abs(a.r - b.r) > 1 || Math.Abs(a.g - b.g) > 1 || Math.Abs(a.b - b.b) > 1 || Math.Abs(a.a - b.a) > 1) return false;
            }
            return true;
        }
        finally
        {
            if (chain) RenderTexture.ReleaseTemporary(chain);
            UnityEngine.Object.Destroy(source);
        }
    }

    private static RenderTexture Chain(Texture source, int levels)
    {
        var chain = RenderTexture.GetTemporary(new RenderTextureDescriptor(source.width, source.height, GraphicsFormat.R8G8B8A8_UNorm, 0, levels)
            { useMipMap = true, autoGenerateMips = false });
        var active = RenderTexture.active;
        Graphics.Blit(source, chain);
        RenderTexture.active = active;
        chain.GenerateMips();
        return chain;
    }

    // One image at a time: the GPU makes the levels, a worker encodes them, the main thread uploads.
    private static void Pump(Camera _)
    {
        try
        {
            if (current != null)
            {
                if (current.Dropped)
                {
                    current.Failed = true;
                    current = null;
                }
                else
                {
                    if (current.Waiting > 0) return;
                    if (!current.Failed && current.Encoding == null)
                    {
                        var next = current;
                        next.Encoding = Task.Run(() => Encode(next));
                    }
                    if (!current.Failed && !current.Encoding.IsCompleted) return;
                    if (!current.Failed && !current.Dropped && current.Encoding.Exception == null && current.Source && made.ContainsValue(current)) Upload(current);
                    current.Blocks = null;
                    current.Encoding = null;
                    current = null;
                    return;
                }
            }
            while (queue.Count > 0 && current == null)
            {
                var next = queue.Dequeue();
                if (!next.Dropped && next.Source) Start(current = next);
            }
            if (current == null) Stop();
        }
        catch (Exception ex)
        {
            works = false;
            Stop();
            Restore();
            Main.Warn($"Particle mipmaps are off: {ex}");
        }
    }

    private static void Stop()
    {
        Camera.onPreCull -= Pump;
        pumping = false;
    }

    private static void Start(Mips mips)
    {
        var chain = Chain(mips.Source, mips.Levels);
        mips.Blocks = new byte[mips.Levels][];
        mips.Waiting = mips.Levels - 1;
        for (int i = 1; i < mips.Levels; i++)
        {
            int level = i;
            AsyncGPUReadback.Request(chain, level, GraphicsFormat.R8G8B8A8_UNorm, request =>
            {
                if (mips.Dropped || request.hasError) mips.Failed = true;
                else mips.Blocks[level] = request.GetData<byte>().ToArray();
                mips.Waiting--;
            });
        }
        RenderTexture.ReleaseTemporary(chain);
    }

    private static void Encode(Mips mips)
    {
        for (int i = 1; i < mips.Levels; i++)
        {
            if (mips.Dropped) return;
            mips.Blocks[i] = Encode(mips.Blocks[i], mips.Width >> i, mips.Height >> i, mips.Bc7);
        }
    }

    // A level whose sides are not multiples of 4 repeats its last row and column to fill the blocks.
    internal static byte[] Encode(byte[] pixels, int width, int height, bool bc7 = false)
    {
        int w = width + 3 & ~3, h = height + 3 & ~3;
        var full = pixels;
        if (w != width || h != height)
        {
            full = new byte[w * h * 4];
            fixed (byte* a = pixels, b = full)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        ((uint*)b)[y * w + x] = ((uint*)a)[Math.Min(y, height - 1) * width + Math.Min(x, width - 1)];
        }
        var blocks = new byte[w * h];
        fixed (byte* from = full, to = blocks) NativeCodec.Encode((IntPtr)from, w, 4, (IntPtr)to, 0, h / 4, bc7);
        return blocks;
    }

    private static void Upload(Mips mips)
    {
        var source = mips.Source;
        var result = new Texture2D(source.width, source.height, source.graphicsFormat, mips.Levels, TextureCreationFlags.MipChain)
        {
            name = source.name, filterMode = source.filterMode, wrapModeU = source.wrapModeU, wrapModeV = source.wrapModeV, anisoLevel = source.anisoLevel
        };
        for (int i = 1; i < mips.Levels; i++) result.SetPixelData(mips.Blocks[i], i);
        result.Apply(false, true);
        // The largest level keeps the exact blocks of the original.
        Graphics.CopyTexture(source, 0, 0, result, 0, 0);
        mips.Result = result;
        foreach (var user in mips.Users)
            if (user && ReferenceEquals(user.mainTexture, source)) user.mainTexture = result;
    }

    private static void Drop(Mips mips)
    {
        mips.Dropped = true;
        foreach (var user in mips.Users)
            if (user && mips.Result && ReferenceEquals(user.mainTexture, mips.Result)) user.mainTexture = mips.Source;
        if (mips.Result) UnityEngine.Object.Destroy(mips.Result);
    }

    private static void Restore()
    {
        if (current != null) { Drop(current); current = null; }
        foreach (var mips in made.Values) Drop(mips);
        made.Clear();
        queue.Clear();
        if (pumping) Stop();
    }

    // The game has unloaded these images.
    internal static void Prune()
    {
        var gone = new List<(Texture2D, int)>();
        foreach (var pair in made)
        {
            if (!pair.Value.Source) gone.Add(pair.Key);
            else pair.Value.Users.RemoveWhere(user => !user);
        }
        foreach (var key in gone)
        {
            Drop(made[key]);
            made.Remove(key);
        }
    }
}
