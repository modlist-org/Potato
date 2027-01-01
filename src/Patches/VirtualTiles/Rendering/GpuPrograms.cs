using System;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// Loads the embedded programs for the running graphics API. Null means that the stock shaders stay in use.
internal static class GpuPrograms
{
    internal static Shader[] Load(string glcore, Func<Shader, bool> draws, params string[] names) =>
        Open(SystemInfo.graphicsDeviceType switch
        {
            GraphicsDeviceType.OpenGLCore => glcore,
            // The motion blur of the portable bundle differs from the game's on NVIDIA. These programs pass every self-test.
            GraphicsDeviceType.Direct3D11 => glcore == SpecialProgram.Bundle ? Direct3D11Programs.Bundle : PortablePrograms.Direct3D11,
            GraphicsDeviceType.Vulkan => PortablePrograms.Vulkan,
            GraphicsDeviceType.Metal => PortablePrograms.Metal,
            _ => null
        }, draws, names);

    private static Shader[] Open(string source, Func<Shader, bool> draws, string[] names)
    {
        var api = SystemInfo.graphicsDeviceType;
        if (source == null || QualitySettings.activeColorSpace != ColorSpace.Gamma || Application.unityVersion != "6000.3.25f1")
        {
            Main.Warn($"{names[0]}: using stock shaders. Unsupported configuration: {api}, {QualitySettings.activeColorSpace}, Unity {Application.unityVersion}.");
            return null;
        }
        try
        {
            var bundle = AssetBundle.LoadFromMemory(Convert.FromBase64String(source));
            if (!bundle) throw new InvalidOperationException($"the {api} bundle did not load");
            Shader[] shaders;
            try { shaders = names.Select(bundle.LoadAsset<Shader>).ToArray(); }
            finally { bundle.Unload(false); }
            if (!shaders.All(s => s && s.isSupported)) throw new InvalidOperationException($"not supported on {api}");
            // Unity reports a driver's compile or binding failure only when the shader draws.
            for (int i = 0; i < shaders.Length; i++)
                if (!draws(shaders[i]))
                {
                    Main.Warn($"{names[i]} failed its {api} self-test. Using the stock shaders.");
                    return null;
                }
            return shaders;
        }
        catch (Exception ex) { Main.Warn($"Using the stock shaders instead of {names[0]}: {ex.Message}"); }
        return null;
    }

    private static readonly Color32 paint = new(51, 102, 204, 255);

