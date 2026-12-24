using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// Renders the same image through the game's own filter shaders and through the fused programs.
// Drivers round and join multiplications differently, so nothing short of equal output is accepted.
internal static class FilterFusionTest
{
    // Metal compiles the game's shaders with fast math, so another GPU or macOS may reorder them. Rounding to 8 bits hides
    // most of that, so Metal compares single filters unrounded. An image that is a power of two wide and high hides some
    // of it too, because every coordinate is then exact.
    private static readonly bool metal = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal;
    private static readonly int Width = metal ? 518 : 512, Height = metal ? 259 : 256;
    internal static int Compared, Differing;

    // Kinds and values as FilterFusion numbers them.
    private static readonly (int kind, float value)[][] chains =
    {
        new[] { (1, .8f) }, new[] { (2, .37f) }, new[] { (3, 1.43f) }, new[] { (4, 4.7f) }, new[] { (5, 0f) },
        new[] { (2, -.61f), (1, 1f) }, new[] { (1, -.9f), (2, .8f) }, new[] { (4, -31.3f), (2, .55f) },
        new[] { (3, .83f), (4, 11.9f), (6, 0f), (3, 2.9f) }, new[] { (5, 0f), (1, .13f), (3, .71f), (2, 1f) }
    };
    private static readonly Vector4[][] heads =
    {
        null,
        new[] { new Vector4(3.21f, 0), new Vector4(87.6f, 0) },
        new[] { new Vector4(5, 4, 1), new Vector4(9, .73f, 1), new Vector4(5, 4), new Vector4(9, 1.37f) },
        new[] { new Vector4(4, 0), new Vector4(.71f, 1.3f), new Vector4(2, 0, 1), new Vector4(.37f, .2f, 1) }
    };

    // One bit for each program whose output was exact. Tries each rounding from the given one down to 0 until program 0
    // is exact. One difference rejects a program, and no other program is usable without program 0, so the rest is not
    // drawn. The counts cover only what the last rounding compared.
    internal static int Run(Material[] programs, Shader[] originals, int rounding)
    {
        Compared = Differing = 0;
        // Without an unrounded target the check would be weaker, so nothing is accepted.
        if (metal && !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat)) return 0;
        var active = RenderTexture.active;
        var materials = new Material[originals.Length];
        var random = new System.Random(50);
        var pixels = new Color32[Width * Height];
        for (int i = 0; i < pixels.Length; i++)
        {
            int noise = random.Next(), ramp = i % Width >> 1;
            // The left of the image changes slowly, as most frames do. The rest covers unrelated colours.
            pixels[i] = i % Width < 192 ? new Color32((byte)ramp, (byte)(ramp + (noise & 3)), (byte)(i / Width), (byte)noise)
                : new Color32((byte)noise, (byte)(noise >> 8), (byte)(noise >> 16), (byte)(noise >> 23));
        }
        var source = new Texture2D(Width, Height, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        var read = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        var rt = metal ? new[] { Rent(), Rent(), Rent(RenderTextureFormat.ARGBFloat), Rent(RenderTextureFormat.ARGBFloat) }
            : new[] { Rent(), Rent() };
        // Any image that is not a multiple of 1 / 255 will do for the glow.
        var glow = RenderTexture.GetTemporary(Width / 4, Height / 4, 0, RenderTextureFormat.ARGBHalf);
        glow.filterMode = FilterMode.Bilinear;
        glow.wrapMode = TextureWrapMode.Clamp;
        int exact = 0;
        try
        {
            source.SetPixels32(pixels);
            source.Apply(false);
            for (int i = 0; i < originals.Length; i++)
                if (originals[i] is not null)
                {
                    if (!originals[i]) return 0;
                    materials[i] = new Material(originals[i]);
                }
            for (; rounding >= 0 && exact == 0; rounding--)
            {
                Compared = Differing = 0;
                foreach (var program in programs) program.SetFloat("_Round", rounding);
                for (int program = 0; program < programs.Length; program++)
                {
                    if (program == 3)
                    {
                        if (!materials[13]) continue;
                        Graphics.Blit(source, glow, new Vector2(.9f, .9f), Vector2.zero);
                    }
                    bool same = true;
                    int variants = program == 0 ? chains.Length : heads[program].Length;
                    for (int v = 0; v < variants && same; v++)
                        if (program == 0) same = Compare(program, v, chains[v], programs, materials, source, rt, read, glow);
                        else
                            same = Compare(program, v, new (int, float)[0], programs, materials, source, rt, read, glow) &&
                                Compare(program, v, chains[5 + v % 4], programs, materials, source, rt, read, glow);
                    if (same) exact |= 1 << program;
                    else if (program == 0) break;
                }
            }
        }
        finally
        {
            RenderTexture.active = active;
            foreach (var image in rt) RenderTexture.ReleaseTemporary(image);
            RenderTexture.ReleaseTemporary(glow);
            foreach (var material in materials) if (material) Object.DestroyImmediate(material);
            Object.DestroyImmediate(source);
            Object.DestroyImmediate(read);
        }
        return exact;
    }

