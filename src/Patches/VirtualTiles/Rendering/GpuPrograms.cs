using System;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// Loads the embedded programs for the running graphics API. Null means that the stock shaders stay in use.
internal static class GpuPrograms
{
    internal static Shader[] Load(string glcore, Func<Shader, bool> draws, params string[] names)
    {
        var api = SystemInfo.graphicsDeviceType;
        string source = api switch
        {
            GraphicsDeviceType.OpenGLCore => glcore,
            GraphicsDeviceType.Direct3D11 => PortablePrograms.Direct3D11,
            GraphicsDeviceType.Vulkan => PortablePrograms.Vulkan,
            GraphicsDeviceType.Metal => PortablePrograms.Metal,
            _ => null
        };
        if (source == null || QualitySettings.activeColorSpace != ColorSpace.Gamma || Application.unityVersion != "6000.3.25f1") return null;
        try
        {
            var bundle = AssetBundle.LoadFromMemory(Convert.FromBase64String(source));
            if (!bundle) throw new InvalidOperationException($"the {api} bundle did not load");
            Shader[] shaders;
            try { shaders = names.Select(bundle.LoadAsset<Shader>).ToArray(); }
            finally { bundle.Unload(false); }
            if (!shaders.All(s => s && s.isSupported)) throw new InvalidOperationException($"not supported on {api}");
            // Unity reports a driver's compile or binding failure only when the shader draws.
            if (api == GraphicsDeviceType.OpenGLCore || shaders.All(draws)) return shaders;
            Main.Warn($"{names[0]} failed its {api} self-test. Using the stock shaders.");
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

    internal static bool DecoDraws(Shader shader) => DecoDraws(shader, 0, CompareFunction.Always, _ => paint);

    // Also covers the sprite mask test and, for a blended program, the orientation of the screen copy.
    internal static bool BlendDraws(Shader shader)
    {
        int mode = shader.name[^1] - '0';
        Func<int, Color32> want = mode is >= 1 and <= 6 ? i => Blended(mode, Behind(i)) : _ => paint;
        return DecoDraws(shader, 1, CompareFunction.LessEqual, want) && DecoDraws(shader, 0, CompareFunction.Greater, want) &&
            DecoDraws(shader, 0, CompareFunction.LessEqual, _ => default) && DecoDraws(shader, 1, CompareFunction.Greater, _ => default);
    }

    // Every texel differs, so a flipped or shifted copy fails.
    private static Color32 Behind(int i) => new((byte)(20 + i * 14), (byte)(240 - i * 13), (byte)(60 + i * 5), 255);

    private static Color32 Blended(int mode, Color32 behind)
    {
        float One(byte source, byte under)
        {
            float s = source / 255f, b = under / 255f;
            return (DecorationBlendMode)mode switch
            {
                DecorationBlendMode.Screen => 1 - (1 - b) * (1 - s),
                DecorationBlendMode.LinearDodge => s + b,
                DecorationBlendMode.Overlay => b > .5f ? 1 - 2 * (1 - b) * (1 - s) : 2 * b * s,
                DecorationBlendMode.SoftLight => b * (1 - b) * s + (1 - (1 - b) * (1 - s)) * b,
                DecorationBlendMode.Difference => Math.Abs(b - s),
                _ => b * s
            };
        }
        return (Color32)new Color(One(paint.r, behind.r), One(paint.g, behind.g), One(paint.b, behind.b));
    }

    // Column 3 marks the left half of the image as empty. The other columns must not be read.
    internal static bool CellDraws(Shader shader)
    {
        var cells = new Texture2D(256, 64, TextureFormat.RGBA32, false);
        try
        {
            cells.SetPixels32(Enumerable.Range(0, 256 * 64).Select(i => new Color32((byte)(i % 256 is >= 160 and < 192 ? 0 : 255), 0, 0, 255)).ToArray());
            cells.Apply(false);
            return DecoDraws(shader, 0, CompareFunction.Always, i => i % 4 == 0 ? default : paint, cells: cells);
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
        int rank = 0, Material occluder = null, Texture2D cells = null)
    {
        var mesh = Quad();
        // Same layout as the live buffer: 16 floats per slot, then opacity, then texture index.
        var data = new float[40];
        for (int i = 0; i < 4; i++)
        {
            var corner = mesh.vertices[i];
            data[16 + i * 4] = corner.x;
            data[17 + i * 4] = corner.y;
        }
        data[19] = 1;
        data[23] = paint.r / 255f;
        data[27] = paint.g / 255f;
        data[31] = paint.b / 255f;
        data[33] = 1;
        data[37] = 7;
        mesh.SetVertexBufferParams(4, new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4, 1));
        mesh.SetVertexBufferData(Enumerable.Range(4, 4).Select(i => new Vector4(i, 8, 9, DecoBatch.RankDepth(rank))).ToArray(), 0, 0, 4, 0);
        mesh.SetVertexBufferData(cells ? new Vector4[] { new(0, 0, 0, 0), new(0, 1, 1, 0), new(1, 1, 1, 1), new(1, 0, 0, 1) } : new Vector4[4], 0, 0, 4, 1);
        using var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, data.Length, 4);
        buffer.SetData(data);
        var screen = new Texture2D(4, 4, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        screen.SetPixels32(Enumerable.Range(0, 16).Select(Behind).ToArray());
        screen.Apply(false);
        try
        {
            return Draws(shader, mesh, material =>
            {
                material.SetTexture("_GrabTexture", screen);
                material.SetFloat("_StencilComp", (float)compare);
                material.SetBuffer("_PotatoData", buffer);
                material.SetVectorArray("_Params", Enumerable.Repeat(new Vector4(1, 1, 0, 0), 8).ToArray());
                material.SetTexture("_MainTex", Texture2D.blackTexture);
                for (int i = 1; i < 7; i++) material.SetTexture("_Tex" + i, Texture2D.blackTexture);
                material.SetTexture("_Tex7", Texture2D.whiteTexture);
                if (occluder) material.SetFloat("_Depth", 1);
                if (!cells) return;
                material.SetTexture("_Cells", cells);
                material.SetVectorArray("_Slots", Enumerable.Range(0, 8).Select(i => new Vector4(i == 7 ? 3 : 1, 0)).ToArray());
            }, want, stencil, occluder);
        }
        finally { UnityEngine.Object.DestroyImmediate(screen); }
    }

    private static Mesh Quad() => new()
    {
        vertices = new[] { new Vector3(-1, -1), new Vector3(-1, 1), new Vector3(1, 1), new Vector3(1, -1) },
        triangles = new[] { 0, 1, 2, 0, 2, 3 }
    };

    // The object matrix puts the quad on the left half of a 4x4 target.
    private static bool Draws(Shader shader, Mesh mesh, Action<Material> bind, Func<int, Color32> want, uint stencil, Material occluder = null)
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
            commands.SetRenderTarget(target);
            commands.ClearRenderTarget(RTClearFlags.All, Color.clear, 1, stencil);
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
                Color32 a = got[i], b = i % 4 < 2 ? want(i) : default;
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