    internal static bool FloorDraws(Shader shader)
    {
        var mesh = Quad();
        mesh.colors32 = Enumerable.Repeat(shader.name.EndsWith("Chunk") ? paint : new Color32(255, 255, 255, 255), 4).ToArray();
        mesh.SetUVs(0, Enumerable.Repeat(new Vector4(.5f, .5f, 0, 1), 4).ToArray());
        mesh.SetUVs(1, new Vector4[4]);
        // The quad reads the second record, so a wrong stride or buffer fails.
        var records = new FloorInstance[2];
        records[1].Place(Matrix4x4.identity);
        records[1].Color = (Color)paint;
        records[1].Offset = new Vector4(0, 0, 0, 1);
        records[1].Icon = new Vector4(0, 1, 0, 0);
        records[1].Paint = new Vector4(1, 1, FloorInstance.Visible, 0);
        using var data = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, FloorInstances.Stride);
        data.SetData(records);
        return Draws(shader, mesh, material =>
        {
            material.SetBuffer("_PotatoData", data);
            material.SetTexture("_PerlinTex", Texture2D.blackTexture);
            material.SetFloat("_AbsoluteInset", 1);
            material.SetColor("_Tint", new Color(1, .5f, 1));
        }, _ => new Color32(51, 51, 204, 255), 0);
    }

    internal static bool DecoDraws(Shader shader) => DecoDraws(shader, 0, CompareFunction.Always, _ => paint) && SpanDraws(shader, 7);

    private static bool SpanDraws(Shader shader, int image) =>
        DecoDraws(shader, 0, CompareFunction.Always, i => i % 4 == 0 ? paint : default, image: image, span: true);

    // The last image that the program knows. Its name ends with their number.
    internal static bool SmallDraws(Shader shader)
    {
        int last = shader.name[^1] - '1';
        return DecoDraws(shader, 0, CompareFunction.Always, _ => paint, image: last) && SpanDraws(shader, last) &&
            (!shader.name.Contains("Cells") || CellDraws(shader, last));
    }

    // Also covers the sprite mask test and, for a blended program, the orientation of the screen copy.
    internal static bool BlendDraws(Shader shader)
    {
        int mode = shader.name[^1] - '0';
        Func<int, Color32> want = mode is >= 1 and <= 6 ? i => Blended(mode, Behind(i)) : _ => paint;
        bool ok = DecoDraws(shader, 1, CompareFunction.LessEqual, want) && DecoDraws(shader, 0, CompareFunction.Greater, want) &&
            DecoDraws(shader, 0, CompareFunction.LessEqual, _ => default) && DecoDraws(shader, 1, CompareFunction.Greater, _ => default);
        return ok && (!shader.name.Contains("Cells") || CellDraws(shader, 7, want));
    }

    // Hardware linear blend shaders (LinearDodge, Screen, Multiply) draw directly onto the existing target without _GrabTexture.
    internal static bool HwBlendDraws(Shader shader)
    {
        int last = shader.name[^1] - '1';
        int mode = shader.name.Contains("Add") ? (int)DecorationBlendMode.LinearDodge :
            shader.name.Contains("Screen") ? (int)DecorationBlendMode.Screen : (int)DecorationBlendMode.Multiply;
        var tint = new Color32(paint.r, paint.g, paint.b, 204);
        Color32 Want(int i) => BlendedAlpha(mode, Behind(i), tint);
        bool ok = DecoDraws(shader, 1, CompareFunction.LessEqual, Want, image: last, tint: tint, prefill: true) &&
            DecoDraws(shader, 0, CompareFunction.Greater, Want, image: last, tint: tint, prefill: true) &&
            DecoDraws(shader, 0, CompareFunction.LessEqual, Behind, image: last, tint: tint, prefill: true) &&
            DecoDraws(shader, 1, CompareFunction.Greater, Behind, image: last, tint: tint, prefill: true);
        return ok && (!shader.name.Contains("Cells") || CellDraws(shader, last, Want, Behind, tint, prefill: true));
    }

    // Every texel differs, so a flipped or shifted copy fails.
    private static Color32 Behind(int i) => new((byte)(20 + i * 14), (byte)(240 - i * 13), (byte)(60 + i * 5), 255);

    private static Color32 Blended(int mode, Color32 behind) => BlendedAlpha(mode, behind, paint);

    private static Color32 BlendedAlpha(int mode, Color32 behind, Color32 src)
    {
        float a = src.a / 255f;
        float One(byte source, byte under)
        {
            float s = source / 255f, b = under / 255f;
            float blended = (DecorationBlendMode)mode switch
            {
                DecorationBlendMode.Screen => 1 - (1 - b) * (1 - s),
                DecorationBlendMode.LinearDodge => s + b,
                DecorationBlendMode.Overlay => b > .5f ? 1 - 2 * (1 - b) * (1 - s) : 2 * b * s,
                DecorationBlendMode.SoftLight => b * (1 - b) * s + (1 - (1 - b) * (1 - s)) * b,
                DecorationBlendMode.Difference => Math.Abs(b - s),
                _ => b * s
            };
            return Mathf.Clamp01(Mathf.Clamp01(blended * a) + b * (1 - a));
        }
        return (Color32)new Color(One(src.r, behind.r), One(src.g, behind.g), One(src.b, behind.b),
            Mathf.Clamp01(a + behind.a / 255f * (1 - a)));
    }

    // Slot 259 is column 3 of the second row. Reading only the first row must fail.
    internal static bool CellDraws(Shader shader) => CellDraws(shader, 7);

    private static bool CellDraws(Shader shader, int image, Func<int, Color32> drawn = null,
        Func<int, Color32> skipped = null, Color32? tint = null, bool prefill = false)
    {
        var cells = new Texture2D(256, 128, TextureFormat.RGBA32, false);
        try
        {
            cells.SetPixels32(Enumerable.Range(0, 256 * 128).Select(i => new Color32((byte)(i >= 256 * 64 && i % 256 is >= 160 and < 192 ? 0 : 255), 0, 0, 255)).ToArray());
            cells.Apply(false);
            drawn ??= _ => paint;
            skipped ??= _ => default;
            return DecoDraws(shader, 0, CompareFunction.Always, i => i % 4 == 0 ? skipped(i) : drawn(i),
                cells: cells, image: image, tint: tint, prefill: prefill);
        }
        finally { UnityEngine.Object.DestroyImmediate(cells); }
    }

    // An occluder of page 5 covers the first column. It must hide a quad of page 4 there and leave one of page 5 alone.
    internal static bool OcclusionDraws(Shader shader, Material occluder)
    {
        try
        {
            return DecoDraws(shader, 0, CompareFunction.Always, i => i % 4 == 0 ? default : paint, 4, occluder) &&
                DecoDraws(shader, 0, CompareFunction.Always, _ => paint, 5, occluder);
        }
        finally { UnityEngine.Object.DestroyImmediate(occluder); }
    }

    private static bool DecoDraws(Shader shader, uint stencil, CompareFunction compare, Func<int, Color32> want,
        int rank = 0, Material occluder = null, Texture2D cells = null, int image = 7, Color32? tint = null, bool prefill = false, bool span = false)
    {
        var c = tint ?? paint;
        var mesh = Quad();
        // Same layout as the live buffer: 16 floats per slot, then texture index.
        var data = new float[36];
        for (int i = 0; i < 4; i++)
        {
            var corner = mesh.vertices[i];
            data[16 + i * 4] = corner.x;
            data[17 + i * 4] = corner.y;
        }
        data[19] = c.a / 255f;
        data[23] = c.r / 255f;
        data[27] = c.g / 255f;
        data[31] = c.b / 255f;
        data[33] = image;
        mesh.SetVertexBufferParams(4, new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4, 1));
        mesh.SetVertexBufferData(Enumerable.Range(4, 4).Select(i => new Vector4(i, span ? 1 : 0, 8, DecoBatch.RankDepth(rank))).ToArray(), 0, 0, 4, 0);
        float right = span ? .5f : 1;
        mesh.SetVertexBufferData(cells || span ? new Vector4[] { new(0, 0, 0, 0), new(0, 1, 1, 0), new(1, 1, 1, right), new(1, 0, 0, right) } : new Vector4[4], 0, 0, 4, 1);
        using var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, data.Length, 4);
        buffer.SetData(data);
        var screen = new Texture2D(4, 4, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        screen.SetPixels32(Enumerable.Range(0, 16).Select(Behind).ToArray());
        screen.Apply(false);
        try
        {
            return Draws(shader, mesh, material =>
            {
                if (!prefill) material.SetTexture("_GrabTexture", screen);
                material.SetFloat("_StencilComp", (float)compare);
                material.SetBuffer("_PotatoData", buffer);
                material.SetVectorArray("_Params", Enumerable.Repeat(new Vector4(1, 1, 0, 0), 8).ToArray());
                for (int i = 0; i < 8; i++) material.SetTexture(i == 0 ? "_MainTex" : "_Tex" + i, i == image ? Texture2D.whiteTexture : Texture2D.blackTexture);
                if (occluder) material.SetFloat("_Depth", 1);
                if (!cells) return;
                material.SetTexture("_Cells", cells);
                material.SetVectorArray("_Slots", Enumerable.Range(0, 8).Select(i => new Vector4(i == image ? 259 : 1, 0)).ToArray());
            }, want, stencil, occluder, prefill ? screen : null);
        }
        finally { UnityEngine.Object.DestroyImmediate(screen); }
    }

    private static Mesh Quad() => new()
    {
        vertices = new[] { new Vector3(-1, -1), new Vector3(-1, 1), new Vector3(1, 1), new Vector3(1, -1) },
        triangles = new[] { 0, 1, 2, 0, 2, 3 }
    };

    // The object matrix puts the quad on the left half of a 4x4 target.
    private static bool Draws(Shader shader, Mesh mesh, Action<Material> bind, Func<int, Color32> want, uint stencil,
        Material occluder = null, Texture2D backdrop = null)
    {
        var active = RenderTexture.active;
        var target = RenderTexture.GetTemporary(4, 4, 24, RenderTextureFormat.ARGB32);
        var pixels = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        var material = new Material(shader);
        var cover = Quad();
        using var commands = new CommandBuffer();
        try
        {
            bind(material);
            if (backdrop)
            {
                commands.Blit(backdrop, target);
                commands.SetRenderTarget(target);
                commands.ClearRenderTarget(RTClearFlags.DepthStencil, Color.clear, 1, stencil);
            }
            else
            {
                commands.SetRenderTarget(target);
                commands.ClearRenderTarget(RTClearFlags.All, Color.clear, 1, stencil);
            }
            commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-1, 1, -1, 1, -1, 1));
            if (occluder)
                commands.DrawMesh(cover, Matrix4x4.TRS(new Vector3(-.75f, 0, 2 * DecoBatch.OccluderDepth(5) - 1), Quaternion.identity,
                    new Vector3(.25f, 1, 1)), occluder);
            commands.DrawMesh(mesh, Matrix4x4.TRS(new Vector3(-.5f, 0), Quaternion.identity, new Vector3(.5f, 1, 1)), material);
            Graphics.ExecuteCommandBuffer(commands);
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, 4, 4), 0, 0, false);
            var got = pixels.GetPixels32();
            for (int i = 0; i < got.Length; i++)
            {
                Color32 a = got[i], b = i % 4 < 2 ? want(i) : backdrop ? Behind(i) : default;
                if (Math.Abs(a.r - b.r) > 1 || Math.Abs(a.g - b.g) > 1 || Math.Abs(a.b - b.b) > 1 || Math.Abs(a.a - b.a) > 1) return false;
            }
            return true;
        }
        finally
        {
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.DestroyImmediate(material);
            UnityEngine.Object.DestroyImmediate(pixels);
            UnityEngine.Object.DestroyImmediate(mesh);
            UnityEngine.Object.DestroyImmediate(cover);
        }
    }
}