    private static RenderTexture Rent(RenderTextureFormat format = RenderTextureFormat.ARGB32)
    {
        var image = RenderTexture.GetTemporary(Width, Height, 0, format);
        image.filterMode = FilterMode.Bilinear;
        image.wrapMode = TextureWrapMode.Clamp;
        return image;
    }

    private static bool Compare(int program, int variant, (int kind, float value)[] chain, Material[] programs,
        Material[] materials, Texture2D source, RenderTexture[] rt, Texture2D read, Texture glow)
    {
        const float time = 37.77f;
        // The first four chains, and a first filter on its own, are one pass each.
        bool raw = metal && (program == 0 ? variant < 4 : chain.Length == 0);
        // A quarter of the rows unrounded is as much to read as all of them rounded.
        if (metal && !read.Reinitialize(Width, raw ? Height / 4 : Height, raw ? TextureFormat.RGBAFloat : TextureFormat.RGBA32, false))
            return false;
        Texture current = source;
        int next = raw ? 2 : 0, count = 0;
        var head = new Vector4[2];
        var steps = new Vector4[8];
        void Pass(Material material, int pass = -1)
        {
            Graphics.Blit(current, rt[next], material, pass);
            current = rt[next];
            next ^= 1;
        }
        var size = new Vector4(Width, Height);
        if (program != 0)
        {
            var m = materials[10 + program];
            var a = heads[program][variant];
            head[0] = a;
            head[1] = size;
            if (program == 3)
            {
                head[1] = new Vector4(1, .83f, .6f, 1);
                foreach (var (name, texture) in new[] { ("_MediumBloom", glow), ("_LargeBloom", a.y == 0 ? null : glow) })
                {
                    m.SetTexture(name, texture);
                    programs[program].SetTexture(name, texture);
                }
                m.SetVector("_Param0", a);
                m.SetVector("_Param1", head[1]);
            }
            m.SetFloat("_TimeX", a.x);
            m.SetVector("_ScreenResolution", size);
            m.SetFloat("_Value", a.y);
            m.SetFloat("_Value2", a.z);
            Pass(m, program == 3 ? a.z == 0 ? 3 : 4 : -1);
        }
        foreach (var (kind, value) in chain)
        {
            var m = materials[kind];
            m.SetFloat("_TimeX", time);
            m.SetFloat(kind == 3 ? "_Contrast" : kind == 4 ? "_Value" : kind >= 5 ? "_Distortion" : "_Intensity", value);
            m.SetVector("_ScreenResolution", size);
            m.SetVector("_BlurDirection", new Vector4(1, 0));
            Pass(m);
            if (kind == 6) continue;
            steps[count++] = new Vector4(kind, value, time);
            if (kind != 5) continue;
            steps[count++] = new Vector4(kind, value, time);
            m.SetVector("_BlurDirection", new Vector4(0, 1));
            Pass(m);
        }
        var want = Read((RenderTexture)current, read);
        FilterFusion.Draw(programs[program], source, rt[next], count, head, steps);
        var got = Read(rt[next], read);
        int before = Differing, bytes = raw ? sizeof(float) : 1;
        Compared += want.Length / bytes;
        for (int i = 0; i < want.Length; i++)
            if (want[i] != got[i])
            {
                Differing++;
                // Count each channel once, however many of its bytes differ.
                i |= bytes - 1;
            }
        return Differing == before;
    }

    private static byte[] Read(RenderTexture image, Texture2D read)
    {
        RenderTexture.active = image;
        read.ReadPixels(new Rect(0, 0, read.width, read.height), 0, 0, false);
        return read.GetRawTextureData();
    }
}
